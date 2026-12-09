using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sg.Core;
using Windows.System;

namespace Sg.App;

/// <summary>Review what leaves the machine, then push. One SVN commit per working copy, or one git commit pushed to the clone's branch.</summary>
public sealed partial class PushPage : SgPage
{
    void ReviewReadiness_Click(object sender, RoutedEventArgs e) =>
        Go(() => new ReviewPage(_worktree), "review:" + _worktree);
    readonly string _worktree;
    readonly ListFilter _filter;
    readonly ReviewLayout _layout;
    readonly PageReads _reads = new();
    bool _canPush;
    bool _reading, _hidden;
    PushPreview? _preview;

    /// <summary>
    /// The message of a single push: every repository's, and under it the repositories, each with the switch
    /// that gives it a text of its own. It is the dialog's first entry while the push goes as one commit.
    /// </summary>
    readonly PushTarget _all = new();
    List<PushTarget> _repos => _all.Children;

    /// <summary>
    /// A push of each commit separately: one entry per commit going, oldest first, each with the repositories
    /// its change lands in. Read when that kind of push is first offered, and dropped by every new preview.
    /// </summary>
    List<PushTarget> _commits = new();
    int _commitsRead;
    bool _commitsFailed;

    /// <summary>The entry of the dialog's list the box is editing.</summary>
    PushTarget? _picked;

    /// <summary>Set while the page writes into the dialog, so its own writes do not read as typing.</summary>
    bool _filling;

    /// <summary>What was typed for each commit, by sha, kept across a refresh or a trip to another page until those commits go.</summary>
    sealed record EachDraft(string Sha, string Message, RepoDraft[] Repos);
    readonly Dictionary<string, EachDraft> _eachDrafts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The last push went through. The empty branch it left behind is the success, not a warning.</summary>
    bool _justPushed;

    /// <summary>
    /// How much of the branch this push sends. Picking a commit in the list narrows it to the run that
    /// ends there; everything above waits for the next push. "Push only" in a commit's menu narrows it to
    /// one commit on its own, from anywhere on the branch, and everything under and over it waits.
    /// </summary>
    PushScope _scope = PushScope.Whole;
    // Remember the boundary itself across navigation and refresh. A count can name another commit
    // after the snapshot moves; only Push.Run intentionally keeps a count across its own rebase.
    string? _through;
    bool _rangeMissing;
    sealed record RepoDraft(string Wc, bool Custom, string Message);
    readonly Dictionary<string, RepoDraft> _repoDrafts = new(StringComparer.OrdinalIgnoreCase);
    // Navigation snapshots share only this small publication receipt, never page controls.
    sealed class SentDrafts
    {
        public int Revision, Shared;
        public readonly Dictionary<string, int> Repos = new(StringComparer.OrdinalIgnoreCase);
    }
    SentDrafts _sent = new();
    int _draftRevision;
    sealed record ViewState(PushScope Scope, string? Through, string CommitQuery, ListFilter.ViewState Files,
        ReviewLayout.ViewState Layout, string Message, string LastDefault, RepoDraft[] Repos, SentDrafts Sent, int Revision, EachDraft[] Each);
    ViewState? _returning;

    /// <summary>
    /// The message the page last wrote into the box on its own. When the box still holds exactly that,
    /// nobody has typed in it, and a new scope may write its own: picking the oldest three commits used
    /// to leave the message of all twenty in the box, and that went to SVN over three commits' worth.
    /// </summary>
    string _lastDefault = "";

    /// <summary>Set while the code fills the list, so rebinding it does not read as the user picking a line.</summary>
    bool _binding;

    /// <summary>Which load the page is on, so a read that lands late does not draw over a newer one.</summary>
    int _generation;

    /// <summary>One preview per pause in the picking, not one per selection change.</summary>
    readonly DispatcherTimer _scopeDebounce = new() { Interval = TimeSpan.FromMilliseconds(140) };

    /// <summary>Every commit of the preview, newest first. The list on screen is these through the filter.</summary>
    List<CommitRow> _commitRows = new();
    /// <summary>Where the push cuts: the index in _commitRows of the last commit going. -1 before the first preview.</summary>
    int _cut = -1;
    string _commitsTitle = "Commits on the branch";
    readonly CommitFilter _commitFilter;

    /// <param name="only">A commit to send on its own, cherry picked from anywhere on the branch, rather than the whole branch.</param>
    public PushPage(string worktree, string? only = null)
    {
        InitializeComponent();
        _worktree = worktree;
        if (only != null) _scope = PushScope.Only(only);
        Title = "Push to SVN";
        Subtitle = worktree;
        _layout = new ReviewLayout(this, Body, ChangesPane, DiffPane, Splitter, CompactViews);
        new SectionStack(ChangesPane, "Push")
            .Add("commits", 1, CommitsBody, splitterBelow: CommitsSplitter)
            .Add("files", 5, FilesBody, FilesChevron)
            .Apply();
        Shortcuts.DiffNavigation(this, Diff);
        Shortcuts.Add(this, VirtualKey.Enter, VirtualKeyModifiers.Control, () => { if (PushButton.IsEnabled) _ = PushAsync(); });
        Shortcuts.Add(this, VirtualKey.F5, () => _ = LoadAsync());
        FileActions.Attach(Files, n => PathUtil.Join(_worktree, n.FullPath));
        _filter = new ListFilter(Filter, Files, FilesHeader, r => ((FileRow)r).Display, r => ((FileRow)r).Group);
        _filter.Picked += OnPicked;
        _filter.ExpectStats = true;
        _commitFilter = new CommitFilter(CommitFilterBox, this);
        _commitFilter.Changed += ShowCommits;
        _scopeDebounce.Tick += (_, _) => { _scopeDebounce.Stop(); _ = LoadAsync(); };
        // The menu is about the line under the pointer, and opening it moves nothing: the cut stays where
        // it was, so reading the menu never starts a new preview.
        RowMenu.Attach(Commits, source => RowUnder(source) is { } row ? CommitMenu(row) : null);
        Message.Minimum = Session.Root?.Config.MinMessageLength ?? 10;
        // Every entry of the list answers for itself, the box's own text included: the box only ever holds
        // the entry picked, so the dialog's own rule about it is the entry's rule.
        Message.Needed = () => false;
        Message.ExtraOk = () => (!EachMode || _commits.Count > 0) && Tops().All(t => t.Ok && t.Children.All(c => c.Ok));
        Message.TextEdited += BoxEdited;
        _all.Changed += SyncPushButton;
        Message.Confirm = () =>
        {
            var p = _preview;
            var part = p is { Picked.Length: > 0 }
                ? $" It sends {Short(p.Picked)} on its own and leaves the other {p.Commits.Count - 1} commit(s) on the branch."
                : p is { Partial: true }
                ? $" It sends the oldest {p.Sending} of {p.Commits.Count} commits and leaves {p.Commits.Count - p.Sending} on the branch."
                : "";
            if (EachMode)
            {
                var made = _commits.Sum(c => Math.Max(1, c.Children.Count));
                return _co?.IsGit == true
                    ? $"This makes {_commits.Count} commits on {ServerWords.Target(_co)}, one per branch commit, and pushes them. Everyone can see them.{part} Continue?"
                    : $"This sends the {_commits.Count} commits one by one, oldest first: {made} SVN commit(s) that everyone can see.{part} Continue?";
            }
            var where = string.Join(", ", _repos.Select(r => r.Repo + (r.Custom ? " (own message)" : "")));
            if (_co?.IsGit == true)
                return $"This makes one commit on {ServerWords.Target(_co)} and pushes it. Everyone can see it.{part} Continue?";
            return $"This makes {p?.Groups.Count ?? 0} SVN commit(s) that everyone can see: {where}.{part} Continue?";
        };
        Unloaded += (_, _) => OnHidden();
    }

    public override void OnShown(bool returning) { _hidden = false; _ = LoadAsync(); }

    /// <summary>The checkout the branch pushes to, known once the first preview names it.</summary>
    CheckoutConfig? _co;

    /// <summary>The page's words once the checkout is known: a git clone's branch where SVN would be named.</summary>
    void SayServer(CheckoutConfig co)
    {
        if (ReferenceEquals(_co, co)) return;
        _co = co;
        if (!co.IsGit) return;
        var target = ServerWords.Target(co);
        Title = ServerWords.PushTitle(co);
        PushLabel.Text = ServerWords.PushTitle(co);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PushButton, ServerWords.PushTitle(co));
        ToolTipService.SetToolTip(PushButton, $"Write the message, then sync the clone, rebase the branch, and make one commit on {target} and push it. Asks before it commits. Ctrl+Enter opens this too.");
        ToolTipService.SetToolTip(ApplyItem, "Write the same changes into the clone, staged, and stop there. Nothing goes to the server and the branch does not move: read them, change them, and commit them yourself from the changes window or with git.");
        FilesHeader.Text = "Files, one commit on " + target;
        Message.Title = ServerWords.PushTitle(co);
        Message.PrimaryButtonText = ServerWords.PushTitle(co);
        Message.Header = "Commit message for " + target;
    }
    internal override object? CaptureViewState()
    {
        RememberRepoDrafts();
        var files = (_returning?.Files ?? _filter.CaptureView()) with { Query = Filter.Text };
        return new ViewState(_scope, _through, CommitFilterBox.Text, files, _layout.Capture(), _all.Message, _lastDefault, _repoDrafts.Values.ToArray(), _sent, _draftRevision,
            _eachDrafts.Values.ToArray());
    }
    internal override void RestoreViewState(object? state)
    {
        if (state is not ViewState view) return;
        _returning = view;
        _scope = view.Scope;
        _through = view.Through;
        CommitFilterBox.Text = view.CommitQuery;
        Filter.Text = view.Files.Query;
        _layout.Restore(view.Layout);
        _lastDefault = view.LastDefault;
        _all.Message = view.Message;
        _repoDrafts.Clear();
        foreach (var draft in view.Repos) _repoDrafts[draft.Wc] = draft;
        _eachDrafts.Clear();
        foreach (var draft in view.Each) _eachDrafts[draft.Sha] = draft;
        _sent = view.Sent;
        _draftRevision = view.Revision;
        ClearPublishedDrafts();
    }

    void RememberRepoDrafts()
    {
        ClearPublishedDrafts();
        foreach (var row in _repos) _repoDrafts[row.Wc] = new(row.Wc, row.Custom, row.Message);
        foreach (var c in _commits)
            _eachDrafts[c.Sha] = new(c.Sha, c.Message, c.Children.Select(r => new RepoDraft(r.Wc, r.Custom, r.Message)).ToArray());
    }

    void ClearPublishedDrafts()
    {
        if (_sent.Shared > _draftRevision) { _all.Message = ""; _lastDefault = ""; }
        foreach (var (wc, revision) in _sent.Repos)
        {
            if (revision <= _draftRevision) continue;
            _repoDrafts.Remove(wc);
            foreach (var row in _repos.Where(r => r.Wc.Equals(wc, StringComparison.OrdinalIgnoreCase)))
            { row.Custom = false; row.Message = ""; }
        }
        _draftRevision = _sent.Revision;
    }

    public override void OnHidden()
    {
        _hidden = true;
        _scopeDebounce.Stop();
        ++_generation;
        _reads.Cancel();
        _canPush = _reading = false;
        PreviewProgress.IsActive = false;
        SyncPushButton();
    }

    // Invalidate at selection time, before the debounce: an older read must never re-enable Push
    // while the selected scope already describes a different set of commits.
    void InvalidatePreview()
    {
        ++_generation;
        _reads.Cancel();
        _canPush = false;
        _reading = true;
        ReadError.IsOpen = false;
        RangeNotice.IsOpen = false;
        PreviewProgress.IsActive = true;
        PreviewProgress.Opacity = 1;
        Header.Text = "Updating push preview…";
        ChecksHeader.Text = "Checking the selected commits…";
        ChecksIcon.Glyph = "\uE946";
        ChecksIcon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        Checks.IsEnabled = WarnBar.IsEnabled = false;
        AllCommitsButton.IsEnabled = RangeAllCommitsButton.IsEnabled = _scope.Partial;
        SyncPushButton();
    }

    async Task LoadAsync()
    {
        if (_hidden) return;
        _scopeDebounce.Stop();
        InvalidatePreview();
        var root = Session.Require();
        Session.Log.Sink = Pane;
        var gen = _generation;
        var scope = _scope;
        var through = _through;
        using var request = _reads.Begin();
        var first = _preview == null;
        if (first) { CommitsSkeleton.Show(); FilesSkeleton.Show(); }
        // Into a local, and published only once it is known to be both current and real. Assigned straight
        // into the field, a read that failed emptied it under a screen still showing a full preview, and an
        // older read that landed late left the field describing something the screen no longer showed.
        var bundle = await request.Run(Pane, () =>
        {
            PushPreview preview;
            var missing = false;
            if (scope.Picked != null && !Push.IsOwnCommit(root, _worktree, scope.Picked))
            {
                // One commit on its own, which a push or a rewrite since has taken off the branch or given
                // a new sha: the whole branch is shown, and a commit has to be picked again.
                preview = Push.Preview(root, _worktree);
                missing = true;
            }
            else preview = Push.Preview(root, _worktree, scope);
            if (through != null)
            {
                var index = preview.Commits.FindIndex(c => c.Sha == through);
                missing = index < 0;
                // Usually the first read already has the right range. Recalculate only when the
                // boundary moved, or show all available commits for an explicit new selection.
                if (missing && preview.Partial) preview = Push.Preview(root, _worktree);
                else if (!missing && preview.Tip != through)
                {
                    preview = Push.Preview(root, _worktree, PushScope.First(preview.Commits.Count - index));
                    if (preview.Tip != through) throw new SgException("The branch changed while reading the selected range. Retry to read it again.");
                }
            }
            return new { Preview = preview, Readiness = Review.Status(root, _worktree), RangeMissing = missing };
        }, error => ReadError.Message = error);
        var read = bundle?.Preview;
        if (!request.Current || gen != _generation || _hidden || root != Session.Root) return;
        _reading = false;
        PreviewProgress.IsActive = false;
        PreviewProgress.Opacity = 0;
        ReadinessButton.Label = "Full branch readiness: " + (bundle?.Readiness ?? "unavailable");
        CommitsSkeleton.Hide();
        FilesSkeleton.Hide();
        if (read == null)
        {
            Header.Text = "Push preview unavailable";
            ChecksHeader.Text = "Refresh the preview before pushing";
            ReadError.IsOpen = true;
            SyncPushButton();
            return;
        }
        _preview = read;
        var p = _preview;
        _rangeMissing = bundle!.RangeMissing;
        if (through != null && !_rangeMissing) _scope = PushScope.First(p.Sending);
        RangeNotice.IsOpen = _rangeMissing;
        Checkout ??= p.Checkout;
        Branch ??= p.Branch;
        if (root.Config.Checkouts.FirstOrDefault(c => c.Name.Equals(p.Checkout, StringComparison.OrdinalIgnoreCase)) is { } co) SayServer(co);
        var server = _co?.IsGit == true ? "server" : "SVN";
        Subtitle = $"{p.Branch}  →  svn/{p.Checkout}   {_worktree}";
        Header.Text = _rangeMissing ? "Select the commits to push" : p.Picked.Length > 0
            ? $"Sending {Short(p.Picked)} on its own, {p.Entries.Count()} file(s), {p.Groups.Count} {server} commit(s)"
            : p.Partial
            ? $"Sending {p.Sending} of {p.Commits.Count} commit(s), {p.Entries.Count()} file(s), {p.Groups.Count} {server} commit(s)"
            : $"{p.Commits.Count} commit(s), {p.Entries.Count()} file(s), {p.Groups.Count} {server} commit(s)";
        var warnings = new List<string>();
        if (p.Dirty) warnings.Add("The worktree has uncommitted changes. Commit or discard them first.");
        if (p.NeedsRebase) warnings.Add("The branch is behind the snapshot. Push rebases it first. A conflict stops the push.");
        warnings.AddRange(p.Problems);
        _justPushed = false;
        WarnBar.Message = string.Join("\n", warnings);
        WarnBar.IsOpen = warnings.Count > 0;
        // Push rebases anyway, so this is not a refusal. Doing it here means a conflict surfaces now,
        // rather than after the push has already synced and moved the checkout.
        WarnBar.ActionButton = p.NeedsRebase ? RebaseNowButton() : null;
        // Newest first, so the ones above the boundary are the ones that stay. The picked line is the
        // last one going, which puts the selection right on the edge between the two halves. A commit
        // going on its own is the one line that goes, and every other line stays.
        var previousRows = _commitRows.ToDictionary(c => c.Sha, StringComparer.Ordinal);
        var alone = p.Picked.Length > 0;
        _commitRows = p.Commits.Select((c, i) =>
        {
            var row = previousRows.GetValueOrDefault(c.Sha) ?? CommitRow.From(c, snapshot: false);
            row.Staying = alone ? c.Sha != p.Picked : i < p.Commits.Count - p.Sending;
            return row;
        }).ToList();
        _cut = _rangeMissing || _commitRows.Count == 0 ? -1
            : alone ? p.Commits.FindIndex(c => c.Sha == p.Picked)
            : p.Commits.Count - p.Sending;
        _commitsTitle = alone
            ? $"Commits on the branch, sending {Short(p.Picked)} on its own"
            : p.Partial
            ? $"Commits on the branch, sending the oldest {p.Sending}"
            : "Commits on the branch";
        ShowCommits();
        AllCommitsButton.IsEnabled = RangeAllCommitsButton.IsEnabled = _scope.Partial;
        PartialBar.Message = alone
            ? $"Only {Short(p.Picked)} goes, cherry picked onto svn/{p.Checkout}: its own change and nothing the commits under it wrote. "
              + $"The other {p.Commits.Count - 1} commit(s) stay on the branch, over the new snapshot, ready for the next push."
            : p.Partial
            ? $"{p.Commits.Count - p.Sending} commit(s) stay on the branch, over the new snapshot, ready for the next push."
            : "";
        PartialBar.IsOpen = p.Partial;
        // A branch that equals the snapshot says so where its commits would be. After a push that is
        // the success, and the result bar above already said it.
        NothingToPush.Visibility = p.Commits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Filled.Visibility = p.Commits.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _filter.SetItems(p.Groups.SelectMany(g => g.Entries.Select(e => new FileRow
        {
            Wc = g.Wc,
            Status = e.Status,
            Path = e.Path,
            OldPath = e.OldPath,
            Display = $"{(g.Wc.Length == 0 ? "root" : g.Wc)}  {e.Status}  {e.Path}" + (e.OldPath != null ? $"  (was {e.OldPath})" : ""),
        })).ToList(), _co?.IsGit == true ? "Files, one commit on " + ServerWords.Target(_co) : "Files, one SVN commit per working copy");
        if (_returning is { } returning)
        {
            _returning = null;
            var layout = _layout.Capture();
            _filter.RestoreView(returning.Files with { Query = Filter.Text });
            _layout.Restore(layout);
        }
        ClearPublishedDrafts();
        // The message follows the commits being sent, until a hand has been in the box.
        if (_all.Message.Trim().Length == 0 || _all.Message.Trim() == _lastDefault.Trim())
        {
            _all.Message = p.DefaultMessage;
            _lastDefault = p.DefaultMessage;
        }
        // Drafts belong to working-copy paths, including ones temporarily absent from the range.
        // Keep values rather than row controls, so navigation can release the old page.
        RememberRepoDrafts();
        var minimum = root.Config.MinMessageLength;
        _all.Minimum = minimum;
        foreach (var old in _repos) old.Changed -= SyncPushButton;
        _repos.Clear();
        foreach (var (g, i) in p.Groups.Select((g, i) => (g, i)))
            _repos.Add(RepoTarget(_all, g.Wc, g.Entries.Count == 1 ? "1 file" : $"{g.Entries.Count} files", i, minimum,
                p.Groups.Count > 1 ? _repoDrafts.GetValueOrDefault(g.Wc) : null));
        // A new preview may send other commits, or the same ones under new shas: the list of each commit
        // is read again when it is next wanted, from what was typed for each sha.
        DropCommits();
        ShowTargets();
        ShowChecks(p);
        if (_rangeMissing)
        {
            ChecksHeader.Text = "Choose a commit, or push the whole branch, to continue";
            ChecksIcon.Glyph = "\uE7BA";
            ChecksIcon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        }
        Checks.IsEnabled = WarnBar.IsEnabled = true;
        _canPush = p.Ready && !_rangeMissing;
        SyncPushButton();
        if (p.Commits.Count == 0) { Diff.ShowText("", "nothing to push"); return; }

        // The numbers beside each row come from a read of counts alone, and nothing waits for them.
        _ = ShowCountsAsync(gen, p);

        // The patch of everything is only read when it is the thing on screen.
        if (_filter.HasPick) return;
        var title = $"all files, svn/{p.Checkout} → {p.Branch}, unified";
        Diff.BeginLoading(title);
        var patch = await Task.Run(() => root.Git.UnifiedDiff(p.Worktree, p.Base, p.Tip));
        if (gen == _generation && !_filter.HasPick) Diff.ShowUnified(patch, title);
    }

    async Task ShowCountsAsync(int gen, PushPreview p)
    {
        var counts = await Task.Run(() => Session.Require().Git.NumStat(p.Worktree, p.Base, p.Tip));
        if (gen == _generation) _filter.SetStats(counts);
    }

    /// <summary>
    /// A line picked in the commit list is the last commit this push sends. Everything under it goes
    /// with it, everything above it stays on the branch and is pushed next time.
    /// </summary>
    void Commits_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_binding || Commits.SelectedItem is not CommitRow picked) return;
        // Against every commit, not against the list on screen: with a filter on, the line under the
        // picked one may be ten commits down the branch, and all ten go with it.
        var index = _commitRows.IndexOf(picked);
        if (index < 0) return;
        var sending = _commitRows.Count - index;
        var scope = sending >= _commitRows.Count ? PushScope.Whole : PushScope.First(sending);
        if (scope == _scope && !_rangeMissing) return;
        _scope = scope;
        _through = scope.Partial ? picked.Sha : null;
        _rangeMissing = false;
        _cut = index;
        InvalidatePreview();
        // The preview is a git log, a git diff and an svn status over every path the branch changed.
        // Walking this list with the arrow keys used to start one of those per key press.
        _scopeDebounce.Stop();
        _scopeDebounce.Start();
    }

    /// <summary>
    /// The commits as the filter leaves them. The cut is a commit, not a line number, so it survives
    /// the filter: the last commit going is the picked line while it is on the list, and no line is
    /// picked while the filter hides it, which changes nothing about what the push sends.
    /// </summary>
    void ShowCommits()
    {
        var shown = _commitFilter.Apply(_commitRows);
        var cut = _cut >= 0 && _cut < _commitRows.Count ? _commitRows[_cut] : null;
        _binding = true;
        // Changing the upper bound only repaints which rows stay. Rebinding resets the list's scroll.
        if (Commits.ItemsSource is not IReadOnlyList<CommitRow> current || !current.SequenceEqual(shown)) Commits.ItemsSource = shown;
        Commits.SelectedItem = cut != null && shown.Contains(cut) ? cut : null;
        _binding = false;
        CommitsHeader.Text = _commitFilter.Active
            ? _commitsTitle + ", " + CommitFilter.Showing(shown.Count, _commitRows.Count)
            : _commitsTitle;
    }

    async void AllCommits_Click(object sender, RoutedEventArgs e) => await WholeBranchAsync();

    /// <summary>Back to sending the whole branch: from the bar that says only part of it goes, from the one that says the picked commit is gone, or from a commit's menu.</summary>
    async Task WholeBranchAsync()
    {
        if (!_scope.Partial) return;
        _scope = PushScope.Whole;
        _through = null;
        _rangeMissing = false;
        _cut = _commitRows.Count > 0 ? 0 : -1;
        ShowCommits();
        await LoadAsync();
    }

    async void OnPicked(TreeNode node)
    {
        if (_preview == null) return;
        _layout.ShowDetails();
        var git = Session.Require().Git;
        var p = _preview;
        if (node.Row is not FileRow row)
        {
            // A folder, or a whole working copy: everything the push sends under it, as one patch.
            var folder = node.FullPath;
            var title = $"{(folder.Length == 0 ? "root" : folder)}   {node.FileCount} file(s), svn/{p.Checkout} → {p.Branch}, unified";
            Diff.BeginLoading(title);
            var patch = await Task.Run(() => git.UnifiedDiff(p.Worktree, p.Base, p.Tip, folder.Length == 0 ? null : folder));
            if (_filter.IsCurrent(node) && ReferenceEquals(_preview, p)) Diff.ShowUnified(patch, title);
            return;
        }
        await Diff.ShowFileAsync(row.Path, $"{row.Path}   svn/{p.Checkout} → {p.Branch}", new DiffView.Reads(
                () => row.Status == 'A' ? "" : git.ShowText(p.Base, row.OldPath ?? row.Path),
                () => row.Status == 'D' ? "" : git.ShowText(p.Tip, row.Path),
                () => git.UnifiedDiff(p.Worktree, p.Base, p.Tip, row.Path)),
            () => _filter.IsCurrent(node));
    }

    /// <summary>
    /// All six passing is one line. Any failing one names itself, the paths that cause it, and the
    /// thing that clears it where this page can run that thing.
    /// </summary>
    void ShowChecks(PushPreview p)
    {
        var failed = p.Checks.Where(c => !c.Ok).ToList();
        Checks.ItemsSource = failed.Select(c =>
        {
            var row = new CheckRow { Name = c.Name + ":", Detail = c.Detail };
            switch (c.Id)
            {
                case PushChecks.Clean:
                    row.Fix = PushFix.Commit;
                    row.ActionText = "Commit";
                    row.ActionGlyph = "";
                    row.ActionTip = "Commit what is uncommitted to the branch, then read the push again. Nothing goes to SVN here.";
                    break;
                case PushChecks.Rebasing:
                    row.Fix = PushFix.Resolve;
                    row.ActionText = "Resolve";
                    row.ActionGlyph = "";
                    row.ActionTip = "Open the resolver and finish or abort the rebase that stopped, then read the push again.";
                    break;
                case PushChecks.Alone:
                    row.Fix = PushFix.WithUnder;
                    row.ActionText = "Send it with them";
                    row.ActionGlyph = "\uE898";
                    row.ActionTip = "Send this commit together with every commit under it, the oldest first, so what it builds on goes too. The commits above it stay.";
                    break;
                case PushChecks.Collisions:
                    row.Paths = c.Paths;
                    row.Fix = PushFix.Shelve;
                    row.ActionText = "Shelve them";
                    row.ActionGlyph = "\uE7B8";
                    row.ActionTip = "Take the checkout's edits on exactly these files out of the way and keep them. "
                                    + "Nothing is lost: put them back from Shelved changes once the push is through.";
                    row.SecondFix = PushFix.CheckoutChanges;
                    row.SecondText = "Read them";
                    row.SecondGlyph = "\uE70F";
                    row.SecondTip = "Open the edits made directly in the checkout, so you can commit or discard the ones that collide.";
                    break;
            }
            return row;
        }).ToList();
        ChecksHeader.Text = failed.Count == 0
            ? $"Ready to push, all {p.Checks.Count} checks pass"
            : $"{failed.Count} of {p.Checks.Count} checks stop this push";
        ChecksIcon.Glyph = failed.Count == 0 ? "" : "";
        var brush = failed.Count == 0 ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush";
        ChecksIcon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[brush];
    }

    /// <summary>
    /// Writes require a current preview. Disabled explanations also cover the debounce and read failure;
    /// the message dialog adds validation of the shared and per-working-copy messages.
    /// </summary>
    void SyncPushButton()
    {
        PushButton.IsEnabled = _canPush;
        var help = _reading ? "Wait for the selected commits' push preview to finish updating."
            : ReadError.IsOpen ? "The push preview could not be read. Retry before pushing or applying changes."
            : _rangeMissing ? "The previously selected commit is no longer on the branch. Choose a commit, or push the whole branch, to continue."
            : _canPush ? $"Review the messages and push these commits to {(_co != null ? ServerWords.Target(_co) : "SVN")}."
            : _preview == null ? "Wait for the push preview to load."
            : _preview.Dirty ? "Commit or shelve the uncommitted worktree changes first."
            : _preview.Problems.Count > 0 ? string.Join("\n", _preview.Problems)
            : _preview.Checks.FirstOrDefault(c => !c.Ok) is { } failing ? failing.Name + ": " + failing.Detail
            : "No eligible changes to push. Review the checks above.";
        ActionHint.SetHelp(PushButton, help);
        // The same checks gate both: what stops a push from writing stops an apply from writing too.
        ApplyItem.IsEnabled = _canPush;
        ActionHint.SetHelp(ApplyItem, _canPush ? $"Write the selected changes into the checkout without committing to {(_co != null ? ServerWords.Target(_co) : "SVN")}." : help);
        Message.Ready = _canPush;
        var svn = _co?.IsGit == true ? "" : "SVN ";
        RepoSummary.Text = !EachMode
            ? $"{_repos.Count} {svn}commit(s): " + string.Join(", ", _repos.Select(r => r.Repo + (r.Custom ? " (own message)" : "")))
            : _commitsFailed ? "The commits could not be read. Close this and refresh the page."
            : _commits.Count == 0 ? "Reading the commits…"
            : $"{_commits.Count} commits, one by one, oldest first: {_commits.Sum(c => Math.Max(1, c.Children.Count))} {svn}commit(s) in all";
        var offered = EachOffered;
        PushMode.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        if (offered) EachCommitMode.Text = $"Each commit ({_preview!.Sending})";
        Message.Sync();
    }

    // ---- the message dialog's list ----

    /// <summary>
    /// Each commit separately can be asked for: more than one commit is going, and they are the oldest ones
    /// of the branch. A commit going on its own is one SVN commit set already.
    /// </summary>
    bool EachOffered => _preview is { Picked.Length: 0, Sending: > 1 } && !_rangeMissing;

    /// <summary>The push goes as each commit separately: the user's last choice, where it can be had.</summary>
    bool EachMode => EachOffered && Session.Settings.PushEachCommit;

    /// <summary>The entries SVN gets a message from: every repository's, or each commit's.</summary>
    List<PushTarget> Tops() => EachMode ? _commits : [_all];

    /// <summary>A repository under an entry, with the switch and the text it had last time, if it had them.</summary>
    PushTarget RepoTarget(PushTarget parent, string wc, string detail, int color, int minimum, RepoDraft? draft)
    {
        var row = new PushTarget { Parent = parent, Wc = wc, Detail = detail, RepoColor = color, Minimum = minimum };
        if (draft != null)
        {
            // Turning the switch on seeds from the text above. Restore after it so a deliberately empty own
            // message stays empty and cannot silently pass validation on return.
            row.Custom = draft.Custom;
            row.Message = draft.Message;
        }
        row.Changed += SyncPushButton;
        return row;
    }

    void DropCommits()
    {
        RememberRepoDrafts();
        foreach (var c in _commits)
        {
            c.Changed -= SyncPushButton;
            foreach (var r in c.Children) r.Changed -= SyncPushButton;
        }
        _commits = new();
        _commitsFailed = false;
        ++_commitsRead;
    }

    /// <summary>
    /// The commits a push of each one would send, each with its own message, or the text typed for it before,
    /// and the repositories its change lands in. Read once per preview, the first time that push is wanted.
    /// </summary>
    async Task ReadCommitsAsync()
    {
        if (!EachMode || _commits.Count > 0 || _preview == null) return;
        var read = ++_commitsRead;
        var scope = _scope;
        var root = Session.Require();
        _commitsFailed = false;
        SyncPushButton();
        var list = await Runner.Quiet(Pane, () => Push.EachCommit(root, _worktree, scope));
        if (read != _commitsRead || _preview == null) return;
        if (list == null) { _commitsFailed = true; SyncPushButton(); return; }
        var minimum = root.Config.MinMessageLength;
        var colors = _preview.Groups.Select(g => g.Wc).ToList();
        _commits = list.Select(c =>
        {
            var draft = _eachDrafts.GetValueOrDefault(c.Sha);
            var top = new PushTarget { Index = c.Index, Sha = c.Sha, Detail = c.Subject, Minimum = minimum };
            top.Message = draft?.Message ?? c.Message;
            foreach (var wc in c.Wcs)
            {
                var color = colors.FindIndex(x => x.Equals(wc, StringComparison.OrdinalIgnoreCase));
                // A commit in one repository has no row for it, so no own message hidden from sight either.
                top.Children.Add(RepoTarget(top, wc, "", color < 0 ? top.Children.Count : color, minimum,
                    c.Wcs.Count > 1 ? draft?.Repos.FirstOrDefault(r => r.Wc.Equals(wc, StringComparison.OrdinalIgnoreCase)) : null));
            }
            top.Changed += SyncPushButton;
            return top;
        }).ToList();
        ShowTargets();
    }

    /// <summary>The list on the box's left, from the entries of the push as it now goes, and the box on the entry picked.</summary>
    void ShowTargets()
    {
        // A repository row only where there is a choice to make: with one repository under an entry, the
        // entry's message is that repository's, and a row for it was a second line saying the same.
        var rows = Tops().SelectMany(t => new[] { t }.Concat(t.Children.Count > 1 ? t.Children : [])).ToList();
        var keep = _picked != null && rows.Contains(_picked) ? _picked : rows.FirstOrDefault();
        _binding = true;
        Targets.ItemsSource = rows;
        Targets.SelectedItem = keep;
        _binding = false;
        Pick(keep);
        SyncPushButton();
    }

    /// <summary>The box edits this entry: its own text, or the text it inherits, which the box shows and does not change.</summary>
    void Pick(PushTarget? target)
    {
        _picked = target;
        _filling = true;
        try
        {
            OwnSwitch.Visibility = target is { IsRepo: true } ? Visibility.Visible : Visibility.Collapsed;
            if (target == null)
            {
                Message.ReadOnly = true;
                Message.Text = "";
                return;
            }
            OwnSwitch.IsOn = target.Custom;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OwnSwitch, "Own message for " + target.Repo);
            Message.Header = target.Header;
            Message.ReadOnly = !target.Editable;
            Message.Text = target.Effective;
        }
        finally { _filling = false; }
        Message.Sync();
    }

    /// <summary>
    /// The box changed: typing goes into the entry picked. A text put into a box that only shows what a
    /// repository inherits, by Recent for one, is put back, so the box never shows what will not be sent.
    /// </summary>
    void BoxEdited()
    {
        if (_filling || _picked == null) return;
        if (_picked.Editable) { _picked.Message = Message.Text; return; }
        if (Message.Text == _picked.Effective) return;
        _filling = true;
        try { Message.Text = _picked.Effective; }
        finally { _filling = false; }
    }

    void Targets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_binding || Targets.SelectedItem is not PushTarget t || ReferenceEquals(t, _picked)) return;
        Pick(t);
    }

    void OwnSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_filling || _picked is not { IsRepo: true } row) return;
        row.Custom = OwnSwitch.IsOn;
        Pick(row);
    }

    async void PushMode_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_filling) return;
        var each = sender.SelectedItem == EachCommitMode;
        if (Session.Settings.PushEachCommit != each)
        {
            Session.Settings.PushEachCommit = each;
            Session.Settings.Save();
        }
        ShowTargets();
        await ReadCommitsAsync();
    }

    /// <summary>The mode switch shows the mode the push will go in, without that write counting as a pick.</summary>
    void ShowMode()
    {
        _filling = true;
        try { (Session.Settings.PushEachCommit ? EachCommitMode : OneCommitMode).IsSelected = true; }
        finally { _filling = false; }
    }

    /// <summary>
    /// What is already put aside from this branch. It is under More because the shelf is the other place
    /// a change can be instead of going to SVN, and because a push that was unblocked by shelving
    /// something needs the way back to it from here.
    /// </summary>
    void Shelf_Click(object sender, RoutedEventArgs e)
    {
        var branch = Branch;
        Go(() => new ShelfPage(null, _worktree, branch) { Checkout = Checkout, Branch = branch }, "shelf:" + _worktree);
    }

    /// <summary>
    /// The same write as a push, stopping before the server. No message is asked for, because nothing
    /// is committed, and the branch stays where it is: this is the way round when a change wants
    /// reading in the checkout, or a commit made by hand, before it goes.
    /// </summary>
    async void Apply_Click(object sender, RoutedEventArgs e)
    {
        var p = _preview;
        if (!_canPush || !PushButton.IsEnabled || p == null) return;
        var gen = _generation;
        var scope = _scope;
        var where = string.Join(", ", p.Groups.Select(g => g.Wc.Length == 0 ? "root" : g.Wc));
        var what = p.Picked.Length > 0 ? $"only {Short(p.Picked)}, cherry picked onto the snapshot,"
            : p.Partial ? $"the oldest {p.Sending} of {p.Commits.Count} commits" : "the branch";
        if (!await Dialogs.Confirm(this, "Apply without committing",
            $"Write {what} into {p.Checkout} ({where}) and stop there? Nothing goes to the server, and {p.Branch} does not move. "
            + "They land as local changes to read and commit yourself.", "Apply")) return;
        if (!_canPush || !PushButton.IsEnabled || gen != _generation) return;

        var root = Session.Require();
        await Busy.During(PushButton, async () =>
        {
            ResultBar.IsOpen = false;
            var r = await Runner.Run(Pane, "apply",
                () => Push.Run(root, _worktree, null, interactive: true, scope: scope, finish: PushFinish.LeaveInCheckout));
            ShowApplied(r);
            if (r == null) return;
            await LoadAsync();
        }, restoreEnabled: false);
    }

    /// <summary>What an apply did, on the bar: written and where to read it, or nothing written and why.</summary>
    void ShowApplied(PushResult? r)
    {
        if (r == null)
        {
            ResultBar.Severity = InfoBarSeverity.Error;
            ResultBar.Message = "Nothing was applied. See the log.";
            ResultBar.ActionButton = null;
            ResultBar.IsOpen = true;
            SyncPushButton();
            return;
        }
        foreach (var g in r.Groups)
            Pane.Append($"  {(g.Wc.Length == 0 ? "root" : g.Wc),-30} {g.State}" + (g.Error != null ? "  " + g.Error.Split('\n')[0] : ""));
        var ok = r.Groups.All(g => g.State == "applied");
        ResultBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ResultBar.Message = ok
            ? $"Written into {r.Checkout}. Nothing went to the server and {r.BranchState}."
            : "Nothing was applied: a working copy refused it, and what had been written was put back.";
        ResultBar.ActionButton = ok ? ChangesButton() : null;
        ResultBar.IsOpen = true;
    }

    /// <summary>Where what was written is read and sent: the same window an edit made by hand goes out through.</summary>
    Button ChangesButton()
    {
        var b = new Button { Content = "Open the checkout changes" };
        ToolTipService.SetToolTip(b, $"See what was written, file by file, and commit it to {(_co != null ? ServerWords.Target(_co) : "SVN")} when it is right.");
        b.Click += (_, _) =>
        {
            var co = Session.Root?.Checkout(_preview!.Checkout);
            if (co != null) Go(() => new SvnCommitPage(co) { Checkout = co.Name }, "changes:" + co.Name);
        };
        return b;
    }

    /// <summary>
    /// Runs the thing a failed check asked for, then reads the branch again in place. The page the
    /// user opened to push in is the page the push gets unblocked in.
    /// </summary>
    void Fix_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is CheckRow row) RunFix(row.Fix, row, sender);
    }

    /// <summary>The quieter of the two buttons a check can carry. The same fixes, picked differently.</summary>
    void Fix2_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is CheckRow row) RunFix(row.SecondFix, row, sender);
    }

    async void RunFix(PushFix fix, CheckRow row, object sender)
    {
        var root = Session.Require();
        switch (fix)
        {
            case PushFix.Commit:
                Go(() => new CommitPage(_worktree) { Checkout = Checkout, Branch = Branch }, "commit:" + _worktree);
                break;
            case PushFix.Resolve:
                Go(() => new ConflictPage(_worktree) { Checkout = Checkout, Branch = Branch }, "resolve:" + _worktree);
                break;
            case PushFix.CheckoutChanges:
                if (_preview != null)
                {
                    var co = root.Checkout(_preview.Checkout);
                    Go(() => new SvnCommitPage(co) { Checkout = Checkout }, "changes:" + co.Name);
                }
                break;
            case PushFix.Rebase:
                await Busy.During(sender, async () =>
                {
                    var r = await Runner.Run(Pane, "rebase", () => Ops.Rebase(root, _worktree));
                    // A rebase that stopped leaves the branch mid-flight; the resolver is the way on.
                    if (r is { Ok: false }) Go(() => new ConflictPage(_worktree) { Checkout = Checkout, Branch = Branch }, "resolve:" + _worktree);
                    else await LoadAsync();
                });
                break;
            case PushFix.Shelve:
                await Busy.During(sender, () => ShelveCollisionsAsync(row.Paths));
                break;
            case PushFix.WithUnder:
            {
                // The commit picked to go alone, and every commit under it: a cut at that commit.
                var alone = _preview?.Picked ?? "";
                var index = alone.Length == 0 ? -1 : _commitRows.FindIndex(c => c.Sha == alone);
                if (index < 0) break;
                var sending = _commitRows.Count - index;
                _scope = sending >= _commitRows.Count ? PushScope.Whole : PushScope.First(sending);
                _through = _scope.Partial ? alone : null;
                _rangeMissing = false;
                _cut = index;
                ShowCommits();
                await LoadAsync();
                break;
            }
        }
    }

    /// <summary>
    /// The checkout's own edits on the files this push wants to write, put aside. That is the whole of
    /// the collision: the branch's version goes to SVN, and the edits come back afterwards, merged into
    /// what the push left behind. Only the colliding paths go, so the rest of the checkout is untouched.
    /// </summary>
    async Task ShelveCollisionsAsync(List<string> paths)
    {
        if (_preview == null || paths.Count == 0) return;
        var root = Session.Require();
        var co = root.Checkout(_preview.Checkout);
        var what = paths.Count == 1
            ? "Put the checkout's own edit to " + paths[0] + " aside, so this push can write that file."
            : $"Put the checkout's own edits to {paths.Count} file(s) aside, so this push can write them.";
        var r = await ShelfActions.SaveAsync(this, Pane, co.Path, paths, what, "before pushing " + Branch);
        if (r == null) return;
        ResultBar.ActionButton = null;
        ResultBar.Severity = r.LeftBehind.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        ResultBar.Message = $"{r.Shelf.Count} file(s) are on the shelf as \"{r.Shelf.Title}\". "
                            + "Push now, then put them back from Shelved changes on the checkout card." + ShelfActions.LeftBehindNote(r);
        ResultBar.IsOpen = true;
        await LoadAsync();
    }

    // ---- one commit out of the middle ----

    /// <summary>The commit row a right click landed on, walking up from whatever part of it was hit.</summary>
    static CommitRow? RowUnder(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is FrameworkElement { DataContext: CommitRow row }) return row;
            source = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    /// <summary>
    /// What can be done with one commit alone, wherever it sits on the branch: send it on its own, write
    /// only it into the checkout, put it on the shelf, or throw it away. The first changes what this page
    /// sends and reads the preview again; the others run at once and read the branch again after. Going
    /// back to the whole branch sits beside the first, as the way out of it.
    /// </summary>
    MenuFlyout CommitMenu(CommitRow row)
    {
        var target = _co != null ? ServerWords.Target(_co) : "SVN";
        var menu = new MenuFlyout();
        Item(menu, $"Push only {row.ShortSha}", "\uE898",
            $"Send this commit to {target} on its own, cherry picked onto the snapshot: its own change and nothing the commits under it wrote. "
            + "The commits under and over it stay on the branch. The page shows what would go before anything is sent.",
            () => PickOnly(row));
        Item(menu, "Push the whole branch", "\uE898", "Go back to sending the whole branch in one push.",
            () => _ = WholeBranchAsync()).IsEnabled = _scope.Partial;
        Item(menu, $"Apply only {row.ShortSha} to the checkout", "\uE8DE",
            "Write this commit's own change into the checkout as local changes, and nothing under or over it. Nothing is committed and the branch does not move.",
            () => _ = ApplyOnlyAsync(row));
        menu.Items.Add(new MenuFlyoutSeparator());
        Item(menu, "Shelve this commit", "\uE7B8",
            "Take this commit off the branch and put what it changed on the shelf, like git stash. The commits over it are replayed. Put it back later from Shelved changes.",
            () => _ = TakeOutAsync(row, shelve: true));
        Item(menu, "Discard this commit", "\uE74D",
            "Take this commit out of the branch. The commits over it are replayed. Activity keeps the branch as it was, and the bar offers Undo.",
            () => _ = TakeOutAsync(row, shelve: false));
        return menu;

        static MenuFlyoutItem Item(MenuFlyout into, string text, string glyph, string tip, Action run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            ToolTipService.SetToolTip(item, tip);
            item.Click += (_, _) => run();
            into.Items.Add(item);
            return item;
        }
    }

    /// <summary>
    /// Narrows the push to one commit on its own. The preview is read again with that commit cherry picked
    /// onto the snapshot, so the files, the diff and the checks are what the server would get, and a
    /// commit that needs the ones under it says so before the button is pressed.
    /// </summary>
    void PickOnly(CommitRow row)
    {
        if (_scope.Picked == row.Sha && !_rangeMissing) return;
        _scope = PushScope.Only(row.Sha);
        _through = null;
        _rangeMissing = false;
        _cut = _commitRows.IndexOf(row);
        ShowCommits();
        _ = LoadAsync();
    }

    /// <summary>The same write as Apply without committing, for one commit alone, straight from the menu.</summary>
    async Task ApplyOnlyAsync(CommitRow row)
    {
        var co = Checkout ?? _preview?.Checkout ?? "the checkout";
        if (!await Dialogs.Confirm(this, "Apply only this commit",
            $"Write {row.ShortSha} \"{row.Subject}\" into {co} on its own and stop there? Only what this commit changed is written, cherry picked onto the snapshot, "
            + $"and nothing under or over it. Nothing goes to the server, and {Branch ?? "the branch"} does not move. It lands as local changes to read and commit yourself.",
            "Apply")) return;
        var root = Session.Require();
        ResultBar.IsOpen = false;
        var r = await Runner.Run(Pane, "apply",
            () => Push.Run(root, _worktree, null, interactive: true, scope: PushScope.Only(row.Sha), finish: PushFinish.LeaveInCheckout));
        ShowApplied(r);
        await LoadAsync();
    }

    /// <summary>
    /// Shelves or discards one commit. Every commit over it gets a new sha, so a cut or a pick that named
    /// one of them would name nothing: the page starts again from the whole branch.
    /// </summary>
    async Task TakeOutAsync(CommitRow row, bool shelve)
    {
        ResultBar.IsOpen = false;
        var r = await CommitTakeOut.RunAsync(this, Pane, _worktree, row, Branch ?? _preview?.Branch, shelve);
        if (r == null) return;
        _scope = PushScope.Whole;
        _through = null;
        _rangeMissing = false;
        // Undo renames the same commits back, so a cut or a pick made in between names nothing either.
        CommitTakeOut.Show(ResultBar, Pane, _worktree, r, _co != null ? ServerWords.Target(_co) : "SVN", () =>
        {
            _scope = PushScope.Whole;
            _through = null;
            _rangeMissing = false;
            return LoadAsync();
        });
        await LoadAsync();
    }

    static string Short(string sha) => sha.Length >= 8 ? sha[..8] : sha;

    /// <summary>The left half of the split button. Its right half drops the menu and never gets here.</summary>
    async void Push_Click(SplitButton sender, SplitButtonClickEventArgs e) => await PushAsync();

    async Task PushAsync()
    {
        if (!_canPush || !PushButton.IsEnabled) return;
        var gen = _generation;
        var scope = _scope;
        ShowMode();
        ShowTargets();
        _ = ReadCommitsAsync();
        if (!await Message.AskAsync()) return;
        if (!_canPush || !PushButton.IsEnabled || gen != _generation) return;
        var root = Session.Require();
        var each = EachMode
            ? _commits.Select(c => new PushEach(c.Index, c.Sha, c.Message,
                c.Children.Where(r => r.Custom).ToDictionary(r => r.Wc, r => r.Message, StringComparer.OrdinalIgnoreCase))).ToList()
            : null;
        if (each is { Count: 0 }) return;
        var msg = Push.CleanMessage(_all.Message);
        var own = _repos.Where(r => r.Custom).ToDictionary(r => r.Wc, r => r.Message, StringComparer.OrdinalIgnoreCase);
        await Busy.During(PushButton, async () =>
        {
            ResultBar.IsOpen = false;
            var r = await Runner.Run(Pane, "push", () => each != null
                ? Push.Run(root, _worktree, message: null, interactive: true, each: each)
                : Push.Run(root, _worktree, msg, interactive: true, messageFor: own, scope: scope));
            if (r == null)
            {
                ResultBar.ActionButton = null;
                ResultBar.Severity = InfoBarSeverity.Error;
                ResultBar.Message = "The push did not run. See the log.";
                ResultBar.IsOpen = true;
                SyncPushButton();
                return;
            }
            foreach (var g in r.Groups)
                Pane.Append($"  {(g.Wc.Length == 0 ? "root" : g.Wc),-30} {g.State,-10}" + (g.Label.Length > 0 ? " " + g.Label : "") + (g.Error != null ? "  " + g.Error.Split('\n')[0] : ""));
            foreach (var w in r.Warnings) Pane.Append("warning: " + w);
            // Three outcomes, not two: everything went, the part that was picked went and the rest is
            // waiting on purpose, or something failed. Only the last of those is an error.
            var onPurpose = scope.Partial && r.Groups.All(g => g.State == "committed");
            ResultBar.ActionButton = null;
            ResultBar.Severity = r.AllCommitted || onPurpose ? InfoBarSeverity.Success : InfoBarSeverity.Error;
            ResultBar.Message = r.AllCommitted
                ? $"Pushed. {r.Branch} now equals svn/{r.Checkout} at {r.Label}."
                : onPurpose
                    ? $"Pushed what was picked, at {r.Label}. {r.BranchState}, ready for the next push."
                    : $"Partly pushed. {r.BranchState}. Fix the problem and push again.";
            ResultBar.IsOpen = true;
            _justPushed = r.AllCommitted;
            // The next push starts from the whole of what is left, rather than silently keeping a count
            // that meant something about a branch that has changed under it.
            _scope = PushScope.Whole;
            _through = null;
            // What went is offered again from the list of recent messages, and the box starts empty, so
            // LoadAsync can fill it from the commits that are left. Both commit pages already do this.
            ++_sent.Revision;
            foreach (var group in r.Groups.Where(g => g.State == "committed")) _sent.Repos[group.Wc] = _sent.Revision;
            if (r.AllCommitted || onPurpose)
            {
                // A push of each commit sent the commits' own texts, so the shared box keeps its draft and
                // the recent list is not filled with every one of them.
                if (each == null) { MessageDialog.Remember(msg); _sent.Shared = _sent.Revision; }
                _eachDrafts.Clear();
                _commits = new();
            }
            ClearPublishedDrafts();
            if (!WindowHelper.IsForeground(this))
                Notifications.Show(r.AllCommitted || onPurpose ? "Push done" : "Push stopped half way", ResultBar.Message,
                    Notifications.Action("log", ("path", _worktree)),
                    new Notifications.ToastButton("Open the log", Notifications.Action("log", ("path", _worktree))));
            await LoadAsync();
        }, restoreEnabled: false);
    }

    Button RebaseNowButton()
    {
        var b = new Button { Content = "Rebase now", Tag = new CheckRow { Fix = PushFix.Rebase } };
        ToolTipService.SetToolTip(b, "Put the branch on the latest snapshot now. The push does it anyway; doing it here shows a conflict before the push starts writing.");
        b.Click += Fix_Click;
        return b;
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await Busy.During(sender, () => LoadAsync());

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
