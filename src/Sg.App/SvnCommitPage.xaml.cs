using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sg.Core;
using Windows.System;

namespace Sg.App;

/// <summary>
/// Edits made directly in a checkout: see them, read and edit each diff, revert them whole or one block
/// at a time, ignore what should never have been listed, or commit them straight to the server.
///
/// A file has one diff here: what the server has against the working copy. SVN has no index, and a git
/// clone's own index is its owner's business, so a block goes back to the server's version the way
/// TortoiseSVN's "revert this hunk" does, and the file itself can be edited in place. For a git clone
/// the commit is one commit on the branch it tracks, pushed.
/// </summary>
public sealed partial class SvnCommitPage : SgPage
{
    readonly CheckoutConfig _co;
    List<SvnChangeRow> _rows = new();
    readonly ListFilter _filter;
    readonly bool _autoSelect;
    readonly PageReads _reads = new();
    bool _hasLoaded;

    /// <summary>The file the diff on show was read from, so a block action edits exactly what was read.</summary>
    string? _shownPath;
    string _shownModified = "";
    PatchFile? _shownPatch;

    /// <summary>autoSelect opens with the first file already picked, for a menu entry that names one.</summary>
    public SvnCommitPage(CheckoutConfig co, bool autoSelect = false)
    {
        InitializeComponent();
        _co = co;
        _autoSelect = autoSelect;
        Title = "Changes in the checkout";
        Checkout = co.Name;
        Subtitle = $"{co.Name}   {co.Path}";
        ColumnSplitter.Attach(Splitter);
        Shortcuts.DiffNavigation(this, Diff);
        Shortcuts.Add(this, VirtualKey.Enter, VirtualKeyModifiers.Control, () => { if (CommitButton.IsEnabled) _ = CommitAsync(); });
        Shortcuts.Add(this, VirtualKey.F5, () => _ = LoadAsync(_shownPath));
        FileActions.Attach(Files, n => PathUtil.Join(_co.Path, n.FullPath), ExtendMenu);
        _filter = new ListFilter(Filter, Files, FilesHeader, r => ((SvnChangeRow)r).Display, r => ((SvnChangeRow)r).Group);
        _filter.Picked += OnPicked;
        _filter.ExpectStats = true;
        Message.Minimum = Session.Root?.Config.MinMessageLength ?? 10;
        Message.Confirm = () =>
        {
            if (_co.IsGit) return $"This makes one commit on {ServerWords.Target(_co)} and pushes it, straight from the clone. Everyone can see it. Continue?";
            var groups = _rows.Where(r => r.Checked).Select(r => r.Change.Wc).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            return $"This makes {groups} SVN commit(s) that everyone can see, straight from the checkout. Continue?";
        };
        if (co.IsGit) SayGit();
        Diff.SelectionChanged += SyncBlockButtons;
        Diff.DirtyChanged += SyncBlockButtons;
        Diff.ActionInvoked += OnDiffAction;
        Session.Log.Sink = Pane;
        Pane.ShowReadFeedback = false;
        InitialLoading.Show("Checking for checkout changes…", placeholders: false);
        Unloaded += (_, _) => OnHidden();
    }

    public override void OnShown(bool returning) => _ = LoadAsync(_shownPath);
    public override void OnHidden() { ++_generation; _reads.Cancel(); }

    /// <summary>The page's own words, for a git clone: where the commit goes, and what the ignore list is.</summary>
    void SayGit()
    {
        var target = ServerWords.Target(_co);
        InfoText.Message = $"These are edits made directly in the git clone. Commit makes one commit of the checked ones on {target} and pushes it; other edits stay where they are. "
                           + "A submodule's edits go to its own repository first, and the clone then pins the new commit. Then the snapshot is refreshed.";
        ToolTipService.SetToolTip(DiscardButton, "Put the checked files back the way the server has them; untracked files get deleted. The confirmation keeps a recovery shelf by default, with an option to discard permanently.");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CommitButton, ServerWords.CommitButton(_co));
        ToolTipService.SetToolTip(CommitButton, $"Write the message, then commit the checked changes on {target} and push them. Untracked files are added first. Asks first. Ctrl+Enter opens this too.");
        Message.Title = ServerWords.CommitButton(_co);
        Message.PrimaryButtonText = ServerWords.CommitButton(_co);
        Message.Header = "Commit message for " + target;
    }

    /// <summary>Right click on a line: the file actions, then what can be done to these changes.</summary>
    void ExtendMenu(MenuFlyout menu, TreeNode node)
    {
        var clicked = node.Rows().OfType<SvnChangeRow>().ToList();
        var changes = clicked.Select(r => r.Change).ToList();
        if (changes.Count == 0) return;
        menu.Items.Add(new MenuFlyoutSeparator());
        // Discard and shelve take every checked change when the click lands on one, across working copies:
        // each root or external took a right click of its own before.
        var (target, count) = CheckableRow.MenuTarget(clicked, _rows);
        var paths = target.Select(r => r.Change.Path).ToList();
        var these = count.Length > 0 ? "every checked file" : "these files";
        // A click on one of several checked files can still take that file alone.
        var alone = count.Length > 0 && !(target.Count == clicked.Count && clicked.All(target.Contains));
        var one = clicked.Count == 1 ? "this file" : "these files";
        var clickedPaths = changes.Select(c => c.Path).ToList();

        Add(count.Length > 0 ? "Discard " + count : "Discard", "\uE7A7", $"Put {these} back the way {(_co.IsGit ? "the server" : "SVN")} has them; an unversioned one is deleted. Asks first, and Undo on the bar brings them back.",
            () => RevertAsync(paths));
        if (alone)
            Add("Discard " + one, "\uE7A7", $"Put only {one} back the way {(_co.IsGit ? "the server" : "SVN")} has it; the other checked files stay. Asks first, and Undo on the bar brings it back.",
                () => RevertAsync(clickedPaths));

        var unversioned = changes.Where(c => c.Item == "unversioned").ToList();
        if (unversioned.Count > 0)
            Add("Add to ignore list", "\uE8F8", _co.IsGit
                    ? "Add each of these to the .gitignore of the folder it sits in, so it stops being listed. The .gitignore change is itself a change to commit."
                    : "Set svn:ignore on the folder each of these sits in, so it stops being listed. The property change is itself a change to commit.",
                () => IgnoreAsync(unversioned.Select(c => c.Path).ToList()));

        Add(count.Length > 0 ? "Shelve " + count : "Shelve", "\uE7B8", $"Take {these} out of the checkout and keep them, to put back later. A local edit that blocks a push stops blocking it.",
            () => ShelveAsync(paths));
        if (alone)
            Add("Shelve " + one, "", $"Take only {one} out of the checkout and keep it, to put back later; the other checked files stay.",
                () => ShelveAsync(clickedPaths));

        Add("Copy or move to worktree…", "\uE8C8", "Preview these changes in a new or existing worktree.", () =>
        {
            OpenTransfer(changes.Select(c => c.Path).ToArray());
            return Task.CompletedTask;
        });

        Add("Delete file", "\uE74D", $"Delete these from disk. A versioned file is deleted through {ServerWords.Name(_co)}, so the deletion is a change to commit. Asks first.",
            () => DeleteAsync(changes.ToList()));
        if (changes.Count == 1 && changes[0].Versioned)
            Add("Blame", "\uE7B3", "Who last changed each line of this file, and in which revision.",
                () =>
                {
                    var path = changes[0].Path;
                    Go(() => new BlamePage(path, null, _co) { Checkout = Checkout }, "blame:" + path);
                    return Task.CompletedTask;
                });

        void Add(string text, string glyph, string tip, Func<Task> run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            ToolTipService.SetToolTip(item, tip);
            item.Click += async (_, _) => await run();
            menu.Items.Add(item);
        }
    }

    /// <summary>
    /// Which load the page is on. A read that comes back after another reload started checks this and
    /// drops its answer instead of drawing over the newer one.
    /// </summary>
    int _generation;

    void Transfer_Click(object sender, RoutedEventArgs e) => OpenTransfer(_rows.Where(r => r.Checked).Select(r => r.Change.Path).ToArray());
    void OpenTransfer(string[] paths)
    {
        if (paths.Length == 0) return;
        Go(() => new CheckoutTransferPage(_co, paths), "transfer:" + _co.Name);
    }

    /// <summary>reselect keeps one file open across a reload, for example after a block of it was reverted.</summary>
    async Task LoadAsync(string? reselect = null)
    {
        var root = Session.Require();
        var gen = ++_generation;
        using var read = _reads.Begin();
        if (!_hasLoaded) InitialLoading.Show("Checking for checkout changes…", placeholders: false);
        else { RefreshProgress.IsIndeterminate = true; RefreshProgress.Visibility = Visibility.Visible; }
        FilledGate.IsEnabled = Clean.IsEnabled = false;
        var changes = await read.Run(Pane, () => Ops.CheckoutChanges(root, _co));
        if (!read.Current || gen != _generation) return;
        InitialLoading.Hide(); RefreshProgress.IsIndeterminate = false; RefreshProgress.Visibility = Visibility.Collapsed;
        FilledGate.IsEnabled = Clean.IsEnabled = true;
        if (changes == null)
        {
            if (!_hasLoaded)
            {
                Clean.Title = "Couldn't read checkout changes"; Clean.Glyph = "\uE946";
                Clean.Text = "Refresh to try again. The error details are in the log."; Clean.Show();
            }
            return;
        }
        _hasLoaded = true;
        Clean.Title = "The checkout is clean"; Clean.Glyph = "\uE73E";
        Clean.Text = "Nothing is edited directly in the checkout. Work that belongs to a branch lives in its worktree.";
        _rows = changes.Select(c => new SvnChangeRow
        {
            Change = c,
            Checked = c.Versioned && c.Item is not ("conflicted" or "obstructed"),
            Display = $"{c.Code}  {(c.Wc.Length == 0 ? "root" : c.Wc)}  {c.Path}",
        }).ToList();
        foreach (var r in _rows) r.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(SvnChangeRow.Checked)) SyncCommitButton(); };
        _filter.SetItems(_rows, "Changes");
        Clean.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Filled.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var groups = changes.Select(c => c.Wc).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Summary.Text = _rows.Count == 0 ? "" : $"{_rows.Count} change(s) in {groups} working cop{(groups == 1 ? "y" : "ies")}. Unversioned files are unchecked.";
        SyncCommitButton();
        _ = ShelfActions.ShowCountAsync(ShelfButton, CleanShelfButton, _co.Name, null, () => gen == _generation);
        if (reselect != null)
            _filter.Select(r => ((SvnChangeRow)r).Change.Path.Equals(reselect, StringComparison.OrdinalIgnoreCase));
        else if (_autoSelect && !_filter.HasPick) _filter.SelectFirstFile();
        if (_rows.Count == 0) { Clear(); Diff.ShowText("", "the checkout is clean"); return; }

        // svn has no way to count lines without handing over the whole patch, so this one read is both
        // the "all files" view and the numbers beside each row. Nobody waits for it: on a checkout with
        // hundreds of edits it is seconds, and the list and the buttons work without it.
        var wcs = changes.Where(c => c.Versioned).Select(c => c.Wc).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        const string title = "all versioned changes in the checkout, unified. Unversioned files are not in it.";
        if (!_filter.HasPick) { Clear(); Diff.BeginLoading(title); }
        _ = ShowPatchAsync(gen, wcs, title);
    }

    async Task ShowPatchAsync(int gen, List<string> wcs, string title)
    {
        var root = Session.Require();
        var vcs = root.Vcs(_co);
        var wanted = !_filter.HasPick;
        // One process per working copy, and a lazy Select ran them one after another inside the one
        // Task.Run. Fan.Map runs them side by side and keeps the input order, so the joined patch is the same.
        var patch = await Task.Run(() =>
            string.Join("\n", Fan.Map(wcs, wc => vcs.DiffLocal(root, _co, wc.Length == 0 ? "." : wc))));
        if (gen != _generation) return;
        _filter.SetStats(DiffStats.Parse(patch));
        if (wanted && !_filter.HasPick) Diff.ShowUnified(patch, title);
    }

    void Clear()
    {
        _shownPath = null;
        _shownPatch = null;
        _shownModified = "";
        Diff.SetActions(Array.Empty<DiffView.DiffAction>());
    }

    async void OnPicked(TreeNode node)
    {
        var root = Session.Require();
        var vcs = root.Vcs(_co);
        Clear();
        if (node.Row is not SvnChangeRow row || (node.IsFolder && Directory.Exists(PathUtil.Join(_co.Path, row.Change.Path))))
        {
            // A folder, or a whole working copy: every versioned change under it, as one patch.
            var folder = node.FullPath;
            var title = $"{(folder.Length == 0 ? "root" : folder)}   {node.FileCount} file(s), BASE → working copy, unified. Unversioned files are not in it.";
            Diff.BeginLoading(title);
            var patch = await Task.Run(() => vcs.DiffLocal(root, _co, folder.Length == 0 ? "." : folder));
            if (_filter.IsCurrent(node)) Diff.ShowUnified(patch, title);
            return;
        }
        var c = row.Change;
        var abs = PathUtil.Join(_co.Path, c.Path);
        if (Directory.Exists(abs))
        {
            Diff.ShowText("folder: " + c.Path + (c.Item == "unversioned" ? "\n\nUnversioned. Checking it adds everything under it." : ""), c.Path);
            return;
        }
        // A block can go back to BASE when there is a BASE and a file on disk to write.
        var hasBase = c.Item is "modified" or "replaced";

        var sides = await Diff.ShowFileAsync(c.Path, $"{c.Path}   BASE → working copy", new DiffView.Reads(
                () => c.Item is "unversioned" or "added" ? "" : vcs.BaseText(root, _co, c.Path),
                () => File.Exists(abs) ? ReadTextSafe(abs) : "",
                () => hasBase ? vcs.DiffLocal(root, _co, c.Path) : ""),
            () => _filter.IsCurrent(node), editable: File.Exists(abs));

        if (sides == null) return;
        _shownPath = c.Path;
        _shownModified = sides.Value.Modified;
        _shownPatch = hasBase ? Patch.FileFor(Patch.Parse(sides.Value.Unified), c.Path) : null;
        Diff.SetActions(hasBase
            ? new[] { DiffBlocks.DiscardToBaseAction, DiffBlocks.SaveAction, DiffBlocks.UndoAction }
            : new[] { DiffBlocks.SaveAction, DiffBlocks.UndoAction });
        SyncBlockButtons();
    }

    /// <summary>What the buttons over the diff say and whether they are on, for wherever the cursor is now.</summary>
    void SyncBlockButtons()
    {
        var blocks = DiffBlocks.Under(_shownPatch, Diff.Selection);
        Diff.SetActionState(DiffBlocks.DiscardToBase, blocks.Count > 0, DiffBlocks.Label("Discard", blocks));
        Diff.SetActionState(DiffBlocks.Save, Diff.IsDirty);
        Diff.SetActionState(DiffBlocks.Undo, Diff.IsDirty);
    }

    async void OnDiffAction(string id)
    {
        if (id == DiffBlocks.Save) { await SaveAsync(); return; }
        if (id == DiffBlocks.Undo) { await LoadAsync(_shownPath); return; }
        if (id != DiffBlocks.DiscardToBase) return;

        var path = _shownPath;
        var blocks = DiffBlocks.Under(_shownPatch, Diff.Selection);
        if (path == null || blocks.Count == 0) return;
        if (Diff.IsDirty)
        {
            await Dialogs.Info(this, "Unsaved edits", "The editor holds changes the file on disk does not. Save them, or undo them, before discarding a block.");
            return;
        }
        // A revert writes the file back to BASE. SVN has no index to hold the change and nothing on this
        // page has committed it anywhere, so what it takes out has no other copy left.
        var permanent = await Discards.Confirm(this, "Discard " + DiffBlocks.Label("discard", blocks).ToLowerInvariant(),
            $"Put {(blocks.Count == 1 ? "this block" : $"these {blocks.Count} blocks")} of {path} back the way {(_co.IsGit ? "the server" : "SVN")} has them?", blocks: true);
        if (permanent == null) return;
        var abs = PathUtil.Join(_co.Path, path);
        var before = _shownModified;
        var what = DiffBlocks.Label("discard", blocks).ToLowerInvariant() + " of " + path;
        var written = await Runner.Run(Pane, what, () =>
        {
            var file = TextFile.Read(abs);
            if (file.Text != before) throw new SgException("the file changed on disk since this diff was read. Refresh, then pick the block again.");
            var after = Patch.Reverse(file.Text, blocks);
            TextFile.Write(abs, after, file.Encoding);
            return new { After = after, file.Encoding };
        });
        if (written == null) return;
        if (permanent.Value) Discards.AnnouncePermanent(ResultBar, what);
        else Discards.Announce(ResultBar, what, "The text it wrote over is kept until the bar is closed.",
            Discards.Rewrite(Pane, abs, before, written.After, written.Encoding), () => LoadAsync(reselect: path));
        await LoadAsync(reselect: path);
    }

    /// <summary>The editor's text goes to disk. The file must still hold what the diff was read from.</summary>
    async Task SaveAsync()
    {
        var path = _shownPath;
        if (path == null || !Diff.IsDirty) return;
        var text = await Diff.ModifiedTextAsync();
        var abs = PathUtil.Join(_co.Path, path);
        var before = _shownModified;
        var ok = await Runner.Run(Pane, "save " + path, () =>
        {
            var file = TextFile.Read(abs);
            if (file.Text != before) throw new SgException("the file changed on disk while it was open here. Refresh, then edit it again.");
            TextFile.Write(abs, text, file.Encoding);
        });
        if (!ok) return;
        Diff.MarkSaved();
        await LoadAsync(reselect: path);
    }

    static string ReadTextSafe(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 4 * 1024 * 1024) return "\0";
            return TextFile.Read(path).Text;
        }
        catch (IOException) { return ""; }
    }

    /// <summary>The box over the list: anything unchecked checks everything, and a full list unchecks it all.</summary>
    void All_Click(object sender, RoutedEventArgs e)
    {
        var on = _rows.Any(r => !r.Checked);
        foreach (var r in _rows) r.Checked = on;
        SyncCommitButton();
    }

    List<string> Checked() => _rows.Where(r => r.Checked).Select(r => r.Change.Path).ToList();

    /// <summary>The button opens the message once something is ticked; the message decides whether the commit can go.</summary>
    void SyncCommitButton()
    {
        var picked = _rows.Count(r => r.Checked);
        AllCheck.IsEnabled = _rows.Count > 0;
        AllCheck.IsChecked = picked == 0 ? false : picked == _rows.Count ? true : null;
        CommitButton.IsEnabled = picked > 0;
        var target = ServerWords.Target(_co);
        ActionHint.SetHelp(CommitButton, picked > 0 ? $"Review the message and commit the selected files to {target}." : $"Select at least one changed file to commit to {target}.");
        Message.Ready = picked > 0;
        CommitLabel.Text = ServerWords.CommitButton(_co, picked);
    }

    /// <summary>The left half of the split button. Its right half drops the menu and never gets here.</summary>
    async void Commit_Click(SplitButton sender, SplitButtonClickEventArgs e) => await CommitAsync();

    async Task CommitAsync()
    {
        if (!await Message.AskAsync()) return;
        var root = Session.Require();
        var paths = Checked();
        var msg = Message.Clean;
        await Busy.During(CommitButton, async () =>
        {
            ResultBar.IsOpen = false;
            var r = await Runner.Run(Pane, _co.IsGit ? "git commit and push" : "svn commit", () => Ops.SvnCommit(root, _co, paths, msg));
            if (r != null)
            {
                foreach (var g in r.Groups)
                    Pane.Append($"  {(g.Wc.Length == 0 ? "root" : g.Wc),-30} {g.State,-10}" + (g.Label.Length > 0 ? " " + g.Label : "") + (g.Error != null ? "  " + g.Error.Split('\n')[0] : ""));
                ResultBar.ActionButton = null;
                ResultBar.Severity = r.AllCommitted ? InfoBarSeverity.Success : InfoBarSeverity.Error;
                ResultBar.Message = r.AllCommitted
                    ? $"Committed. Snapshot is now {r.Sync?.Label}."
                    : "Some working copies did not commit. See the log. Their changes stay in the checkout.";
                ResultBar.IsOpen = true;
                if (r.AllCommitted) { MessageDialog.Remember(msg); Message.Text = ""; }
            }
            await LoadAsync();
        }, restoreEnabled: false);
    }

    async Task RevertAsync(List<string> paths)
    {
        if (paths.Count == 0) { await Dialogs.Info(this, "Nothing checked", "Check the changes to revert."); return; }
        var root = Session.Require();
        var what = paths.Count == 1 ? $"the changes in {paths[0]}" : $"{paths.Count} change(s) in the checkout";
        var permanent = await Discards.Confirm(this, "Discard changes",
            $"Put {what} back the way {(_co.IsGit ? "the server" : "SVN")} has them? Unversioned files get deleted."
            + (_co.IsGit ? "" : "\n\nSVN property changes cannot be saved on a recovery shelf."));
        if (permanent == null) return;
        // The shelf is the discard: saving one reverts the files. What it cannot hold is reverted the old way.
        var result = await Discards.RunAsync(Pane, _co.Path, paths,
            rest => Ops.SvnRevert(root, _co, rest.ToList(), deleteUnversioned: true), permanent.Value);
        Discards.Report(ResultBar, Pane, what, result, () => LoadAsync());
        await LoadAsync();
    }

    /// <summary>
    /// svn:ignore on the folder each file sits in, the way TortoiseSVN does it; for a git clone, a line in
    /// that folder's .gitignore. Either change is itself a local change of that folder, so the list gains it
    /// and the next commit of that folder carries it.
    /// </summary>
    async Task IgnoreAsync(List<string> paths)
    {
        if (paths.Count == 0) return;
        var what = paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{paths.Count} name(s)";
        if (!await Dialogs.Confirm(this, "Add to ignore list", _co.IsGit
                ? $"Add {what} to the .gitignore of the containing folder? The .gitignore change is a change of that folder, and goes to the server with the next commit of it."
                : $"Add {what} to svn:ignore on the containing folder? The property change is a change of that folder, and goes to the server with the next commit of it.", "Ignore")) return;
        var root = Session.Require();
        await Runner.Run(Pane, _co.IsGit ? ".gitignore" : "svn:ignore", () =>
        {
            foreach (var group in paths.GroupBy(p => PathUtil.Rel(Path.GetDirectoryName(p) ?? ""), StringComparer.OrdinalIgnoreCase))
                root.Vcs(_co).Ignore(root, _co, group.Key, group.Select(p => Path.GetFileName(p)));
        });
        await LoadAsync();
    }

    async Task DeleteAsync(List<CheckoutChange> changes)
    {
        if (changes.Count == 0) return;
        var what = changes.Count == 1 ? changes[0].Path : $"{changes.Count} file(s)";
        if (!await Dialogs.Confirm(this, "Delete from disk", $"Delete {what}? A versioned file is deleted through {ServerWords.Name(_co)}, so the deletion is a change to commit. This cannot be undone.", "Delete")) return;
        var root = Session.Require();
        await Runner.Run(Pane, "delete", () =>
        {
            var versioned = changes.Where(c => c.Versioned && c.Item != "deleted").Select(c => c.Path).ToList();
            if (versioned.Count > 0) root.Vcs(_co).Remove(root, _co, versioned);
            foreach (var c in changes.Where(c => !c.Versioned))
            {
                var abs = PathUtil.Join(_co.Path, c.Path);
                if (File.Exists(abs)) File.Delete(abs);
                else if (Directory.Exists(abs)) Directory.Delete(abs, recursive: true);
            }
        });
        await LoadAsync();
    }

    /// <summary>
    /// The checked changes leave the checkout and wait in the store. This is the way out of the refusal a
    /// push makes when the checkout has an edit on a file the branch also changed: shelve, push, put back.
    /// </summary>
    async Task ShelveAsync(List<string> paths)
    {
        if (paths.Count == 0) { await Dialogs.Info(this, "Nothing checked", "Check the changes to shelve."); return; }
        var what = paths.Count == 1
            ? "Put the changes to " + paths[0] + " aside."
            : $"Put {paths.Count} change(s) of {_co.Name} aside.";
        var r = await ShelfActions.SaveAsync(this, Pane, _co.Path, paths, what, ShelfActions.Suggest(paths));
        if (r == null) return;
        ResultBar.ActionButton = null;
        ResultBar.Severity = r.LeftBehind.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        ResultBar.Message = $"{r.Shelf.Count} file(s) are on the shelf as \"{r.Shelf.Title}\". The checkout holds what {(_co.IsGit ? "the server" : "SVN")} has for them again."
                            + ShelfActions.LeftBehindNote(r);
        ResultBar.IsOpen = true;
        await LoadAsync();
    }

    async void Shelve_Click(object sender, RoutedEventArgs e) => await RunCheckedActionAsync(() => ShelveAsync(Checked()));

    void Shelf_Click(object sender, RoutedEventArgs e) =>
        Go(() => new ShelfPage(_co) { Checkout = _co.Name }, "shelf:" + _co.Name);

    async void Revert_Click(object sender, RoutedEventArgs e) => await RunCheckedActionAsync(() => RevertAsync(Checked()));

    /// <summary>
    /// Shelve and Discard come from the menu of Commit, so the split button shows the work running.
    /// Whether it is on afterwards follows the fresh list, a cancelled dialog included.
    /// </summary>
    async Task RunCheckedActionAsync(Func<Task> action)
    {
        try { await Busy.During(CommitButton, action, restoreEnabled: false); }
        finally { SyncCommitButton(); }
    }

    async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        // The same rule the git changes page follows: a reload replaces what is in the editor, so it asks.
        if (Diff.IsDirty && !await Dialogs.Confirm(this, "Unsaved edits",
                $"The editor holds changes {_shownPath} on disk does not have. Refreshing reads the file again and loses them.", "Refresh anyway"))
            return;
        await Busy.During(sender, () => LoadAsync(_shownPath));
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
