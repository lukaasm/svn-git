using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sg.Core;
using Windows.System;

namespace Sg.App;

/// <summary>
/// The overview: checkouts in the left pane, the page for the selected one on the right, and behind
/// it every page a checkout or a worktree leads to, with the back and forward stack over them. This
/// window owns the state of the root: the status, what the server said, and the pane that shows both.
/// </summary>
public sealed partial class MainWindow : Window
{
    readonly string? _startAction;
    readonly string? _startPath;
    StatusResult? _status;
    CheckoutRow? _current;
    bool _restoringSelection;
    bool _syncingPane;
    int _generation;
    string? _navigationRoot;
    (SgPage Page, SgRoot Root, string Name)? _registeredCheckout;
    bool _checking;
    /// <summary>
    /// A check was asked for while one was already running. The one running belongs to a state that has
    /// since been thrown away, so it abandons itself on the generation guard: without this the badges
    /// were never written at all, and the card sat under a ring that never stopped.
    /// </summary>
    bool _recheckWanted;

    /// <summary>What the server last said about each checkout. Sync and Refresh forget one to ask again.</summary>
    internal readonly Dictionary<string, RemoteCheckResult> Remote = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Why the last check of a checkout failed, kept beside the successes. Without it a refused server
    /// left no trace at all, and every later look at the card read "no answer yet": the ring came back
    /// and spun for the life of the window over the words "checking the server...".
    /// </summary>
    internal readonly Dictionary<string, string> RemoteErrors = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>How many files are edited directly in each checkout.</summary>
    internal readonly Dictionary<string, int> LocalEdits = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Each checkout's count, kept until a file under it changes: svn status took most of a second per refresh.</summary>
    readonly EditCounts _editCounts = new();

    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _monitor;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _updates;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _backup;
    readonly UiRefresh _taskRefresh;
    readonly UiRefresh _backupRefresh;
    int _backupMinutes = -1;
    bool _backingUp;
    /// <summary>Names a backup conflict or a newer-remote was already toasted for: a lasting state is said once, not every timer tick.</summary>
    HashSet<string> _backupAlerted = new(StringComparer.Ordinal);
    UpdateCheck? _update;
    bool _updating;

    /// <summary>The one overview page. The pane points it at a checkout; it lives as long as the window.</summary>
    internal readonly CheckoutPage Overview;

    StatusStrip Pane => Overview.Strip;

    public MainWindow(string? startAction = null, string? startPath = null)
    {
        InitializeComponent();
        _taskRefresh = new(DispatcherQueue, RefreshTasks);
        _startAction = startAction;
        _startPath = startPath;
        WindowHelper.Chrome(this, AppTitleBar, 1280, 820);
        Title = "sg";
        Overview = new CheckoutPage(this);
        Session.Log.Sink = Pane;
        Host.Window = this;
        Tasks.Navigation = Host;
        Host.Tasks = Tasks;
        Host.Changed += SyncHeader;
        Host.AttachShortcuts((FrameworkElement)Content, escapeCloses: false);
        _monitor = DispatcherQueue.CreateTimer();
        _monitor.Tick += (_, _) => _ = MonitorTickAsync();
        ArmMonitor();
        _updates = DispatcherQueue.CreateTimer();
        _updates.Tick += (_, _) => _ = CheckUpdateAsync();
        ArmUpdates();
        _backup = DispatcherQueue.CreateTimer();
        _backup.IsRepeating = false;
        _backup.Tick += (_, _) => _ = BackupTickAsync();
        _backupRefresh = new(DispatcherQueue, ArmBackup);
        Session.Settings.Saved += BackupSettingsSaved;
        ArmBackup();
        Nav.Loaded += (_, _) => DispatcherQueue.TryEnqueue(EnglishChrome);
        RecoveryNotice.Closing += RecoveryNotice_Closing;
        GitNotice.Closed += GitNotice_Closed;
        Shortcuts.Add(this, VirtualKey.F5, () => _ = RefreshAllAsync());
        Shortcuts.Add(this, VirtualKey.K, VirtualKeyModifiers.Control, () => _ = QuickJump.ShowAsync(this, JumpEntries()));
        MonitorService.Changed += UpdateMonitorBadge;
        Session.Tasks.StateChanged += TasksChanged;
        // Opening or closing the pane swaps which of the two unread markers is on show.
        Nav.PaneOpened += (_, _) => UpdateMonitorBadge();
        Nav.PaneClosed += (_, _) => UpdateMonitorBadge();
        Closed += (_, _) =>
        {
            _monitor.Stop(); _updates.Stop(); _backup.Stop();
            Session.Settings.Saved -= BackupSettingsSaved;
            Session.SetNextBackup(null);
            MonitorService.Changed -= UpdateMonitorBadge;
            Session.Tasks.StateChanged -= TasksChanged;
        };
        UpdateMonitorBadge();
        MonitorItem.Visibility = MonitorService.Enabled ? Visibility.Visible : Visibility.Collapsed;
        Updates.Sweep();
        ShowOverview((CheckoutRow?)null);
        _ = RefreshAsync(runStartAction: true);
        _ = CheckUpdateAsync();
        DebugTestRun.ReplayTasks();
    }

    IReadOnlyList<RecoveryItem> _recovery = [];
    string? _recoveryRoot;
    /// <summary>
    /// The banner is for work nothing else on screen shows. A stopped pull in a worktree already has
    /// its card saying so, with the button that finishes it, and Activity counts it; a banner on top
    /// was the same fact a third time. What is left is work with no card to show it: a worktree that is
    /// gone, or an operation that stopped before it made one. Activity lists all of them, so the banner
    /// stays down while it is open.
    /// </summary>
    List<RecoveryItem> Unshown() => _recovery.Where(r => r.Path.Length == 0 || _status?.Worktrees.Any(w => !w.Missing
        && Path.GetFullPath(w.Path).TrimEnd('\\', '/').Equals(Path.GetFullPath(r.Path).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) != true).ToList();

    void ShowRecovery()
    {
        var unshown = Unshown();
        var visible = _recoveryRoot == Session.Root?.RootPath && unshown.Count > 0 && Host.Current is not ActivityPage
            && Session.Root != null && Session.Tasks.Blocking(Session.Root.RootPath) == null;
        RecoveryNotice.IsOpen = visible;
        if (!visible) return;
        RecoveryNotice.Title = unshown.Count == 1 ? unshown[0].Title : $"{unshown.Count} unfinished operations";
        RecoveryNotice.Message = unshown.Count == 1 ? unshown[0].Detail : "Saved work needs attention. Review each operation in Activity before continuing.";
        RecoveryButton.Content = unshown.Count == 1 ? unshown[0].Action : "Review recovery";
        RecoveryNotice.IsClosable = unshown.Any(i => i.Operations?.Count > 0);
        // WinUI names the close button in the Windows display language, and here it dismisses for good.
        foreach (var child in Descendants(RecoveryNotice))
        {
            if (child is not Button { Name: "CloseButton" } close) continue;
            AutomationProperties.SetName(close, "Dismiss");
            AutomationProperties.SetAutomationId(close, "RecoveryDismiss");
            ToolTipService.SetToolTip(close, unshown.Count == 1 ? "Dismiss this operation" : "Dismiss these operations");
        }
    }

    /// <summary>The banner's close button dismisses what it lists, after asking; it never just hides the banner until the next refresh.</summary>
    void RecoveryNotice_Closing(InfoBar sender, InfoBarClosingEventArgs args)
    {
        if (args.Reason != InfoBarCloseReason.CloseButton) return;
        args.Cancel = true;
        _ = DismissRecoveryAsync();
    }

    async Task DismissRecoveryAsync()
    {
        if (_recoveryRoot != Session.Root?.RootPath || Session.Root is not { } root) return;
        var items = Unshown().Where(i => i.Operations?.Count > 0).ToList();
        if (items.Count == 0 || !await Dialogs.ConfirmDismiss(this, items.Select(i => i.Title).ToList())) return;
        var ids = items.SelectMany(i => i.Operations!).ToList();
        await Runner.Run(Pane, items.Count == 1 ? "Dismiss operation" : $"Dismiss {items.Count} operations",
            () => ids.Select(id => Operations.FinishReview(root, id)).ToList());
    }

    void Recovery_Click(object sender, RoutedEventArgs e)
    {
        if (_recoveryRoot != Session.Root?.RootPath) return;
        var unshown = Unshown();
        if (unshown.Count == 1 && !unshown[0].Gone && Directory.Exists(unshown[0].Path))
        {
            var item = unshown[0];
            if (item.Replay) Host.Go(() => new ConflictPage(item.Path), "resolve:" + item.Path);
            else Host.Go(() => new UpdateBranchPage(item.Path), "update-branch:" + item.Path);
        }
        else Host.Go(() => new ActivityPage(), "activity");
    }

    string _finishedTasks = "";
    string _pendingTrees = "";
    void TasksChanged() => _taskRefresh.Request();
    void RefreshTasks()
    {
        ShowRecovery();
        var pending = string.Join("|", Session.Tasks.Snapshot().Where(t => t.Active && t.Worktree != null && t.Root == Session.Root?.RootPath).Select(t => t.Id));
        if (pending != _pendingTrees)
        {
            _pendingTrees = pending;
            Overview.Show(_current, _status);
        }
        var finished = string.Join("|", Session.Tasks.Snapshot().Where(t => !t.Active && t.Root == Session.Root?.RootPath).Select(t => t.Id));
        if (finished == _finishedTasks) return;
        _finishedTasks = finished;
        _ = RefreshAsync();
    }

    /// <summary>
    /// WinUI supplies the settings entry and the pane toggle itself and labels them in the Windows
    /// display language. Every other string in this app is English, so relabel those two.
    /// </summary>
    void EnglishChrome()
    {
        if (Nav.SettingsItem is NavigationViewItem settings)
        {
            settings.Content = "Settings";
            AutomationProperties.SetName(settings, "Settings");
            ToolTipService.SetToolTip(settings, "Settings");
        }
        foreach (var child in Descendants(Nav))
        {
            if (child is not Button b || b.Name != "TogglePaneButton") continue;
            AutomationProperties.SetName(b, "Navigation");
            ToolTipService.SetToolTip(b, "Navigation");
        }
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    // ---- the header over the page: path, subtitle, back and forward ----

    /// <summary>
    /// The path over the page and the pane's selection both follow the host, so back and forward
    /// move them the same way a click does. Written from the page's checkout and branch, not by the
    /// page: a page does not know whether it is behind the pane or in a window of its own.
    /// </summary>
    void SyncHeader()
    {
        var page = Host.Current;
        var crumbs = new List<Crumb>();
        if (page is CheckoutPage) crumbs.Add(new Crumb(page.Title));
        else
        {
            if (page?.Checkout is { } co)
            {
                crumbs.Add(new Crumb(co, () => ShowOverview(co)));
                if (page.Branch is { } br) crumbs.Add(new Crumb(br, () => { ShowOverview(co); Overview.Expand(br); }));
            }
            crumbs.Add(new Crumb(page?.Title ?? "sg"));
        }
        Crumbs.ItemsSource = crumbs;
        SubtitleText.Text = page?.Subtitle ?? "";
        SubtitleText.Visibility = string.IsNullOrEmpty(page?.Subtitle) ? Visibility.Collapsed : Visibility.Visible;
        Nav.IsBackEnabled = Host.CanGoBack;
        ForwardButton.Visibility = Host.CanGoForward ? Visibility.Visible : Visibility.Collapsed;
        ActivityItem.IsEnabled = ReviewInboxItem.IsEnabled = Session.Root != null;
        ShowRecovery();

        // The pane highlights the checkout the page is about, the monitor, or the settings. Storage is in
        // the dots menu and has no row to light, so its page clears the selection like any other.
        var key = Host.CurrentKey ?? "";
        object? select = key switch
        {
            "settings" => Nav.SettingsItem,
            "monitor" => MonitorItem,
            "activity" => ActivityItem,
            "review-inbox" => ReviewInboxItem,
            _ when page?.Checkout != null => Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as CheckoutRow)?.Name == page.Checkout),
            _ => null,
        };
        // A page without a checkout must clear an old footer selection too. Otherwise returning
        // from Activity leaves it selected, and selecting it again does not navigate.
        if (ReferenceEquals(Nav.SelectedItem, select)) return;
        _syncingPane = true;
        try { Nav.SelectedItem = select; }
        finally { _syncingPane = false; }
    }

    void Crumbs_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args) => (args.Item as Crumb)?.Go?.Invoke();

    void Nav_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args) => Host.Back();

    void Forward_Click(object sender, RoutedEventArgs e) => Host.Forward();

    /// <summary>
    /// The overview page for one checkout, by name. Going to the checkout that is already behind
    /// this page steps back to it, so the stack does not grow a copy for every crumb click.
    /// </summary>
    void ShowOverview(string? name)
    {
        var row = name == null ? null : Nav.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag as CheckoutRow).FirstOrDefault(r => r?.Name == name);
        ShowOverview(row);
    }

    void ShowOverview(CheckoutRow? row)
    {
        var key = row == null ? "overview" : "checkout:" + row.Name;
        if (Host.CurrentKey != key && Host.BackTo(key)) { Overview.Show(row, _status); return; }
        Host.Go(() => { Overview.Show(row, _status); return Overview; }, key);
    }

    /// <summary>Open a completed checkout after status publishes it. A newer refresh may supersede
    /// this one; navigation follows whichever read succeeds, only while the submitting page is current.</summary>
    internal void CheckoutRegistered(SgPage page, SgRoot root, string name)
    {
        if (Session.Root != root || Host.Current != page) return;
        _registeredCheckout = (page, root, name);
        _ = RefreshAsync();
    }

    bool OpenRegisteredCheckout()
    {
        if (_registeredCheckout is not { } request) return false;
        if (Session.Root != request.Root || Host.Current != request.Page)
        {
            _registeredCheckout = null;
            return false;
        }
        var row = Nav.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag as CheckoutRow)
            .FirstOrDefault(r => r?.Name == request.Name);
        if (row == null) return false;
        _registeredCheckout = null;
        _current = row;
        ShowOverview(row);
        return true;
    }

    // ---- updates ----

    /// <summary>The periodic GitHub build check. Same shape as the server check below.</summary>
    void ArmUpdates()
    {
        var minutes = Session.Settings.UpdateCheckMinutes;
        _updates.Stop();
        if (minutes <= 0) return;
        _updates.Interval = TimeSpan.FromMinutes(minutes);
        _updates.IsRepeating = true;
        _updates.Start();
    }

    async Task CheckUpdateAsync()
    {
        ArmUpdates();
        if (_updating || Session.Settings.UpdateCheckMinutes <= 0) return;
        var check = await Updates.CheckAsync();
        if (check == null || !check.Newer) return;

        var first = _update == null || _update.Remote.RunId != check.Remote.RunId;
        _update = check;
        ToolTipService.SetToolTip(UpdateItem,
            $"A newer sg build is on GitHub.\n\nInstalled: {check.Local?.ToString() ?? "unknown build"}\n"
            + $"Newest: {check.Remote}\n\n"
            + $"Pressing this closes sg, writes the build over {Updates.InstallDir()}, then opens sg again.");
        UpdateItem.Visibility = Visibility.Visible;
        if (!first) return;
        Pane.Append($"{DateTime.Now:HH:mm}  update: {check.Remote} is ready to install.");
        Notifications.Show("A newer sg build is ready", check.Remote + ". Update and restart installs it.",
            Notifications.Action("overview"), new Notifications.ToastButton("Update and restart", Notifications.Action("update")));
    }

    // ---- backups ----

    void BackupSettingsSaved() => _backupRefresh.Request();

    /// <summary>Only an interval change restarts the clock; navigation and unrelated settings do not.</summary>
    void ArmBackup()
    {
        var minutes = Math.Max(0, Session.Settings.BackupMinutes);
        if (_backupMinutes == minutes) return;
        _backupMinutes = minutes;
        StartBackupInterval();
    }

    void StartBackupInterval()
    {
        _backup.Stop();
        if (_backupMinutes <= 0) { Session.SetNextBackup(null); return; }
        _backup.Interval = TimeSpan.FromMinutes(_backupMinutes);
        Session.SetNextBackup(DateTimeOffset.Now + _backup.Interval);
        _backup.Start();
    }

    async Task BackupTickAsync()
    {
        StartBackupInterval();
        if (_backupMinutes <= 0) return;
        await BackupAsync(quiet: true);
    }

    /// <summary>
    /// Every branch, the uncommitted changes and the shelves, to the backup repository. Quiet is the
    /// timer: a line in the log when something went, a toast when something was refused. Loud is a
    /// button: the strip shows the run.
    /// </summary>
    internal async Task<BackupResult?> BackupAsync(bool quiet)
    {
        var root = Session.Root;
        if (root == null || !Backup.Configured(root)) return null;
        var blocker = Session.Tasks.Blocking(root.RootPath);
        if (_backingUp || blocker != null)
        {
            if (quiet) Session.SkipBackup(root, blocker);
            return null;
        }
        Session.ClearBackupSkip(root);
        _backingUp = true;
        Session.BackingUp = true;
        Overview.RepaintWorktrees();
        try
        {
            var res = await Runner.Run(Pane, quiet ? "Scheduled backup" : "Backup", () => Backup.Run(root));
            if (res == null) return null;
            var rejected = res.Items.Where(i => i.Rejected).Select(i => i.Name).ToList();
            var behind = res.Items.Where(i => i.Behind).Select(i => i.Name).ToList();
            var failed = res.Items.Where(i => i.Failed).ToList();
            if (!quiet || res.Pushed > 0 || rejected.Count > 0 || behind.Count > 0 || failed.Count > 0)
                Pane.Append($"{DateTime.Now:HH:mm}  " + BackupPage.Sentence(res));
            if (rejected.Count > 0) Pane.Append(res.Items.First(i => i.Rejected).Why ?? "");
            foreach (var i in failed) Pane.Append($"{i.Kind} {i.Name}: {i.Why}");

            // A conflict, a newer remote and a failure are lasting states, not fresh events: the timer would raise
            // the same toast every few minutes. Toast a name once, when it first appears, and again only if it clears and returns.
            var failedNames = failed.Select(i => i.Kind + " " + i.Name).ToList();
            var alert = rejected.Concat(behind).Concat(failedNames).ToHashSet(StringComparer.Ordinal);
            var freshReject = rejected.Where(n => !_backupAlerted.Contains(n)).ToList();
            var freshBehind = behind.Where(n => !_backupAlerted.Contains(n)).ToList();
            var freshFailed = failed.Where(i => !_backupAlerted.Contains(i.Kind + " " + i.Name)).ToList();
            _backupAlerted = alert;
            if (quiet && freshFailed.Count > 0)
                Notifications.Show("Backup failed for " + string.Join(", ", freshFailed.Select(i => i.Name).Distinct()),
                    (freshFailed[0].Why ?? "The push did not go.").Split('\n')[0],
                    Notifications.Action("overview", ("checkout", _current?.Name ?? "")),
                    new Notifications.ToastButton("Open backup", Notifications.Action("backup", ("checkout", _current?.Name ?? ""))));
            // The toast carries the pull for the first two names: the thing to do, one press away, rather
            // than a page to find it on. The rest are on their cards and on the Backup page.
            else if (quiet && freshReject.Count > 0)
                Notifications.Show("Backup differs for " + string.Join(", ", freshReject),
                    "Another machine has different work under this name. Open Backup to restore it as a separate branch for comparison, or keep this machine's version.",
                    Notifications.Action("overview", ("checkout", _current?.Name ?? "")),
                    new Notifications.ToastButton("Open backup", Notifications.Action("backup", ("checkout", _current?.Name ?? ""))));
            else if (quiet && freshBehind.Count > 0)
                Notifications.Show("A newer backup for " + string.Join(", ", freshBehind),
                    "The backup holds newer work than this machine has for it, sent from another machine. Pull puts it on top of what is here.",
                    Notifications.Action("overview", ("checkout", _current?.Name ?? "")),
                    PullButtons(freshBehind).Append(new Notifications.ToastButton("Open backup", Notifications.Action("backup", ("checkout", _current?.Name ?? "")))).ToArray());
            await RefreshAsync();
            return res;
        }
        finally
        {
            _backingUp = false;
            Session.BackingUp = false;
            Overview.RepaintWorktrees();
        }
    }

    /// <summary>A "Pull <name>" button per name, two at most: a toast has room for a few buttons and no more.</summary>
    IEnumerable<Notifications.ToastButton> PullButtons(IEnumerable<string> names) =>
        names.Take(2).Select(n => new Notifications.ToastButton("Pull " + n, Notifications.Action("pull", ("checkout", _current?.Name ?? ""), ("name", n))));

    /// <summary>The pull a toast button asked for, on the overview, with the result where the card is.</summary>
    internal async Task PullFromToastAsync(string name)
    {
        var root = Session.Root;
        if (root == null) return;
        var r = await Runner.Run(Pane, "pull " + name, () => Backup.Pull(root, name));
        if (r != null)
        {
            Pane.Append(TaskResults.Describe(r).Detail);
            if (r.Waiting) Host.Go(() => new ConflictPage(r.Path) { Checkout = r.Checkout, Branch = r.Branch }, "resolve:" + r.Path);
        }
        await RefreshAsync();
    }

    void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked) ShowSettings();
        else if (ReferenceEquals(args.InvokedItemContainer, UpdateItem)) _ = UpdateAsync();
        else if (ReferenceEquals(args.InvokedItemContainer, MonitorItem)) ShowMonitor(null);
        // Pressing the checkout that is already lit. SelectionChanged does not fire for it, and the pane
        // lights the checkout of whatever page is open, so from a commit or a push window the one obvious
        // way back to the card did nothing at all.
        else if (args.InvokedItemContainer?.Tag is CheckoutRow invoked) { _current = invoked; ShowOverview(invoked); }
    }

    /// <summary>The settings page. Leaving it re-arms the server check, whose interval it may have changed.</summary>
    public void ShowSettings() => Host.Go(() =>
    {
        var p = new SettingsPage();
        p.Left += () => { ArmMonitor(); ArmUpdates(); };
        return p;
    }, "settings");

    /// <summary>Follows the Settings switch: the pane entry shows or goes, and a monitor page still open gives way to the overview.</summary>
    public void ApplyProjectMonitor()
    {
        MonitorItem.Visibility = MonitorService.Enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!MonitorService.Enabled && Host.Current is MonitorPage) ShowOverview((CheckoutRow?)null);
        UpdateMonitorBadge();
    }

    /// <summary>The project monitor, opened from the pane, the tray, or a toast that names a repository.</summary>
    public void ShowMonitor(string? selectId)
    {
        if (!MonitorService.Enabled) return;
        if (Host.Current is MonitorPage open && Host.CurrentKey == "monitor")
        {
            if (selectId != null) open.SelectById(selectId);
            return;
        }
        Host.Go(() => new MonitorPage(selectId), "monitor");
    }

    async Task UpdateAsync()
    {
        var check = _update;
        if (check == null || _updating) return;
        if (Session.Tasks.Snapshot().Any(t => t.Active))
        {
            await Dialogs.Info(this, "Tasks are running", "Finish or cancel active tasks in the task pane before restarting.");
            return;
        }
        _updating = true;
        UpdateItem.IsEnabled = false;
        if (await UpdateDialog.Run(this, check) is { } fetched)
        {
            try
            {
                Updates.StartInstaller(fetched);
                ExitForUpdate();
                return;
            }
            catch (Exception ex) when (ex is SgException or System.ComponentModel.Win32Exception)
            {
                Updater.Discard(fetched.Folder);
                await Dialogs.Info(this, "Update", ex.Message);
            }
        }
        _updating = false;
        UpdateItem.IsEnabled = true;
    }

    /// <summary>
    /// The installer is waiting for this process, and it will not install while the app is alive.
    /// App.ExitApp takes the tray icon down first, so the overview really closes instead of hiding.
    /// Application.Exit can leave the process up when another window holds it, so make sure.
    /// </summary>
    static void ExitForUpdate()
    {
        App.ExitApp();
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            Environment.Exit(0);
        });
    }

    /// <summary>The chip while the pane shows words, the platform badge while it is a rail of icons: one of them, never both.</summary>
    void UpdateMonitorBadge()
    {
        var unread = MonitorService.TotalUnread;
        MonitorChip.Count = unread;
        MonitorChip.Visibility = unread > 0 && Nav.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        MonitorBadge.Value = unread;
        MonitorBadge.Visibility = unread > 0 && !Nav.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- the server check ----

    /// <summary>The periodic server check. Runs while the overview is open.</summary>
    void ArmMonitor()
    {
        var minutes = Session.Settings.RemoteCheckMinutes;
        _monitor.Stop();
        if (minutes <= 0) return;
        _monitor.Interval = TimeSpan.FromMinutes(minutes);
        _monitor.IsRepeating = true;
        _monitor.Start();
    }

    async Task MonitorTickAsync()
    {
        ArmMonitor();
        if (Session.Root == null || _checking) return;
        var before = Remote.ToDictionary(kv => kv.Key, kv => kv.Value.Commits, StringComparer.OrdinalIgnoreCase);
        await CheckRemotesAsync(Session.Root, _generation, ask: true);
        foreach (var (name, result) in Remote)
            if (result.Behind && before.GetValueOrDefault(name) != result.Commits)
            {
                Pane.Append($"{DateTime.Now:HH:mm}  server: {result.Commits} new commit(s) for {name}. Sync when ready.");
                var git = Session.Root?.Config.Checkouts.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { IsGit: true } gc ? gc : null;
                // A git checkout's entries are the clone and each submodule on a branch of its own.
                var parts = git != null
                    ? string.Join(", ", result.Entries.Where(x => x.Behind).Select(x => $"{(x.Rel.Length == 0 ? ServerWords.Target(git) : x.Rel)} moved on"))
                    : string.Join(", ", result.Entries.Where(x => x.Behind).Select(x => $"{(x.Rel.Length == 0 ? "root" : x.Rel)} r{x.Snapshot}→r{x.Server}"));
                Notifications.Show($"{result.Commits} new {(git != null ? "git" : "SVN")} commit(s) for {name}", parts + ".",
                    Notifications.Action("overview", ("checkout", name)),
                    new Notifications.ToastButton("Sync", Notifications.Action("sync", ("checkout", name))));
            }
        // The root can be closed while the server answered; then there is nothing to read again.
        if (Session.Root is not { } root) return;
        var status = await Runner.Quiet(Pane, () => Ops.Status(root, checkSvn: false));
        if (status != null && _current != null && status.Worktrees.Any(w => w.Base == _current.Name))
        {
            _status = status;
            if (Overview.IsLoaded) Overview.Show(_current, _status);
        }
    }

    /// <summary>When each answer in Remote was asked for, and against which snapshot of the checkout.</summary>
    readonly Dictionary<string, (DateTime At, string? Snapshot)> _remoteAsked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long a refresh takes the server's last answer as it is. Every operation and every page left
    /// refreshes, and each asked the server about every checkout again - most of half a second on the
    /// network each - while the monitor tick is the one that watches the server.
    /// </summary>
    static readonly TimeSpan RemoteKept = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Asks the server about every checkout at once and paints each badge as its answer arrives.
    /// The svn calls wait on the network and on the checkout's own database, so running them one
    /// after another only added the waits up: three checkouts took three times as long to settle.
    /// An answer under a minute old, taken against the snapshot the checkout still has, is painted
    /// again rather than asked for; ask says to ask anyway, and sync and Refresh forget answers.
    /// </summary>
    async Task CheckRemotesAsync(SgRoot root, int generation, bool ask = false)
    {
        if (_checking) { _recheckWanted = true; return; }
        _checking = true;
        // Enough to overlap the waits, few enough that the server is not hammered. Not disposed:
        // a generation change leaves this method before the jobs it started have released it.
        var gate = new SemaphoreSlim(4);
        try
        {
            var snapshots = (_status?.Checkouts ?? []).ToDictionary(c => c.Name, c => (string?)c.Snapshot, StringComparer.OrdinalIgnoreCase);
            var jobs = root.Config.Checkouts.ToList().Select(co =>
            {
                var snapshot = snapshots.GetValueOrDefault(co.Name);
                var kept = !ask && Remote.TryGetValue(co.Name, out var known) && !RemoteErrors.ContainsKey(co.Name)
                           && _remoteAsked.TryGetValue(co.Name, out var asked) && DateTime.UtcNow - asked.At < RemoteKept
                           && snapshot != null && asked.Snapshot == snapshot
                    ? known : null;
                return (
                    Name: co.Name,
                    Snapshot: snapshot,
                    Kept: kept != null,
                    Remote: kept != null
                        ? Task.FromResult((Result: (RemoteCheckResult?)kept, Error: (string?)null))
                        : Gated(gate, () =>
                        {
                            try { return (Result: (RemoteCheckResult?)Ops.RemoteCheck(root, co), Error: (string?)null); }
                            catch (SgException ex) { return (null, ex.Message); }
                        }),
                    Edits: Gated(gate, () =>
                    {
                        try { return (int?)_editCounts.Count(co.Path, () => Ops.LocalEditCount(root, co)); }
                        catch (SgException) { return null; }
                    }));
            }).ToList();

            foreach (var job in jobs)
            {
                var (result, error) = await job.Remote;
                if (generation != _generation) return;
                if (result != null)
                {
                    Remote[job.Name] = result;
                    RemoteErrors.Remove(job.Name);
                    if (!job.Kept) _remoteAsked[job.Name] = (DateTime.UtcNow, job.Snapshot);
                }
                else if (error != null) RemoteErrors[job.Name] = error;
                var row = Nav.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag as CheckoutRow).FirstOrDefault(r => r?.Name == job.Name);
                if (row != null) ApplyRemoteBadge(row, result);
                if (_current?.Name == job.Name) Overview.ShowRemote(result, error);

                var edits = await job.Edits;
                if (generation != _generation) return;
                if (edits.HasValue) LocalEdits[job.Name] = edits.Value;
                if (row != null) ApplyLocalBadge(row, edits);
                if (_current?.Name == job.Name) Overview.ShowLocalEdits(edits);
            }
        }
        finally
        {
            _checking = false;
            // Against the root that is open now, and the generation that is current now: the one this call
            // captured may belong to a root the user has since closed.
            if (_recheckWanted)
            {
                _recheckWanted = false;
                if (Session.Root is { } current) _ = CheckRemotesAsync(current, _generation);
            }
        }
    }

    /// <summary>Runs the work on a pool thread, with no more than the gate allows running at once.</summary>
    static Task<T> Gated<T>(SemaphoreSlim gate, Func<T> work) => Task.Run(async () =>
    {
        await gate.WaitAsync();
        try { return work(); }
        finally { gate.Release(); }
    });

    static void ApplyLocalBadge(CheckoutRow row, int? edits)
    {
        if (row.LocalBadge == null) return;
        row.LocalBadge.Count = edits ?? 0;
        row.LocalBadge.Visibility = edits > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static void ApplyRemoteBadge(CheckoutRow row, RemoteCheckResult? result)
    {
        if (row.RemoteBadge == null) return;
        var behind = result is { Behind: true };
        row.RemoteBadge.Count = behind ? result!.Commits : 0;
        row.RemoteBadge.Visibility = behind ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- reading the root ----

    /// <summary>Refresh all in the pane's menu. The menu closes on the click, so the bar over the page shows the read, as it does for F5.</summary>
    void RefreshAll_Click(object sender, RoutedEventArgs e) => _ = RefreshAllAsync();

    /// <summary>F5 and Refresh all: forget what the server said and read everything again.</summary>
    internal Task RefreshAllAsync()
    {
        Remote.Clear();
        RemoteErrors.Clear();
        _editCounts.Forget();
        return RefreshAsync();
    }

    /// <summary>The git a closed bar was about. Closing it is for this run of the app; another git asks again.</summary>
    string? _gitNoticeClosed;

    /// <summary>
    /// A git older than sg needs fails the push preview, discarding a commit and shelving one with nothing
    /// but git's own usage line. The bar says so before any of them is tried. The version is read once per git.
    /// </summary>
    async Task CheckGitAsync(string exe)
    {
        var tooOld = await Task.Run(() => GitExecutable.TooOld(exe));
        if (tooOld == null || _gitNoticeClosed == exe)
        {
            GitNotice.IsOpen = false;
            return;
        }
        GitNotice.Message = tooOld;
        GitNotice.Tag = exe;
        GitNotice.IsOpen = true;
    }

    void GitNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (args.Reason == InfoBarCloseReason.CloseButton) _gitNoticeClosed = sender.Tag as string;
    }

    /// <summary>The bar along the top runs while the state is read; the first read of a root shows bars where the cards will be.</summary>
    internal async Task RefreshAsync(bool runStartAction = false)
    {
        var first = _status == null && Session.Root != null;
        if (first) Overview.ShowSkeleton(true);
        Overview.SetBusy(true);
        try { await RefreshCoreAsync(runStartAction); }
        finally
        {
            Overview.SetBusy(false);
            if (first) Overview.ShowSkeleton(false);
        }
    }

    async Task RefreshCoreAsync(bool runStartAction)
    {
        var generation = ++_generation;
        RecoveryNotice.IsOpen = false;
        _ = CheckGitAsync(Session.Root?.Config.GitExe ?? "git");
        AppTitleBar.Subtitle = Session.Root?.RootPath ?? "no root open";
        var checkouts = Session.Root?.Config.Checkouts.Count ?? 0;
        // No root: the pane says so with the roots opened before, and the page offers the two ways in; the
        // dots would only repeat them.
        PaneEmpty.Visibility = Session.Root == null ? Visibility.Visible : Visibility.Collapsed;
        if (Session.Root == null) FillRecentRoots();
        RootMenu.Visibility = Session.Root == null ? Visibility.Collapsed : Visibility.Visible;
        // A disabled menu item shows no tooltip, so what it waits for is part of its text.
        AddCheckoutButton.IsEnabled = Session.Root != null;
        AddCheckoutButton.Text = Session.Root != null ? "Add checkout…" : "Add checkout… (needs a root)";
        ToolTipService.SetToolTip(AddCheckoutButton, Session.Root != null
            ? "A working copy already on disk, or one checked out from a URL first, joins this root and the list here."
            : null);
        ServerCheckoutButton.IsEnabled = checkouts > 0;
        ServerCheckoutButton.Text = checkouts > 0 ? "New server checkout…" : "New server checkout… (needs one checkout)";
        ToolTipService.SetToolTip(ServerCheckoutButton, checkouts > 0
            ? "Copies the nearest checkout on disk and runs svn switch, so only differences download."
            : null);
        if (Session.Root == null)
        {
            Nav.MenuItems.Clear();
            _navigationRoot = null;
            _current = null;
            _status = null;
            _editCounts.Keep([]);
            ShowOverview((CheckoutRow?)null);
            return;
        }
        var root = Session.Root;
        _editCounts.Keep(root.Config.Checkouts.Select(c => c.Path));
        var snapshot = await Runner.Quiet(Pane, () =>
        {
            var status = Ops.Status(root, checkSvn: false);
            return new { Status = status, Recovery = Recovery.Find(Operations.List(root), status.Worktrees, path => Operations.WorktreeGone(root, path)) };
        });
        if (snapshot == null || generation != _generation || Session.Root != root) return;
        _status = snapshot.Status;
        _recovery = snapshot.Recovery;
        _recoveryRoot = root.RootPath;
        ShowRecovery();
        ActivityItem.Content = _recovery.Count > 0 ? $"Activity ({_recovery.Count})" : "Activity";

        var wanted = _current?.Name
                     ?? (_startPath != null ? root.CheckoutContaining(_startPath)?.Name : null)
                     ?? (_startPath != null ? BaseOfWorktree(_status, _startPath) : null);
        // The pane is rebuilt only when the checkouts themselves changed. A plain refresh finds the same
        // ones, and clearing the pane there would build every row again, replay its animation and drop the
        // selection on the way.
        var shownRows = Nav.MenuItems.OfType<NavigationViewItem>()
            .Select(i => (Item: i, Row: i.Tag as CheckoutRow)).Where(p => p.Row != null).ToList();
        if (shownRows.Count > 0 && shownRows.Count == _status.Checkouts.Count
            && shownRows.Zip(_status.Checkouts).All(p => p.First.Row!.Name == p.Second.Name && p.First.Row.Path == p.Second.Path))
        {
            foreach (var (_, row) in shownRows)
            {
                var c = _status.Checkouts.First(x => x.Name == row!.Name);
                row!.Config = root.Checkout(c.Name);
                row.Detail = $"{c.Url}\n{c.Path}";
            }
            RefreshCheckoutIcons(onlyChanged: true);
            var keep = shownRows.FirstOrDefault(p => p.Row!.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)).Item
                       ?? shownRows[0].Item;
            _current = keep.Tag as CheckoutRow;
            // The page on screen may be a commit or a push; the overview behind it takes the new state quietly.
            if (!OpenRegisteredCheckout() && Host.Current is CheckoutPage) ShowOverview(_current);
            _ = CheckRemotesAsync(root, generation);
            if (runStartAction && _startAction != null) await RunStartAction();
            return;
        }
        var rootChanged = _navigationRoot != root.RootPath;
        _navigationRoot = root.RootPath;
        _restoringSelection = true;
        Nav.MenuItems.Clear();
        CheckoutRow? select = null;
        foreach (var c in _status.Checkouts)
        {
            var row = new CheckoutRow
            {
                Name = c.Name,
                Path = c.Path,
                Config = root.Checkout(c.Name),
                Detail = $"{c.Url}\n{c.Path}",
            };
            // The pane has no room for words, so the chips here are glyph and count only.
            row.RemoteBadge = new StatusChip { Severity = ChipSeverity.Caution, Glyph = "", Visibility = Visibility.Collapsed };
            row.LocalBadge = new StatusChip { Severity = ChipSeverity.Attention, Glyph = "", Visibility = Visibility.Collapsed };
            ToolTipService.SetToolTip(row.RemoteBadge, row.Config.IsGit
                ? $"Commits on {ServerWords.Target(row.Config)} that the snapshot does not have yet. Sync brings them in."
                : "Commits on the SVN server that the snapshot does not have yet. Sync brings them in.");
            ToolTipService.SetToolTip(row.LocalBadge, row.Config.IsGit
                ? "Files edited directly in the git clone, not committed yet. 'Changes in the checkout' shows them."
                : "Files edited directly in the SVN checkout, not committed yet. 'Changes in the checkout' shows them.");
            // A long checkout name gives way to the chips, never the other way round.
            var content = new Grid { ColumnSpacing = 8 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = c.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(row.RemoteBadge, 1);
            Grid.SetColumn(row.LocalBadge, 2);
            content.Children.Add(name);
            content.Children.Add(row.RemoteBadge);
            content.Children.Add(row.LocalBadge);
            var item = new NavigationViewItem
            {
                Content = content,
                Tag = row,
                Icon = CheckoutIcons.Create(row.Config),
                ContextFlyout = CheckoutMenu(row),
            };
            // Keep the compact identity's full size in both navigation modes.
            item.Resources["NavigationViewItemOnLeftIconBoxHeight"] = CheckoutIcons.Size;
            AutomationProperties.SetName(item, c.Name);
            AutomationProperties.SetAutomationId(item, "CheckoutNav_" + c.Name);
            ToolTipService.SetToolTip(item, c.Name + "\n" + CheckoutIcons.KindText(row.Config) + "\n" + c.Path);
            ApplyRemoteBadge(row, Remote.GetValueOrDefault(c.Name));
            ApplyLocalBadge(row, LocalEdits.TryGetValue(c.Name, out var known) ? known : null);
            Nav.MenuItems.Add(item);
            if (select == null || c.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) select = row;
        }
        _restoringSelection = false;
        _current = select;
        // Rebuilding the sidebar within the same root must not replace an action page, including
        // when its own task completion triggered this refresh. Changing roots does invalidate pages
        // about the old root; monitor/settings are independent, and New root owns the root it just made.
        var creatingRoot = Host.Current is NewRootPage setup && setup.CreatedRootPath == root.RootPath;
        if (!OpenRegisteredCheckout() && (Host.Current is CheckoutPage || rootChanged && !creatingRoot && Host.Current is not MonitorPage and not SettingsPage)) ShowOverview(select);

        _ = CheckRemotesAsync(root, generation);
        if (runStartAction && _startAction != null) await RunStartAction();
    }

    internal void RefreshCheckoutIcons(bool onlyChanged = false)
    {
        foreach (var item in Nav.MenuItems.OfType<NavigationViewItem>())
            if (item.Tag is CheckoutRow row && (!onlyChanged || !CheckoutIcons.Matches(item.Icon, row.Config)))
                item.Icon = CheckoutIcons.Create(row.Config);
    }

    /// <summary>
    /// The right click menu on a checkout in the pane. Everything here already had a row on the
    /// card; the menu is for reaching one without selecting the checkout first.
    /// </summary>
    MenuFlyout CheckoutMenu(CheckoutRow row)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Edit checkout", "", () => EditCheckout(row),
            $"Its name, the folders sg leaves alone, and where each {(row.Config.IsGit ? "submodule" : "external")} points."));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Sync", "", () => SyncOrPreview(row.Config),
            row.Config.IsGit ? "Fetch the server branch and fast-forward the clone, then take a new snapshot." : "svn update the checkout, then take a new snapshot."));
        menu.Items.Add(Item("Changes in the checkout", "", () => ShowSvnChanges(row),
            $"Edits made directly in the checkout: diffs, discard, or commit them straight to {ServerWords.Target(row.Config)}."));
        menu.Items.Add(Item(ServerWords.LogTitle(row.Config), "", () => ShowSvnLog(row),
            row.Config.IsGit ? $"The history of {ServerWords.Target(row.Config)} and its submodules on the server." : "The SVN history of the checkout root or any external."));
        menu.Items.Add(Item("Merge from another branch", "", () => ShowMerge(row),
            "Take changes from another branch of the same repository, all of them or a few revisions."));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Open folder", "", () => Session.OpenInExplorer(row.Path),
            "Open the checkout folder in your file manager."));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Remove checkout…", "", () => _ = RemoveCheckoutAsync(row),
            "sg forgets this checkout, with every worktree and branch born from it. The folder stays on disk. Asks first."));
        return menu;
    }

    static MenuFlyoutItem Item(string text, string glyph, Action run, string tip)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        ToolTipService.SetToolTip(item, tip);
        item.Click += (_, _) => run();
        return item;
    }

    /// <summary>
    /// Which checkout the folder an Explorer launch named belongs to. Read out of the status that was just
    /// fetched off the UI thread, not asked of git again: this runs on the way back from that read, on the
    /// launch path, and it used to start "git worktree list" and "git config --get" with the window frozen
    /// behind them. WorktreeStatus.Base is that same branch.&lt;name&gt;.sgBase.
    /// </summary>
    static string? BaseOfWorktree(StatusResult? status, string path)
    {
        if (status == null) return null;
        var p = System.IO.Path.GetFullPath(path).TrimEnd('\\', '/');
        var wt = status.Worktrees
            .Where(w => w.Path.Length > 0)
            .Select(w => (Wt: w, Root: System.IO.Path.GetFullPath(w.Path).TrimEnd('\\', '/')))
            .Where(x => p.Equals(x.Root, StringComparison.OrdinalIgnoreCase)
                        || p.StartsWith(x.Root + "\\", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Root.Length)
            .Select(x => x.Wt)
            .FirstOrDefault();
        return string.IsNullOrEmpty(wt?.Base) ? null : wt.Base;
    }

    void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_restoringSelection || _syncingPane) return;
        if (args.IsSettingsSelected) { ShowSettings(); return; }
        if (Session.Root != null && ReferenceEquals(args.SelectedItem, ReviewInboxItem)) { Host.Go(() => new ReviewInboxPage(), "review-inbox"); return; }
        if (Session.Root != null && ReferenceEquals(args.SelectedItem, ActivityItem)) { Host.Go(() => new ActivityPage(), "activity"); return; }
        if (ReferenceEquals(args.SelectedItem, MonitorItem)) { ShowMonitor(null); return; }
        if ((args.SelectedItem as NavigationViewItem)?.Tag is not CheckoutRow row) return;
        _current = row;
        ShowOverview(row);
    }

    async Task RunStartAction()
    {
        var root = Session.Require();
        var path = _startPath ?? Environment.CurrentDirectory;
        switch (_startAction)
        {
            case "sync":
                if (_current != null) SyncOrPreview(_current.Config);
                break;
            case "branch":
                await NewBranchAsync(_current?.Config);
                break;
            case "rebase":
            {
                var wt = Session.WorktreeAt(path);
                if (wt != null)
                {
                    if (!Conflicts.HasPending(root.Git, wt.Path)) Host.Go(() => new UpdateBranchPage(wt.Path), "update-branch:" + wt.Path);
                    if (Conflicts.HasPending(root.Git, wt.Path)) Host.Go(() => new ConflictPage(wt.Path), "resolve:" + wt.Path);
                }
                else Pane.Append(path + " is not inside a worktree");
                await RefreshAsync();
                break;
            }
            case "server-checkout":
                await ServerCheckoutAsync(_current?.Config);
                break;
            // The two a toast's button can start when sg is not running. Sync above is the third.
            case "backup":
                Host.Go(() => new BackupPage { Checkout = _current?.Name }, "backup");
                break;
            case "update":
                await UpdateAsync();
                break;
            case "push" or "commit" or "log":
                Pane.Append(path + " is not inside a worktree, so there is nothing to " + _startAction);
                break;
        }
    }

    /// <summary>
    /// What a toast's button asks for, with the window already up. The checkout is named rather than
    /// held: the toast may be pressed long after the pane was rebuilt under it.
    /// </summary>
    internal void FromToast(string action, string? checkout, string? name = null)
    {
        var row = checkout == null ? null
            : Nav.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag as CheckoutRow)
                .FirstOrDefault(r => r != null && r.Name.Equals(checkout, StringComparison.OrdinalIgnoreCase));
        if (row != null) { _current = row; ShowOverview(row); }
        switch (action)
        {
            case "sync" when row != null: SyncOrPreview(row.Config); break;
            case "backup": Host.Go(() => new BackupPage { Checkout = row?.Name }, "backup"); break;
            case "update": _ = UpdateAsync(); break;
            case "pull" when name != null: _ = PullFromToastAsync(name); break;
        }
    }

    // ---- pages a checkout leads to ----

    /// <summary>Opens a page under the current checkout. The overview reads the root again when the page is left.</summary>
    void GoUnder(CheckoutRow? row, Func<SgPage> make, string key, Action? left = null) => Host.Go(() =>
    {
        var p = make();
        p.Checkout ??= row?.Name;
        if (left != null) p.Left += left;
        return p;
    }, key);

    internal void ShowSvnChanges(CheckoutRow row) =>
        GoUnder(row, () => new SvnCommitPage(row.Config), "changes:" + row.Name, () => LocalEdits.Remove(row.Name));

    internal void ShowSvnLog(CheckoutRow row) =>
        GoUnder(row, () => new SvnLogPage(row.Config), "svnlog:" + row.Name);

    internal void ShowMerge(CheckoutRow row) =>
        GoUnder(row, () => new MergePage(row.Config), "merge:" + row.Name);

    /// <summary>What a sync would bring in. The page hands the sync back here when the user says go.</summary>
    internal void ShowIncoming(CheckoutConfig co)
    {
        SvnLogPage? page = null;
        GoUnder(RowOf(co), () => page = new SvnLogPage(co, incoming: true), "incoming:" + co.Name,
            () => { if (page is { SyncRequested: true }) _ = SyncAsync(co); });
    }

    internal void ShowServerBranch(CheckoutConfig? co)
    {
        if (Session.Root == null) return;
        GoUnder(co == null ? null : RowOf(co), () => new ServerBranchPage(co), "server-branch");
    }

    internal void EditCheckout(CheckoutRow row)
    {
        EditCheckoutPage? page = null;
        GoUnder(row, () => page = new EditCheckoutPage(row.Config), "edit:" + row.Name,
            () => { if (page is { Changed: true }) { Remote.Clear(); RemoteErrors.Clear(); } });
    }

    bool _removingCheckout;

    /// <summary>
    /// Forgets a checkout, with every worktree and branch born from it, after one question that names what
    /// goes. The folder stays on disk. The checkout's More menu and its row in the pane both come here.
    /// </summary>
    internal async Task RemoveCheckoutAsync(CheckoutRow row, object? busySender = null)
    {
        // The preview is read before the question: a second press in that gap opened a second
        // ContentDialog, which WinUI refuses with an exception out of an async void handler.
        if (_removingCheckout || Session.Root is not { } root) return;
        _removingCheckout = true;
        try
        {
            var name = row.Name;
            var plan = await Runner.Quiet(Pane, () => CheckoutRemoval.Preview(root, name));
            if (plan == null || Session.Root != root) return;
            if (!plan.Ready)
            {
                await Dialogs.Info(this, "Remove " + name, string.Join("\n", plan.Blockers));
                return;
            }
            var server = ServerWords.Target(row.Config);
            static string Names(IEnumerable<CheckoutRemovalBranch> bs)
            {
                var names = bs.Select(b => b.Branch).ToList();
                return string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");
            }
            var losses = new List<Dialogs.Loss>();
            if (plan.Branches.Where(b => b.Ahead > 0).ToList() is { Count: > 0 } ahead)
            {
                var n = ahead.Sum(b => b.Ahead);
                losses.Add(new(ChipSeverity.Critical, "", $"{(n == 1 ? "1 commit" : $"{n} commits")} not in {server}, on {Names(ahead)}"));
            }
            if (plan.Branches.Where(b => b.HalfPushed).ToList() is { Count: > 0 } half)
                losses.Add(new(ChipSeverity.Critical, "", $"a push that stopped half way, on {Names(half)}"));
            if (plan.Branches.Where(b => b.DirtyFiles > 0).ToList() is { Count: > 0 } dirty)
            {
                var n = dirty.Sum(b => b.DirtyFiles);
                losses.Add(new(ChipSeverity.Attention, "", $"{(n == 1 ? "1 uncommitted change" : $"{n} uncommitted changes")}, in {Names(dirty)}"));
            }
            var what = $"sg forgets this checkout. The folder stays on disk with its files; only sg's "
                       + (plan.Kind == CheckoutKind.Git ? "marker in its .git folder" : ".git pointer") + $" leaves it.\n{plan.Path}";
            if (plan.Branches.Count > 0)
                what += "\n\n" + (plan.Branches.Count == 1 ? "This worktree and branch go with it:" : $"These {plan.Branches.Count} worktrees and branches go with it:")
                        + "\n" + string.Join("\n", plan.Branches.Select(b => "• " + b.Branch));
            var kept = $"Anything already committed stays in {server}."
                       + (plan.Shelves == 0 ? "" : $" Its {(plan.Shelves == 1 ? "shelf stays" : $"{plan.Shelves} shelves stay")} in the store, and adding the folder again under this name brings {(plan.Shelves == 1 ? "it" : "them")} back.");
            if (!await Dialogs.ConfirmLoss(this, "Remove " + name, what, losses, kept, "Remove") || Session.Root != root) return;

            // A page about the checkout, or about one of its worktrees, has nothing to show once it is gone.
            // The overview takes its place and reports there; enqueued, the way a sync does it.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (Host.Current is not CheckoutPage && string.Equals(Host.Current?.Checkout, name, StringComparison.OrdinalIgnoreCase)) ShowOverview(row);
            });
            var r = await Busy.During(busySender, () => Reports.Run(Overview.Report, Pane, "remove checkout " + name,
                () => CheckoutRemoval.Apply(root, plan),
                (card, x) => card.Show(ChipSeverity.Success, "", $"{name} is removed", TaskResults.Describe(x).Detail)));
            if (r == null) { await RefreshAsync(); return; }
            Remote.Remove(name);
            RemoteErrors.Remove(name);
            LocalEdits.Remove(name);
            var gone = plan.Branches.Where(b => b.Path != null).Select(b => ":" + b.Path).Append(":" + name).ToList();
            await RefreshAsync();
            Host.Forget(key => gone.Any(g => key.EndsWith(g, StringComparison.OrdinalIgnoreCase)));
        }
        finally { _removingCheckout = false; }
    }

    CheckoutRow? RowOf(CheckoutConfig co) =>
        Nav.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag as CheckoutRow).FirstOrDefault(r => r?.Name == co.Name);

    // ---- Ctrl+K: everywhere the window can go, as a list ----

    async void GoTo_Click(object sender, RoutedEventArgs e) => await QuickJump.ShowAsync(this, JumpEntries());

    /// <summary>
    /// Every place Ctrl+K can reach, from what the window holds right now: each checkout and the pages
    /// under it, each worktree and its pages, the app's own pages, and the roots opened before.
    /// </summary>
    List<QuickJump.Entry> JumpEntries()
    {
        var list = new List<QuickJump.Entry>();
        var rows = Nav.MenuItems.OfType<NavigationViewItem>().Select(i => i.Tag as CheckoutRow).Where(r => r != null).Select(r => r!).ToList();
        foreach (var row in rows)
        {
            var co = row;
            list.Add(new QuickJump.Entry(co.Name, "checkout", "", () => ShowOverview(co), co.Path));
            list.Add(new QuickJump.Entry(co.Name + ": Sync", co.Config.IsGit ? "git fetch, fast-forward and a new snapshot" : "svn update and a new snapshot", "", () => { ShowOverview(co); SyncOrPreview(co.Config); }));
            list.Add(new QuickJump.Entry(co.Name + ": Changes in the checkout", "edits made directly in the checkout", "", () => ShowSvnChanges(co)));
            list.Add(new QuickJump.Entry(co.Name + ": " + ServerWords.LogTitle(co.Config), co.Config.IsGit ? "the history of the server branch" : "the history of the checkout and its externals", "", () => ShowSvnLog(co)));
            list.Add(new QuickJump.Entry(co.Name + ": Merge", "changes from another branch of the repository", "", () => ShowMerge(co)));
            list.Add(new QuickJump.Entry(co.Name + ": Shelved changes", "what was put aside from the checkout", "",
                () => GoUnder(co, () => new ShelfPage(co.Config), "shelf:" + co.Name)));
            list.Add(new QuickJump.Entry(co.Name + ": Backup", "what the backup holds, and a branch back from it", "",
                () => GoUnder(co, () => new BackupPage(), "backup", () => _ = RefreshAsync())));
        }
        foreach (var w in _status?.Worktrees ?? new List<WorktreeStatus>())
        {
            var wt = w;
            var row = rows.FirstOrDefault(r => r.Name.Equals(wt.Base, StringComparison.OrdinalIgnoreCase));
            var where = $"worktree of {wt.Base}";
            list.Add(new QuickJump.Entry(wt.Branch, where, "", () => { ShowOverview(row); Overview.Expand(wt.Branch); }, wt.Path));
            list.Add(new QuickJump.Entry(wt.Branch + ": Commit", where, "",
                () => GoUnder(row, () => new CommitPage(wt.Path) { Branch = wt.Branch }, "commit:" + wt.Path)));
            list.Add(new QuickJump.Entry(wt.Branch + ": Log", where, "",
                () => GoUnder(row, () => new LogPage(wt.Path) { Branch = wt.Branch }, "log:" + wt.Path)));
            list.Add(new QuickJump.Entry(wt.Branch + ": " + ServerWords.PushTitle(row?.Config), where, "",
                () => GoUnder(row, () => new PushPage(wt.Path) { Branch = wt.Branch }, "push:" + wt.Path)));
            list.Add(new QuickJump.Entry(wt.Branch + ": Shelved changes", where, "",
                () => GoUnder(row, () => new ShelfPage(null, wt.Path, wt.Branch) { Branch = wt.Branch }, "shelf:" + wt.Path)));
            list.Add(new QuickJump.Entry(wt.Branch + ": Open folder", wt.Path, "", () => Session.OpenInExplorer(wt.Path)));
        }
        if (MonitorService.Enabled) list.Add(new QuickJump.Entry("Project monitor", "SVN URLs watched for new commits", "", () => ShowMonitor(null)));
        if (Session.Root != null) list.Add(new QuickJump.Entry("Review inbox", "Open feedback across local worktrees", "\uE90A", () => Host.Go(() => new ReviewInboxPage(), "review-inbox")));
        list.Add(new QuickJump.Entry("Settings", "the app, the bridge, the backup", "", ShowSettings));
        list.Add(new QuickJump.Entry("Log window", "every git and svn command the app ran", "", () => OutputWindow.Show()));
        list.Add(new QuickJump.Entry("New worktree", "a branch from the latest snapshot", "", () => _ = NewBranchAsync(_current?.Config)));
        foreach (var path in RecentRootsToOffer())
        {
            var root = path;
            list.Add(new QuickJump.Entry("Open root " + RootName(root), root, "", () => _ = OpenRootAtAsync(root)));
        }
        return list;
    }

    // ---- drops from Explorer ----

    /// <summary>
    /// What a drop would do, said under the pointer before it happens. Only the shape of the item is
    /// known here: whether it is a folder, and whether a file ends in the export extension. Whether the
    /// folder is a working copy is the Add checkout page's question, asked once it is dropped.
    /// </summary>
    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
        if (Session.Root == null || !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        // The items themselves are an async read, which DragOver cannot wait for; the caption comes
        // from the one thing the view says synchronously, and the drop reads the rest.
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Link;
        e.DragUIOverride.Caption = "Add as a checkout, or import a branch";
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = false;
    }

    async void Window_Drop(object sender, DragEventArgs e)
    {
        if (Session.Root == null || !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var item = items.FirstOrDefault();
            if (item == null) return;
            var path = item.Path;
            if (Directory.Exists(path))
            {
                Host.Go(() => new AddCheckoutPage(path), "add-checkout");
                return;
            }
            if (path.EndsWith(Export.Extension, StringComparison.OrdinalIgnoreCase))
            {
                var co = _current;
                Host.Go(() =>
                {
                    var p = new ImportPage(path) { Checkout = co?.Name };
                    p.Left += () => _ = RefreshAsync();
                    return p;
                }, "import:" + path);
                return;
            }
            Pane.Append($"{path} is neither a folder nor a {Export.Extension} file, so there is nothing to do with it here.");
        }
        finally { deferral.Complete(); }
    }

    // ---- pane and checkout actions ----

    async void OpenRoot_Click(object sender, RoutedEventArgs e) => await OpenRootAsync();

    /// <summary>Pick a folder that holds .sg and read it. The pane, the dots and the empty page all lead here.</summary>
    internal async Task OpenRootAsync()
    {
        var path = await WindowHelper.PickFolder(this);
        if (path == null) return;
        await OpenRootAtAsync(path);
    }

    /// <summary>Reads the root at a path, or the one above it. The picker and the list of recent roots both end here.</summary>
    internal async Task OpenRootAtAsync(string path)
    {
        if (!Session.Open(path)) Pane.Append("no sg root found at or above " + path);
        _current = null;
        Remote.Clear();
        await RefreshAsync();
    }

    /// <summary>The storage page, from the pane's menu: it is about the whole root, and it is opened rarely.</summary>
    void Storage_Click(object sender, RoutedEventArgs e)
    {
        if (Session.Root != null) Host.Go(() => new StoragePage(), "storage");
    }

    /// <summary>Marks the menu's items for the roots opened before, which the menu rebuilds every time it opens.</summary>
    const string RecentRootTag = "recent-root";

    /// <summary>
    /// The roots opened before, under Open root and New root in the pane's menu. Filled in as the menu
    /// opens, so a root opened a minute ago is on it. The one open is left off: it is the whole window.
    /// A root whose folder is gone is left off too, but not forgotten; an unplugged drive is back tomorrow.
    /// </summary>
    void RootFlyout_Opening(object sender, object e)
    {
        var flyout = (MenuFlyout)sender;
        for (var i = flyout.Items.Count - 1; i >= 0; i--)
            if (flyout.Items[i].Tag is RecentRootTag) flyout.Items.RemoveAt(i);
        var others = RecentRootsToOffer();
        if (others.Count == 0) return;
        flyout.Items.Add(new MenuFlyoutSeparator { Tag = RecentRootTag });
        foreach (var path in others)
        {
            var item = new MenuFlyoutItem { Text = RootName(path), Icon = new FontIcon { Glyph = "" }, Tag = RecentRootTag };
            ToolTipService.SetToolTip(item, "Open " + path);
            item.Click += async (_, _) => await OpenRootAtAsync(path);
            flyout.Items.Add(item);
        }
    }

    /// <summary>The same list on the empty pane, one button each, where there is no menu yet.</summary>
    void FillRecentRoots()
    {
        RecentRoots.Children.Clear();
        foreach (var path in RecentRootsToOffer())
        {
            var b = new IconButton { Glyph = "", Text = RootName(path), HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(b, "Open " + path);
            b.Click += async (_, _) => await OpenRootAtAsync(path);
            RecentRoots.Children.Add(b);
        }
    }

    static string RootName(string path) => Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path;

    List<string> RecentRootsToOffer() => Session.Settings.RecentRoots
        .Where(r => !string.Equals(r, Session.Root?.RootPath, StringComparison.OrdinalIgnoreCase) && Directory.Exists(r))
        .ToList();

    void AddCheckout_Click(object sender, RoutedEventArgs e)
    {
        if (Session.Root == null) return;
        Host.Go(() => new AddCheckoutPage(), "add-checkout");
    }

    void NewRoot_Click(object sender, RoutedEventArgs e) => NewRoot();

    internal void NewRoot() => Host.Go(() =>
    {
        var p = new NewRootPage();
        p.Left += () => { _current = null; Remote.Clear(); RemoteErrors.Clear(); };
        return p;
    }, "new-root");

    /// <summary>
    /// Sync shows its work first: the incoming page lists what it would bring in and reads the diffs, and
    /// the sync starts when the user says go there. Only a server check that came back saying the checkout
    /// has everything skips the page. Not knowing yet is not the same as nothing waiting, so it looks.
    /// </summary>
    internal void SyncOrPreview(CheckoutConfig co, object? busySender = null)
    {
        if (Remote.GetValueOrDefault(co.Name) is { Behind: false })
        {
            if (busySender != null) _ = Busy.During(busySender, () => SyncAsync(co));
            else _ = SyncAsync(co);
            return;
        }
        ShowIncoming(co);
    }

    async void ServerCheckout_Click(object sender, RoutedEventArgs e) => await Busy.During(sender, () => ServerCheckoutAsync(_current?.Config));

    async Task SyncAsync(CheckoutConfig co)
    {
        var root = Session.Require();
        // Pane is the strip inside the overview, and the pane's own menu can start this from any page:
        // every line of a sync begun from a commit window went to a strip that was not on screen.
        //
        // Enqueued, never called straight. One caller is the Incoming changes page's own Left event, which
        // NavHost raises in the middle of Show, before it has finished swapping the page: navigating from
        // there walked the host's list out from under the navigation that was already running, and the app
        // went with it. By the time this runs that navigation has finished, and Host.Current is the truth.
        DispatcherQueue.TryEnqueue(() => { if (Host.Current is not CheckoutPage) ShowOverview(RowOf(co)); });
        var r = await Reports.Run(Overview.Report, Pane, "sync " + co.Name, () => Ops.Sync(root, co), ShowSync);
        if (r != null)
        {
            var line = $"{r.Checkout}: {r.Label}, {(r.Changed ? "new snapshot" : "no change")}"
                       + (r.Overlaid > 0 ? $", {r.Overlaid} local edit(s) left out" : "")
                       + (r.Conflicts > 0 ? $", {r.Conflicts} conflict(s) in the checkout" : "")
                       + (r.KeptSwitched.Count > 0 ? $", kept {string.Join(", ", r.KeptSwitched)} switched" : "");
            Pane.Append(line);
            if (!WindowHelper.IsForeground(this)) Notifications.Show("Sync done", line, Notifications.Action("overview", ("checkout", co.Name)));
        }
        else if (!WindowHelper.IsForeground(this))
            Notifications.Show("Sync failed", co.Name + ": see the log in sg.", Notifications.Action("overview", ("checkout", co.Name)),
                new Notifications.ToastButton("Show the log", Notifications.Action("applog")));
        Remote.Remove(co.Name);
        RemoteErrors.Remove(co.Name);
        await RefreshAsync();
    }

    readonly OperationForm<NewBranchInput> _branchForm = new();
    SgRoot? _branchRequestRoot;

    internal async Task NewBranchAsync(CheckoutConfig? preselect)
    {
        if (Session.Root == null || _branchForm.Running) return;
        var root = Session.Root;
        var draft = _branchForm.RetryAvailable && ReferenceEquals(root, _branchRequestRoot) ? _branchForm.Submitted : null;
        var input = await Dialogs.NewBranch(this, root, preselect, draft, target => TaskNavigation.Open(root.RootPath, target, Host),
            name => LocalEdits.TryGetValue(name, out var known) ? known : null);
        if (input == null) return;
        _branchRequestRoot = root;
        var made = await _branchForm.Run(input, submitted => Reports.Run(Overview.Report, Pane, "new branch " + submitted.Name,
            () =>
            {
                var made = CheckoutTransfer.NewWorktree(root, submitted.Name, root.Checkout(submitted.Checkout), submitted.Edits,
                    submitted.Without, submitted.Minimal, submitted.Shared);
                // The worktree is made by now, so a name that fails to stick is a warning, not a failed creation.
                if (submitted.Feature != null)
                {
                    try { WorktreeFeature.Set(root, made.Branch.Branch, submitted.Feature); }
                    catch (SgException e) { root.Log.Warn("the feature name was not kept: " + e.Message); }
                }
                return made;
            },
            (card, made) => ShowNewWorktree(card, submitted.Checkout, made),
            worktree: new(submitted.Checkout, submitted.Name, root.WorktreePathFor(submitted.Name))));
        var r = made?.Branch;
        if (r == null && ReferenceEquals(root, Session.Root))
            Overview.Report.Show(ChipSeverity.Caution, "", "Worktree creation did not finish",
                "Your options are kept. Review Tasks for completed steps before trying again.", rows:
                [new ReportRow(ChipSeverity.Neutral, "", input.Name, "", "", "")
                {
                    ActionText = "Review and retry", Action = async () =>
                    {
                        if (ReferenceEquals(root, Session.Root)) await NewBranchAsync(root.Checkout(input.Checkout));
                        else await Dialogs.Info(this, "Open the original root", root.RootPath);
                    }
                }]);
        if (r != null)
        {
            Pane.Append($"worktree: {r.Path}");
            if (r.Shared.Count > 0) Pane.Append(SharedFolders.Describe(r.SharedMode) + ": " + string.Join(", ", r.Shared));
        }
        await RefreshAsync();
    }

    /// <summary>
    /// How a new worktree went. When its checkout edits could not go with it, the report says why and offers
    /// the transfer page, where each file and each overlap can be read.
    /// </summary>
    void ShowNewWorktree(ReportCard card, string checkout, NewWorktreeResult made)
    {
        var x = made.Branch;
        var detail = x.Path + (x.Shared.Count > 0 ? "\n" + SharedFolders.Describe(x.SharedMode) + ": " + string.Join(", ", x.Shared) : "");
        if (made.Carried is { } carried)
        {
            LocalEdits.Remove(checkout);
            detail += $"\n{carried.Files} checkout edit{(carried.Files == 1 ? "" : "s")} {(carried.Moved ? "moved" : "copied")} into it. Recovery shelves keep the earlier versions."
                + (carried.LeftBehind.Count > 0 ? $" {carried.LeftBehind.Count} stayed in the checkout." : "");
        }
        if (made.Stayed == null) { card.Show(ChipSeverity.Success, "\uE8F4", $"Worktree {x.Branch} is ready", detail); return; }
        var root = Session.Root;
        card.Show(ChipSeverity.Caution, "\uE8F4", $"Worktree {x.Branch} is ready. The checkout's edits stayed where they were", detail, rows:
            [new ReportRow(ChipSeverity.Caution, "", "Checkout edits", made.Stayed, "", "")
            {
                ActionText = "Review the transfer", Action = () =>
                {
                    if (root != null && ReferenceEquals(root, Session.Root))
                        Host.Go(() => new CheckoutTransferPage(root.Checkout(checkout), into: x.Branch), "transfer:" + checkout);
                    return Task.CompletedTask;
                },
            }]);
    }

    async Task ServerCheckoutAsync(CheckoutConfig? preselect)
    {
        var root = Session.Root;
        if (root == null || root.Config.Checkouts.Count == 0) return;   // the button is disabled in that case
        var input = await Dialogs.ServerCheckout(this, root, preselect);
        if (input == null) return;
        var r = await Reports.Run(Overview.Report, Pane, "server checkout " + input.Target, () => Server.Checkout(root, input.Near, input.Target, input.Name),
            (card, x) => card.Show(x.Snapshot.Warnings.Count > 0 ? ChipSeverity.Caution : ChipSeverity.Success, "",
                $"Checkout {x.Checkout.Name} is at {Rev.Label(x.Snapshot.Revision, x.Snapshot.Commit)}", x.Checkout.Path,
                [new ReportCount(ChipSeverity.Caution, "", x.Snapshot.Warnings.Count, $"{x.Snapshot.Warnings.Count} warning(s) from the first snapshot, one per row.")],
                x.Snapshot.Warnings.Select(w => new ReportRow(ChipSeverity.Caution, "", "warning", "first snapshot", w, w))));
        if (r != null) Pane.Append($"checkout {r.Checkout.Name}: {r.Checkout.Path}, {Rev.Label(r.Snapshot.Revision, r.Snapshot.Commit)}");
        await RefreshAsync();
    }

    /// <summary>
    /// A sync as a report: the revision it reached, then a chip and a row for everything it could not leave
    /// clean. The svn conflicts, the local edits left out and the warnings used to be a line in the log alone.
    /// </summary>
    static void ShowSync(ReportCard card, SyncResult r)
    {
        var severity = r.Conflicts > 0 ? ChipSeverity.Critical : r.Overlaid + r.Warnings.Count > 0 ? ChipSeverity.Caution : ChipSeverity.Success;
        var git = r.Commit.Length > 0;
        var headline = r.Conflicts > 0 ? $"{r.Checkout} is at {r.Label}, with {r.Conflicts} conflict(s) in the checkout"
            : $"{r.Checkout} is at {r.Label}" + (r.Changed ? "" : ", nothing new");
        var detail = r.Changed ? "A new snapshot. Rebase the worktrees when you want what came in." : "The snapshot was already at this revision.";
        ReportCount[] counts =
        [
            new(ChipSeverity.Critical, "", r.Conflicts, $"{r.Conflicts} conflict(s) in the checkout. Resolve them there; the snapshot holds the server's side."),
            new(ChipSeverity.Attention, "", r.Overlaid, $"{r.Overlaid} local edit(s) of the checkout are not in the snapshot, which holds what the server has."),
            new(ChipSeverity.Caution, "", r.Warnings.Count, $"{r.Warnings.Count} warning(s), one per row."),
            new(ChipSeverity.Neutral, "", r.KeptSwitched.Count, git
                ? $"{r.KeptSwitched.Count} submodule(s) on a branch of their own, not at the commit the parent pins."
                : $"{r.KeptSwitched.Count} external(s) kept switched away from what svn:externals declares."),
        ];
        var rows = r.Warnings.Select(w => new ReportRow(ChipSeverity.Caution, "", "warning", "", w, w))
            .Concat(r.KeptSwitched.Select(k => new ReportRow(ChipSeverity.Neutral, "", k, git ? "submodule, on its branch" : "external, kept switched",
                git ? "Sync moved it up its branch, not to the pin." : "Sync left it pointed where it is.", k)));
        card.Show(severity, "", headline, detail, counts, rows);
    }
}
