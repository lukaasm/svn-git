using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sg.Core;

public sealed record CheckoutResult(CheckoutConfig Checkout, SnapshotInfo Snapshot);

public sealed class SyncResult
{
    public string Checkout = "";
    public long Revision;
    /// <summary>The server commit the snapshot holds, for a git checkout. Empty for SVN.</summary>
    public string Commit = "";
    public string Label => Rev.Label(Revision, Commit);
    public string Sha = "";
    public List<ExternalInfo> Externals = new();
    public int Overlaid;
    public int Conflicts;
    public bool Changed;
    /// <summary>Externals sync kept pointed somewhere other than svn:externals declares.</summary>
    public List<string> KeptSwitched = new();
    public List<string> Warnings = new();
}

public sealed record BranchResult(string Branch, string Path, string Checkout, List<string> Excluded, List<string> Shared, SharedMode SharedMode);

public sealed class RebaseResult
{
    public string Branch = "";
    public string Checkout = "";
    public bool Ok;
    public bool Conflict;
    public int Ahead;
    public string Output = "";
    /// <summary>Shared folders of a clone or copy worktree that were mirrored from the checkout after the rebase.</summary>
    public List<string> Refreshed = new();
}

public sealed class CheckoutStatus
{
    public string Name = "";
    public CheckoutKind Kind;
    public string Path = "";
    public string Url = "";
    public long Revision;
    /// <summary>The server commit the snapshot holds, for a git checkout. Empty for SVN.</summary>
    public string Commit = "";
    public string Label => Rev.Label(Revision, Commit);
    public string Snapshot = "";
    /// <summary>When the snapshot was taken: the last sync. Null before the first one.</summary>
    public DateTimeOffset? SnapshotTaken;
    public int? LocalEdits;
    /// <summary>Sets of local changes put aside from this checkout, waiting to be taken back.</summary>
    public int Shelves;
    public List<ExternalInfo> Externals = new();
}

public sealed class RemoteEntry
{
    public string Rel = "";
    public string Url = "";
    public long Snapshot;
    public long Server;
    public int Commits;
    public bool Behind => Server > Snapshot;
}

/// <summary>What the server has that the snapshot does not. One entry for the root and one per external.</summary>
public sealed class RemoteCheckResult
{
    public string Checkout = "";
    public List<RemoteEntry> Entries = new();
    public bool Behind => Entries.Any(e => e.Behind);
    public int Commits => Entries.Sum(e => e.Commits);
}

public sealed class WorktreeStatus
{
    public string Branch = "";
    public string Path = "";
    public string Base = "";
    public int Ahead;
    /// <summary>Snapshots on the base that the branch does not have yet.</summary>
    public int Behind;
    public bool NeedsRebase;
    /// <summary>A rebase or an import stopped here. Conflicts holds the files it left in conflict.</summary>
    public Replay Stopped;

    /// <summary>Something is half done in this worktree, whichever of the two it is.</summary>
    public bool BackupFinalizing;
    public bool OperationPending;
    public bool RebaseInProgress => Stopped != Replay.None || BackupFinalizing || OperationPending;

    public int Conflicts;
    public bool Dirty;
    /// <summary>How many tracked files are changed and not committed. Untracked files are not in it.</summary>
    public int DirtyFiles;
    public bool Pending;
    public bool Missing;
    /// <summary>How its shared folders were made: junction, clone or copy. Empty for a worktree older than the choice.</summary>
    public string Shared = "";
    /// <summary>Sets of changes put aside from this worktree, waiting to be taken back.</summary>
    public int Shelves;
    /// <summary>Commits the backup does not hold: 0 when it holds the tip, -1 when the branch was never backed up.</summary>
    public int NotBackedUp = -1;
    /// <summary>When the backup last held this branch.</summary>
    public DateTimeOffset? BackedUp;
    /// <summary>Why the last backup did not send this branch or its uncommitted changes, until one does. Null when nothing failed.</summary>
    public string? BackupFailed;
    /// <summary>
    /// The backup holds a copy of this branch this machine does not: "newer: ..." when it is ahead of what is
    /// here, "differs: ..." when the two hold different work. Null when the last backup found nothing of the kind.
    /// A pull takes it, and clears this.
    /// </summary>
    public string? BackupRemote;
    /// <summary>Left out of the backup on purpose: nothing of this worktree goes, and the counts above say nothing about it.</summary>
    public bool BackupExcluded;
    /// <summary>The feature the branch is for, as its owner named it. Null when nobody did.</summary>
    public string? Feature;
}

public sealed class StatusResult
{
    public string Root = "";
    /// <summary>Where backups go, when somewhere.</summary>
    public string? BackupUrl;
    public List<CheckoutStatus> Checkouts = new();
    public List<WorktreeStatus> Worktrees = new();
}

/// <summary>The bridge operations. Push lives in its own file.</summary>
public static class Ops
{
    static readonly (string Key, string Value)[] StoreConfig =
    {
        ("core.autocrlf", "false"),
        ("core.safecrlf", "false"),
        ("core.filemode", "false"),
        ("core.longpaths", "true"),
        ("core.symlinks", "false"),
        ("core.untrackedCache", "true"),
        ("feature.manyFiles", "true"),
        ("core.bigFileThreshold", "1m"),
        ("core.looseCompression", "0"),
        ("gc.auto", "0"),
        ("core.quotePath", "false"),
        // The rest is for a rebase that stops. rerere remembers how a conflict was settled and settles
        // the same one again by itself: a push rebases and aborts on the first conflict, and the rebase
        // that follows by hand used to meet every one of them twice. zdiff3 puts the version both sides
        // started from between the markers, which is what a hand or an agent needs to see what each side
        // did. The rename limit is for a snapshot that moved a folder: past it git stops looking for
        // renames and every file the branch touched in there conflicts as changed against deleted.
        ("rerere.enabled", "true"),
        ("rerere.autoUpdate", "true"),
        ("merge.conflictStyle", "zdiff3"),
        ("merge.renameLimit", "32767"),
        // A bare repository keeps no reflog unless it is told to. This store's branches are worked on
        // through worktrees and rewritten by rebase, squash and reword, and the reflog is what says that
        // a backup elsewhere holds this branch's own older state rather than another machine's work.
        ("core.logAllRefUpdates", "true"),
    };

    /// <summary>
    /// Bumped when StoreConfig gains a key, so a store made by an older sg gets it on the next open.
    /// The version is a key in the store's own config, read from the file rather than from git, so an
    /// open that has nothing to do costs a file read and no process.
    /// </summary>
    const int StoreConfigVersion = 4;

    /// <summary>Every existing worktree of an SVN checkout's branch reads no .gitattributes from its tree.</summary>
    static void IgnoreTreeAttributesInSvnWorktrees(SgRoot root)
    {
        var coPaths = root.Config.Checkouts.Select(c => c.Path.TrimEnd('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var w in root.Git.WorktreeList())
        {
            if (w.Bare || coPaths.Contains(w.Path.TrimEnd('\\', '/')) || !Directory.Exists(w.Path)) continue;
            var branch = w.Branch ?? root.Git.RebaseHeadName(w.Path);
            if (branch == null) continue;
            var baseName = root.Git.ConfigGet($"branch.{branch}.sgBase");
            var co = baseName != null ? root.Config.Checkouts.FirstOrDefault(c => c.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)) : null;
            if (co is { IsGit: false }) root.Git.IgnoreTreeAttributes(w.Path);
        }
    }

    /// <summary>Every StoreConfig key, then the version they are, then fsmonitor when it is asked for.</summary>
    static IEnumerable<(string Key, string Value)> StoreSettings(bool fsmonitor) =>
        StoreConfig.Append(("sg.configVersion", StoreConfigVersion.ToString(CultureInfo.InvariantCulture)))
            .Concat(fsmonitor ? [("core.fsmonitor", "true")] : []);

    /// <summary>Writes every StoreConfig key a store made by an older sg lacks. Nothing when it is current.</summary>
    public static void UpgradeStore(SgRoot root)
    {
        var file = Path.Combine(root.StorePath, "config");
        string text;
        try { text = File.Exists(file) ? File.ReadAllText(file) : ""; }
        catch (IOException) { return; }
        if (Regex.IsMatch(text, @"(?im)^\s*configVersion\s*=\s*" + StoreConfigVersion + @"\s*$")) return;
        root.Git.ConfigMany(StoreSettings(fsmonitor: false));
        IgnoreTreeAttributesInSvnWorktrees(root);
        root.Log.Info("store settings brought up to date: " + root.StorePath);
    }

    // ---- init ----

    public static SgRoot Init(string rootPath, ILog log, bool fsmonitor = true, string gitExe = "git", string svnExe = "svn")
    {
        rootPath = Path.GetFullPath(rootPath).TrimEnd('\\', '/');
        if (Directory.Exists(Path.Combine(rootPath, ".sg"))) throw new SgException("already an sg root: " + rootPath);
        Directory.CreateDirectory(rootPath);
        var cfg = new SgConfig { Root = rootPath, GitExe = gitExe, SvnExe = svnExe };
        var root = SgRoot.Create(rootPath, cfg, log);
        root.Git.InitBare();
        root.Git.ConfigMany(StoreSettings(fsmonitor));
        root.Git.EnsureRootCommit();
        root.RefreshExcludes();
        log.Info("sg root ready: " + rootPath);
        return root;
    }

    // ---- checkout add ----

    /// <summary>
    /// A checkout that does not exist yet: svn checkout or git clone the URL into a folder, then register
    /// it like any other. The name defaults to the last part of the URL - for git the branch after the #,
    /// or the repository - and the folder to the root's own folder plus the name, which is where
    /// server-checkout puts its copies too. Skip, junctions and optional are typed, not picked, because
    /// there is nothing on disk to pick from yet. kind null reads the URL: a git URL is one that says so.
    /// </summary>
    public static CheckoutResult CheckoutFromUrl(SgRoot root, string url, string? folder = null, IEnumerable<string>? skip = null,
        IEnumerable<string>? junctions = null, IEnumerable<string>? optional = null, string? name = null, SharedMode? shared = null,
        CheckoutKind? kind = null)
    {
        url = url.Trim().TrimEnd('/');
        var vcs = root.Vcs(kind ?? GitLocation.KindOfUrl(url));
        if (vcs.Kind == CheckoutKind.Svn && !url.Contains("://"))
            throw new SgException("give a full SVN URL, like http://svn/repo/branches/x: " + url);
        name ??= vcs.NameFromUrl(url);
        root.Git.CheckBranchName(name);
        folder = Path.GetFullPath(folder ?? Path.Combine(root.RootPath, name)).TrimEnd('\\', '/');
        if (File.Exists(folder)) throw new SgException("a file is in the way: " + folder);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new SgException("folder exists and is not empty: " + folder + ". Register it with 'checkout add' if it is already a working copy.");
        if (root.Config.Checkouts.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new SgException("checkout name already in use: " + name);
        if (!vcs.UrlExists(root, url)) throw new SgException("not on the server: " + url);

        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        vcs.CheckoutUrl(root, url, folder);
        return CheckoutAdd(root, folder, skip, junctions, optional, name, shared, vcs.Kind);
    }

    /// <summary>
    /// Registers a working copy that is already on disk and builds its first snapshot. kind null reads the
    /// folder: a .git in it is a git clone, anything else is taken for an SVN working copy.
    /// </summary>
    public static CheckoutResult CheckoutAdd(SgRoot root, string folder, IEnumerable<string>? skip = null,
        IEnumerable<string>? junctions = null, IEnumerable<string>? optional = null, string? name = null, SharedMode? shared = null,
        CheckoutKind? kind = null)
    {
        folder = Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (!Directory.Exists(folder)) throw new SgException("no such folder: " + folder);
        name ??= Path.GetFileName(folder);
        root.Git.CheckBranchName(name);
        if (root.Config.Checkouts.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new SgException("checkout name already in use: " + name);
        if (root.Config.Checkouts.Any(c => c.Path.TrimEnd('\\', '/').Equals(folder, StringComparison.OrdinalIgnoreCase)))
            throw new SgException("folder already registered: " + folder);

        var vcs = root.Vcs(kind ?? KindOfFolder(folder));
        var info = vcs.Describe(root, folder);
        using var _ = root.Lock();

        var co = new CheckoutConfig
        {
            Name = name,
            Kind = info.Kind,
            Remote = info.Kind == CheckoutKind.Git ? info.Remote : null,
            Branch = info.Kind == CheckoutKind.Git ? info.Branch : null,
            Path = folder,
            Url = info.Url,
            ReposRoot = info.ReposRoot,
            Skip = Clean(skip),
            Junctions = Clean(junctions),
            Shared = shared ?? SharedMode.Junction,
            Optional = Clean(optional),
        };
        foreach (var j in co.Junctions)
            if (!co.Skip.Contains(j, StringComparer.OrdinalIgnoreCase)) co.Skip.Add(j);

        root.Config.Checkouts.Add(co);
        SnapshotInfo snap;
        try
        {
            vcs.Attach(root, co);
            root.Save();
            root.Log.Info(co.IsGit
                ? $"first snapshot of {name}: the branch's history is copied into the store once, this can take a while"
                : $"first snapshot of {name}: every file is hashed once, this can take a while");
            snap = vcs.BuildSnapshot(root, co, null, null);
        }
        catch (Exception)
        {
            // Stopping here must not leave a checkout registered with no snapshot behind it.
            root.Config.Checkouts.RemoveAll(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            root.Save();
            vcs.Detach(root, co);
            root.Log.Warn($"{name} was not registered: the first snapshot did not finish");
            throw;
        }
        root.RefreshExcludes(co.Name);
        return new CheckoutResult(co, snap);
    }

    /// <summary>
    /// A folder with a .git of its own is a git clone. Anything else is taken for an SVN working copy, which
    /// svn then confirms - and so is one whose .git is a file pointing into an sg store: that is an SVN
    /// checkout some root already holds, and the SVN side says so in those words.
    /// </summary>
    public static CheckoutKind KindOfFolder(string folder)
    {
        var dotGit = Path.Combine(folder, ".git");
        if (Directory.Exists(dotGit)) return CheckoutKind.Git;
        if (!File.Exists(dotGit)) return CheckoutKind.Svn;
        try
        {
            var line = File.ReadAllText(dotGit).Trim();
            if (line.StartsWith("gitdir:"))
            {
                var gd = line[7..].Trim();
                if (!Path.IsPathRooted(gd)) gd = Path.Combine(folder, gd);
                if (File.Exists(Path.Combine(gd, "..", "..", "sg.json"))) return CheckoutKind.Svn;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return CheckoutKind.Git;
    }

    static List<string> Clean(IEnumerable<string>? paths) =>
        (paths ?? []).Select(PathUtil.Rel).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ---- editing a registered checkout ----

    /// <summary>What may be changed about a checkout after it is registered. Null leaves a field alone.</summary>
    public sealed record CheckoutEdit(string? Name = null, List<string>? Skip = null,
        List<string>? Junctions = null, List<string>? Optional = null, List<string>? PushOrder = null, SharedMode? Shared = null);

    /// <summary>
    /// Changes a registered checkout in place. The name is the interesting one: it is the snapshot ref,
    /// so renaming moves refs/remotes/svn/&lt;name&gt;, re-points every branch that was born from it, and
    /// renames the cached ignore file. Nothing here touches SVN, and nothing re-hashes the checkout.
    /// </summary>
    public static void UpdateCheckout(SgRoot root, CheckoutConfig co, CheckoutEdit edit)
    {
        using var _ = root.Lock();
        var git = root.Git;

        if (edit.Name != null && !edit.Name.Equals(co.Name, StringComparison.Ordinal))
        {
            var name = edit.Name.Trim();
            if (name.Length == 0) throw new SgException("a checkout needs a name");
            git.CheckBranchName(name);
            if (root.Config.Checkouts.Any(c => !ReferenceEquals(c, co) && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new SgException("checkout name already in use: " + name);

            var oldRef = root.SnapshotRef(co);
            var oldIgnores = root.IgnoreFileFor(co);
            var sha = git.RefSha(oldRef);
            var oldName = co.Name;
            co.Name = name;

            if (sha != null)
            {
                // Move the ref before anything reads it under the new name, and only then drop the old.
                git.UpdateRef(root.SnapshotRef(co), sha);
                git.DeleteRef(oldRef);
            }
            // Every branch born from this checkout remembers it by name.
            foreach (var (branch, baseName) in git.BranchBases())
                if (baseName.Equals(oldName, StringComparison.OrdinalIgnoreCase))
                    git.Config($"branch.{branch}.sgBase", name);

            var newIgnores = root.IgnoreFileFor(co);
            try
            {
                if (File.Exists(oldIgnores) && !File.Exists(newIgnores)) File.Move(oldIgnores, newIgnores);
            }
            catch (IOException) { /* RefreshExcludes writes it again below */ }
            root.Vcs(co).Renamed(root, co, oldName);
            root.Log.Info($"checkout {oldName} is now {name}");
        }

        if (edit.Skip != null) co.Skip = Clean(edit.Skip);
        if (edit.Junctions != null) co.Junctions = Clean(edit.Junctions);
        if (edit.Optional != null) co.Optional = Clean(edit.Optional);
        if (edit.PushOrder != null) co.PushOrder = Clean(edit.PushOrder);
        if (edit.Shared != null) co.Shared = edit.Shared.Value;
        // A shared folder is never stored, the way checkout add arranges it.
        foreach (var j in co.Junctions)
            if (!co.Skip.Contains(j, StringComparer.OrdinalIgnoreCase)) co.Skip.Add(j);

        root.Save();
        if (edit.Skip != null || edit.Junctions != null || edit.Name != null) root.RefreshExcludes(co.Name);
    }

    // ---- externals ----

    /// <summary>Where one external of a checkout currently points, and where its property says it should.</summary>
    public sealed class ExternalState
    {
        /// <summary>Path relative to the checkout. Never empty: the root is not an external.</summary>
        public string Rel = "";
        /// <summary>Where this working copy is pointed right now.</summary>
        public string Url = "";
        /// <summary>Where svn:externals says it goes. Empty when it could not be read.</summary>
        public string Declared = "";
        public long Revision;
        /// <summary>The commit a git submodule is at. Empty for SVN.</summary>
        public string Commit = "";
        public string ReposRoot = "";
        /// <summary>What the server calls where it is: r266, or the short commit.</summary>
        public string Label => Rev.Label(Revision, Commit);
        /// <summary>Switched away from what the property declares, here and not on the server.</summary>
        public bool Switched => Declared.Length > 0 && !Url.TrimEnd('/').Equals(Declared.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every external of a checkout: where it points now, and where the committed svn:externals says it
    /// should. The two differ when someone switched one locally, which is a working copy state and not
    /// a commit anyone else sees. A git checkout's are its submodules: declared is the repository,
    /// which means the commit the parent pins, and a submodule on a branch of its own is switched.
    /// </summary>
    public static List<ExternalState> ExternalsOf(SgRoot root, CheckoutConfig co) => root.Vcs(co).Externals(root, co);

    /// <summary>The branches a URL could be pointed at: the siblings of its own branch on the server.</summary>
    public static List<string> BranchNames(SgRoot root, CheckoutConfig co, string url) => root.Vcs(co).BranchNames(root, co, url);

    /// <summary>The same URL, pointed at another branch. The rule server branches already use.</summary>
    public static string UrlForBranch(SgRoot root, CheckoutConfig co, string url, string branch) =>
        root.Vcs(co).UrlForBranch(root, co, url, branch);

    /// <summary>
    /// Points one external at another URL, here only: svn switch on the external's own working copy,
    /// nothing committed. The next sync records the new content and URL in the snapshot.
    /// </summary>
    public static UpstreamUpdate SwitchExternal(SgRoot root, CheckoutConfig co, string rel, string url) =>
        root.Vcs(co).SwitchExternal(root, co, rel, url);

    // ---- sync ----

    /// <summary>
    /// Brings the checkout up to the server's newest and takes a new snapshot of it: svn update, or a
    /// fetch and a fast-forward of the clone. Local edits stay where they are and stay out of the snapshot.
    /// </summary>
    public static SyncResult Sync(SgRoot root, CheckoutConfig co)
    {
        using var _ = root.Lock();
        var git = root.Git;
        var vcs = root.Vcs(co);
        var snapRef = root.SnapshotRef(co);
        var prevSha = git.RefSha(snapRef);
        var prev = prevSha != null ? SnapshotMeta.Parse(git.Body(prevSha)) : null;

        var upd = vcs.Update(root, co);
        var snap = vcs.BuildSnapshot(root, co, prevSha, info => vcs.LogsSince(root, co, prev, info));
        return new SyncResult
        {
            Checkout = co.Name,
            Revision = snap.Revision,
            Commit = snap.Commit,
            Sha = snap.Sha,
            Externals = snap.Externals,
            Overlaid = snap.Overlaid,
            Conflicts = upd.Conflicts,
            Changed = !snap.Unchanged,
            KeptSwitched = upd.KeptSwitched,
            Warnings = upd.Warnings.Concat(snap.Warnings).ToList(),
        };
    }

    // ---- branch ----

    /// <summary>
    /// Why the name cannot be used, in the words of what is actually there. "branch exists: graph" left
    /// three questions unanswered: is something using it, would removing it lose anything, and which
    /// command fixes it. The commonest way to see this is a removal that stopped half way, and that case
    /// looks identical to a branch someone is working in unless the message separates them.
    /// </summary>
    static string NameTaken(SgRoot root, string name)
    {
        var git = root.Git;
        var wt = git.WorktreeList().FirstOrDefault(w => w.Branch == name);
        if (wt != null && Directory.Exists(wt.Path))
            return $"branch \"{name}\" is already checked out at {wt.Path}. "
                   + $"Work in that folder, or remove it first with: sg rm {name}";
        if (wt != null)
            return $"branch \"{name}\" still claims the folder {wt.Path}, which is not on disk any more. "
                   + $"A removal stopped half way. Finish it with: sg rm {name}";

        // A branch with no worktree at all: the folder went and the branch did not. Whether that matters
        // is whether anything on it never reached SVN, so the message counts before it advises.
        var unpushed = 0;
        var basedOn = git.BranchBases().GetValueOrDefault(name);
        var snap = basedOn == null ? null : root.Config.Checkouts
            .FirstOrDefault(c => c.Name.Equals(basedOn, StringComparison.OrdinalIgnoreCase));
        if (snap != null)
        {
            try { unpushed = git.RevList(null, $"{root.SnapshotRef(snap)}..refs/heads/{name}").Count; }
            catch (SgException) { /* the count is a courtesy; the collision is the message */ }
        }
        return $"branch \"{name}\" exists with no worktree, left behind by a removal that did not delete it. "
               + (unpushed > 0
                   ? $"It still has {unpushed} commit(s) that never reached SVN, so removing it would lose them. "
                     + $"Push it, export it with \"sg export {name}\", or use another name."
                   : $"Nothing on it is unpushed. Remove it with: sg rm {name} — or use another name.");
    }

    /// <summary>Why the folder cannot be used. A live worktree and an abandoned folder want different answers.</summary>
    static string FolderTaken(SgRoot root, string dir, string name)
    {
        var owner = root.Git.WorktreeList().FirstOrDefault(w => w.Path.Equals(dir, StringComparison.OrdinalIgnoreCase));
        if (owner != null)
            return $"folder exists: {dir}, and worktree \"{owner.Branch ?? "(detached)"}\" is using it. "
                   + $"Remove that worktree first, or give the branch another name.";
        return File.Exists(dir)
            ? $"a file is in the way: {dir}. Move or delete it, or use another name than \"{name}\"."
            : $"folder exists: {dir}, and no worktree is using it — it was left behind. "
              + $"Delete the folder, or use another name than \"{name}\".";
    }

    /// <summary>
    /// A branch and its worktree. shared says how the checkout's shared folders come along: null takes
    /// the checkout's setting. A clone is refused up front, before anything is made, when the volumes
    /// cannot do it; the reason names the volumes so the fix is obvious.
    /// </summary>
    public static BranchResult Branch(SgRoot root, string name, CheckoutConfig co, IEnumerable<string>? without = null, bool minimal = false,
        SharedMode? shared = null)
    {
        var git = root.Git;
        git.CheckBranchName(name);
        if (git.RefSha("refs/heads/" + name) != null) throw new SgException(NameTaken(root, name));
        var snapRef = root.SnapshotRef(co);
        if (git.RefSha(snapRef) == null) throw new SgException($"no snapshot of {co.Name} yet. Run: sg sync {co.Name}");
        var dir = root.WorktreePathFor(name);
        if (Directory.Exists(dir) || File.Exists(dir)) throw new SgException(FolderTaken(root, dir, name));
        var mode = shared ?? co.Shared;
        if (mode == SharedMode.Clone && co.Junctions.Count > 0)
        {
            var problem = SharedFolders.CloneProblem(co.Path, Path.GetDirectoryName(dir)!);
            if (problem != null) throw new SgException("cannot clone the shared folders: " + problem + ". Use --shared junction or --shared copy.");
        }
        using var _ = root.Lock();

        var excluded = Clean(without);
        if (minimal) excluded.AddRange(co.Optional.Where(o => !excluded.Contains(o, StringComparer.OrdinalIgnoreCase)));

        git.WorktreeAddBranchNoCheckout(dir, name, snapRef);
        if (!co.IsGit) git.IgnoreTreeAttributes(dir);
        if (excluded.Count > 0) git.SparseSetCone(dir, ConeDirsExcluding(git, snapRef, excluded));
        root.Log.Info("writing files into " + dir);
        git.CheckoutForceProgress(dir, name, (n, t) => root.Log.Progress("writing files", n, t, "files", null));
        root.Log.ProgressEnd("writing files", null);

        var made = SharedFolders.Populate(root.Log, co, dir, mode);
        AgentNotes.Write(dir, co, made, mode);
        root.WriteWorktreeGitignore(co, dir);
        git.Config($"branch.{name}.sgBase", co.Name);
        git.Config($"branch.{name}.sgShared", SharedFolders.Name(mode));
        return new BranchResult(name, dir, co.Name, excluded, made, mode);
    }

    /// <summary>Cone-mode directories that give "everything except these folders".</summary>
    static List<string> ConeDirsExcluding(Git git, string treeish, List<string> excluded)
    {
        var result = new List<string>();
        void Expand(string dir)
        {
            foreach (var e in git.LsTreeChildren(treeish, dir).Where(e => e.Type == "tree"))
            {
                var rel = e.Path;
                if (excluded.Any(x => x.Equals(rel, StringComparison.OrdinalIgnoreCase))) continue;
                if (excluded.Any(x => PathUtil.IsUnder(x, rel) && !x.Equals(rel, StringComparison.OrdinalIgnoreCase))) Expand(rel);
                else result.Add(rel);
            }
        }
        Expand("");
        return result;
    }

    // ---- rewriting the branch's own commits ----

    /// <summary>What a squash or a reword left behind.</summary>
    public sealed record RewriteResult(string Branch, string Sha, int Replaced);

    /// <summary>
    /// One run of commits, ready to be replaced: the branch it sits on, its ends, and the commits above
    /// it that will have to be replayed. Every rule about what may be rewritten is checked here.
    /// </summary>
    sealed record Rewritable(string Worktree, string Branch, string Oldest, string Newest, bool AtTip, List<string> Messages);

    /// <summary>
    /// The commits a rewrite is allowed to touch, or an error saying why not. Only the branch's own
    /// commits qualify: a snapshot is what SVN said, and rewriting one would make the branch a lie
    /// about where it came from. The run has to be unbroken, because a commit in the middle of it
    /// cannot be kept while the ones around it go.
    /// </summary>
    static Rewritable Check(SgRoot root, string worktree, IReadOnlyList<string> shas)
    {
        var git = root.Git;
        worktree = git.Toplevel(worktree);
        var branch = git.CurrentBranch(worktree);
        var snapRef = root.SnapshotRef(BaseCheckout(root, branch));

        if (shas.Count == 0) throw new SgException("no commits were picked");
        if (Conflicts.HasPending(git, worktree))
            throw new SgException(Conflicts.Note(git, worktree) + ". " + Conflicts.Where);
        if (!git.IsClean(worktree))
            throw new SgException("the worktree has uncommitted changes: " + worktree
                + "\nRewriting commits moves the branch out from under them. Commit them first, or discard them.");

        // The branch's own commits, newest first. Anything not in here is a snapshot or another branch's.
        var own = git.RevList(worktree, snapRef + "..HEAD");
        var at = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < own.Count; i++) at[own[i]] = i;

        var picked = new List<int>();
        foreach (var sha in shas)
        {
            if (!at.TryGetValue(sha, out var i))
                throw new SgException($"{Short(sha)} is not one of this branch's own commits. Snapshots of SVN cannot be rewritten.");
            picked.Add(i);
        }
        picked.Sort();
        for (var i = 1; i < picked.Count; i++)
            if (picked[i] != picked[i - 1] + 1)
                throw new SgException("the picked commits do not sit next to each other. Squashing joins one unbroken run of commits, with nothing left in between.");

        var newest = own[picked[0]];
        var oldest = own[picked[^1]];
        var messages = picked.Select(i => git.Body(own[i]).TrimEnd()).Reverse().ToList();   // oldest first, the way git squashes
        return new Rewritable(worktree, branch, oldest, newest, picked[0] == 0, messages);
    }

    static string Short(string sha) => sha.Length >= 8 ? sha[..8] : sha;

    /// <summary>
    /// The message a squash starts from: every message in the run, oldest first, the way
    /// "git rebase --interactive" hands them over. Nothing is committed by asking for it.
    /// </summary>
    public static string SquashMessage(SgRoot root, string worktree, IReadOnlyList<string> shas) =>
        string.Join("\n\n", Check(root, worktree, shas).Messages.Where(m => m.Length > 0));

    /// <summary>Joins an unbroken run of the branch's commits into one. The commits above it are replayed on top.</summary>
    public static RewriteResult Squash(SgRoot root, string worktree, IReadOnlyList<string> shas, string message)
    {
        using var operation = root.Lock();
        if (shas.Count < 2) throw new SgException("squashing joins two commits or more");
        return Replace(root, Check(root, worktree, shas), message, shas.Count);
    }

    /// <summary>Gives one commit a new message and leaves everything it changed exactly as it was.</summary>
    public static RewriteResult Reword(SgRoot root, string worktree, string sha, string message) =>
        Replace(root, Check(root, worktree, new[] { sha }), message, 1);

    /// <summary>
    /// The message a revert starts from: what it undoes, named. git writes "Revert" and the subject; a
    /// run of them says so once and lists them, which is what a person reads before pressing the button.
    /// </summary>
    public static string RevertMessage(SgRoot root, string worktree, IReadOnlyList<string> shas)
    {
        using var operation = root.Lock();
        var git = root.Git;
        var picked = Reachable(root, worktree, shas);
        if (picked.Count == 1) return $"Revert \"{git.Subject(picked[0])}\"\n\nThis undoes commit {Short(picked[0])}.\n";
        var lines = picked.Select(s => $"  {Short(s)}  {git.Subject(s)}");
        return $"Revert {picked.Count} commits\n\nThis undoes:\n{string.Join("\n", lines)}\n";
    }

    /// <summary>
    /// Undoes what the given commits changed, as one new commit on top. Nothing is rewritten: the
    /// commits stay in the history and a new one takes their changes back out, which is the only kind
    /// of undo that is safe once something has been shared. Reverting is refused where the changes no
    /// longer apply cleanly, and nothing is left half done when that happens.
    /// </summary>
    public static RewriteResult Revert(SgRoot root, string worktree, IReadOnlyList<string> shas, string message)
    {
        using var operation = root.Lock();
        var git = root.Git;
        worktree = git.Toplevel(worktree);
        var branch = git.CurrentBranch(worktree);
        if (message.Trim().Length == 0) throw new SgException("a commit needs a message");
        if (Conflicts.HasPending(git, worktree))
            throw new SgException(Conflicts.Note(git, worktree) + ". " + Conflicts.Where);
        if (!git.IsClean(worktree))
            throw new SgException("the worktree has uncommitted changes: " + worktree
                + "\nA revert writes over the same files. Commit them first, or discard them.");

        // Newest first: undoing a run works backwards, the way it was built up.
        var picked = Reachable(root, worktree, shas);
        var r = git.RevertNoCommit(worktree, picked);
        if (!r.Ok)
        {
            git.RevertAbort(worktree);
            throw new SgException("these changes do not come back out cleanly, so nothing was changed:\n"
                + (r.StdErr.Trim() + "\n" + r.StdOut.Trim()).Trim()
                + "\nUndo them by hand in the worktree instead, and commit that.");
        }
        if (git.IsClean(worktree))
        {
            git.RevertAbort(worktree);
            throw new SgException("there is nothing to take back out: what those commits changed is not in the branch any more.");
        }
        var sha = git.CommitAsUser(worktree, message.TrimEnd() + "\n");
        return new RewriteResult(branch, sha, picked.Count);
    }

    /// <summary>
    /// The picked commits, newest first, checked to be the branch's own. A snapshot is what SVN said and
    /// undoing one here would put the whole of a sync back out again; the SVN side reverses a revision.
    /// </summary>
    static List<string> Reachable(SgRoot root, string worktree, IReadOnlyList<string> shas)
    {
        var git = root.Git;
        worktree = git.Toplevel(worktree);
        var branch = git.CurrentBranch(worktree);
        var snapRef = root.SnapshotRef(BaseCheckout(root, branch));
        if (shas.Count == 0) throw new SgException("no commits were picked");

        var own = git.RevList(worktree, snapRef + "..HEAD");
        var at = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < own.Count; i++) at[own[i]] = i;
        var picked = new List<(int At, string Sha)>();
        foreach (var sha in shas)
        {
            if (!at.TryGetValue(sha, out var i))
                throw new SgException($"{Short(sha)} is not one of this branch's own commits. A snapshot of SVN is undone on the SVN side, by reversing its revision.");
            picked.Add((i, sha));
        }
        return picked.OrderBy(p => p.At).Select(p => p.Sha).ToList();
    }

    /// <summary>
    /// Puts one commit where the run was: the run's own last tree, its first commit's parent, and the
    /// given message. The new commit changes the same bytes the run did, so replaying what sat above it
    /// cannot conflict; a rebase that fails anyway is undone rather than left half done.
    /// </summary>
    static RewriteResult Replace(SgRoot root, Rewritable r, string message, int replaced)
    {
        var git = root.Git;
        if (message.Trim().Length == 0) throw new SgException("a commit needs a message");

        var sha = git.CommitTreeAs(git.TreeOf(r.Newest), git.ParentOf(r.Oldest), message.TrimEnd() + "\n", git.AuthorOf(r.Oldest));

        if (r.AtTip)
        {
            // Nothing sits above the run, so the branch simply moves. The new commit has the tree the
            // branch already has on disk, so no file is touched by this.
            git.ResetHard(r.Worktree, sha);
        }
        else
        {
            var result = git.RebaseOnto(r.Worktree, sha, r.Newest, r.Branch);
            if (!result.Ok)
            {
                git.RebaseAbort(r.Worktree);
                throw new SgException("the commits above could not be replayed, so nothing was changed:\n"
                    + (result.StdErr.Trim() + "\n" + result.StdOut.Trim()).Trim());
            }
        }
        return new RewriteResult(r.Branch, git.HeadSha(r.Worktree), replaced);
    }

    // ---- taking one commit out of the middle ----

    /// <summary>
    /// What taking one commit out of a branch left behind: the commit that went, the new tip, how many
    /// commits above it were replayed, the shelf it went onto when it was shelved, and the Activity record
    /// whose checkpoint still holds the branch as it was.
    /// </summary>
    public sealed record TakeOutResult(string Branch, string Commit, string Subject, string Tip, int Replayed, string? Shelf, string Operation);

    /// <summary>
    /// Takes one of the branch's own commits out of it, from anywhere on it. The commits above it are
    /// replayed onto the one under it, and the branch moves there. Nothing is thrown away for good: the
    /// branch as it was stays in Activity, which can make a new branch of it.
    /// </summary>
    public static TakeOutResult Discard(SgRoot root, string worktree, string sha) => TakeOut(root, worktree, sha, shelve: false, null);

    /// <summary>
    /// Takes one of the branch's own commits out of it and puts what it changed onto the shelf: git's stash,
    /// for a commit. Putting the shelf back writes the change into the worktree, uncommitted, merging it
    /// into files that moved on since, so the work can come back on this branch later or be dropped there.
    /// </summary>
    public static TakeOutResult Stash(SgRoot root, string worktree, string sha, string? title = null) => TakeOut(root, worktree, sha, shelve: true, title);

    static TakeOutResult TakeOut(SgRoot root, string worktree, string sha, bool shelve, string? title)
    {
        using var operation = root.Lock();
        var git = root.Git;
        var full = git.ResolveCommit(worktree, sha) ?? throw new SgException("no such commit: " + sha);
        var r = Check(root, worktree, [full]);
        var subject = git.Subject(full);
        var under = git.ParentOf(full) ?? throw new SgException($"{Short(full)} has nothing under it, so there is no branch to take it out of.");

        // Everything above it, oldest first, put back onto the commit under it. In memory: a commit that
        // will not go without the one taken out stops this before a single file or ref has moved.
        var above = git.RevList(r.Worktree, full + "..HEAD");
        above.Reverse();
        var replay = ReplayOnto(git, under, above);
        if (replay.StoppedAt != null)
            throw new SgException($"{Short(replay.StoppedAt)} \"{git.Subject(replay.StoppedAt)}\" builds on what {Short(full)} changed, so it cannot stay without it"
                + (replay.Conflicted.Count > 0 ? ": " + string.Join(", ", replay.Conflicted.Take(5)) + (replay.Conflicted.Count > 5 ? ", ..." : "") : "")
                + ". Nothing was changed.\nTake that one out first, or revert " + Short(full) + " instead: a revert adds a commit and rewrites nothing.");

        var before = git.HeadSha(r.Worktree);
        var checkout = BaseCheckout(root, r.Branch).Name;
        string? shelf = null;
        if (shelve)
            shelf = Shelf.FromCommit(root, r.Worktree, r.Branch, full, under, string.IsNullOrWhiteSpace(title) ? subject : title).Id;
        var steps = new List<string>
        {
            (shelve ? "Shelved " : "Discarded ") + Short(full) + " \"" + subject + "\"",
            above.Count == 1 ? "1 commit above it replayed" : above.Count + " commits above it replayed",
        };
        if (shelf != null) steps.Add("Shelf: " + shelf);
        steps.Add("The branch as it was is this record's checkpoint.");
        var record = Operations.Checkpoint(root, shelve ? "Shelve commit" : "Discard commit", r.Branch, r.Worktree, checkout, before, steps);
        // The worktree is clean, Check made sure, so this only writes the files the commit had changed.
        git.ResetHard(r.Worktree, replay.Tip);
        root.Log.Info($"{(shelve ? "shelved" : "discarded")} {Short(full)} \"{subject}\" from {r.Branch}"
            + (above.Count > 0 ? $", {above.Count} commit(s) above it replayed" : "") + (shelf != null ? ", shelf " + shelf : ""));
        return new TakeOutResult(r.Branch, full, subject, replay.Tip, above.Count, shelf, record.Id);
    }

    /// <summary>
    /// Undoes a discard or a shelve while nothing has happened on the branch since: the branch goes back
    /// to the tip the record kept, and the shelf the commit went onto, if any, is dropped again. Once the
    /// branch has moved on, this refuses, and Activity can still make a branch of the tip as it was.
    /// </summary>
    public static void PutBack(SgRoot root, string worktree, TakeOutResult taken)
    {
        using var operation = root.Lock();
        var git = root.Git;
        worktree = git.Toplevel(worktree);
        var before = git.RefSha(Operations.Read(root, taken.Operation).Checkpoint)
                     ?? throw new SgException("the branch as it was is not kept any more, so it cannot be put back.");
        if (git.HeadBranch(worktree) != taken.Branch || git.HeadSha(worktree) != taken.Tip)
            throw new SgException($"{taken.Branch} has moved on since, so {Short(taken.Commit)} is not put back into it. Activity can still make a branch of it as it was.");
        if (Conflicts.HasPending(git, worktree))
            throw new SgException(Conflicts.Note(git, worktree) + ". " + Conflicts.Where);
        if (!git.IsClean(worktree))
            throw new SgException("the worktree has uncommitted changes: " + worktree + "\nCommit them or discard them first, then put the commit back.");
        git.ResetHard(worktree, before);
        if (taken.Shelf != null && git.RefSha(Shelf.RefPrefix + taken.Shelf) != null) Shelf.Drop(root, taken.Shelf);
        root.Log.Info($"put {Short(taken.Commit)} \"{taken.Subject}\" back into {taken.Branch}");
    }

    /// <summary>
    /// How a replay in memory came out: the last commit it made, and where it stopped when a commit would
    /// not merge, with the paths that would not. Nothing points at what it made until a caller says so.
    /// </summary>
    internal sealed record Replayed(string Tip, string? StoppedAt, List<string> Conflicted);

    /// <summary>
    /// Replays commits onto another one without a worktree, oldest first: each one's own change, merged
    /// three ways onto what the replay has made so far, under its own message and author. Nothing on disk
    /// moves and no ref changes, so a commit that does not fit is a refusal and never a stopped rebase.
    /// A commit that already sits where it would go is kept as it is. dropEmpty leaves out one whose
    /// change is all there already, the way a rebase does.
    /// </summary>
    internal static Replayed ReplayOnto(Git git, string onto, IEnumerable<string> oldestFirst, bool dropEmpty = false)
    {
        var tip = onto;
        foreach (var c in oldestFirst)
        {
            var under = git.ParentOf(c) ?? throw new SgException("a commit with nothing under it cannot be replayed: " + Short(c));
            if (under == tip) { tip = c; continue; }
            var m = git.MergeTree(under, tip, c);
            if (!m.Clean) return new Replayed(tip, c, m.Conflicted);
            if (dropEmpty && m.Tree == git.TreeOf(tip) && git.TreeOf(c) != git.TreeOf(under)) continue;
            tip = git.CommitTreeAs(m.Tree, tip, git.Body(c).TrimEnd() + "\n", git.AuthorOf(c));
        }
        return new Replayed(tip, null, []);
    }

    // ---- rebase ----

    public static RebaseResult Rebase(SgRoot root, string worktree, bool abortOnConflict = false, bool refreshShared = true)
    {
        using var operation = root.Lock();
        var git = root.Git;
        worktree = git.Toplevel(worktree);
        var branch = git.CurrentBranch(worktree);
        var co = BaseCheckout(root, branch);
        var snapRef = root.SnapshotRef(co);
        if (Conflicts.HasPending(git, worktree))
            throw new SgException(Conflicts.Note(git, worktree) + ". " + Conflicts.Where);
        if (!git.IsClean(worktree))
            throw new SgException("worktree has uncommitted changes: " + worktree
                + "\nCommit or shelve them first, then rebase. Shelved changes can be restored afterward.");

        var r = git.Rebase(worktree, snapRef);
        var res = new RebaseResult { Branch = branch, Checkout = co.Name, Output = (r.StdOut + r.StdErr).Trim() };
        if (r.Ok)
        {
            res.Ok = true;
            res.Ahead = git.CountCommits(snapRef, "refs/heads/" + branch);
            if (refreshShared) res.Refreshed = RefreshShared(root, co, worktree, branch);
            return res;
        }
        if (git.RebaseInProgress(worktree))
        {
            res.Conflict = true;
            if (abortOnConflict) git.RebaseAbort(worktree);
            return res;
        }
        r.EnsureOk();
        return res;
    }

    // ---- remove ----

    public static void Remove(SgRoot root, string branch, bool force)
    {
        using var _ = root.Lock();
        var git = root.Git;
        // A rebase detaches HEAD, so a worktree in the middle of one is found by the branch it is rebasing.
        // Missed, the branch went alone, or git refused it as checked out there.
        var wt = git.WorktreeList().FirstOrDefault(w => w.Branch == branch)
                 ?? git.WorktreeList().FirstOrDefault(w => !w.Bare && w.Branch == null && Directory.Exists(w.Path) && git.RebaseHeadName(w.Path) == branch);
        if (wt == null && git.RefSha("refs/heads/" + branch) == null) throw new SgException("no such branch: " + branch);
        if (wt != null)
        {
            if (Operations.Pending(root, wt.Path) != null) throw new SgException("An unfinished operation protects this worktree. Finish or dismiss it in Activity first.");
            if (Directory.Exists(wt.Path))
            {
                if (!force && git.StatusEntries(wt.Path, untracked: true).Count > 0)
                    throw new SgException("worktree has uncommitted changes or new files git does not track. Use --force to drop them: " + wt.Path);
                RemoveReparsePoints(wt.Path, 3);
                // Windows holds a folder open for anything running in it, and this step is the one that
                // fails. It used to fail as git's own sentence, which named a file and not the situation,
                // and it stopped before the branch went - so the next "sg branch <same name>" said only
                // "branch exists" and the two halves of one story never met.
                try { git.WorktreeRemove(wt.Path, force: true); }
                catch (SgException e)
                {
                    throw new SgException(
                        $"the worktree folder is still in use, so it was not removed: {wt.Path}. "
                        + "Close what is holding it - a terminal in that folder, an editor, a running build - and try again. "
                        + $"Nothing is lost: branch \"{branch}\" and its commits are still here. (git said: {e.Message})");
                }
            }
            else git.WorktreePrune();
        }
        if (git.RefSha("refs/heads/" + branch) != null) git.BranchDelete(branch);
        git.ConfigUnset($"branch.{branch}.sgBase");
        git.ConfigUnset($"branch.{branch}.sgShared");
        git.ConfigUnset($"branch.{branch}.{WorktreeFeature.Key}");
    }

    /// <summary>Junctions must go before git deletes the folder, so nothing follows them into the checkout.</summary>
    static void RemoveReparsePoints(string dir, int depth)
    {
        foreach (var d in Directory.EnumerateDirectories(dir))
        {
            if (PathUtil.IsReparsePoint(d)) { Directory.Delete(d); continue; }
            if (depth > 1 && Path.GetFileName(d) != ".git") RemoveReparsePoints(d, depth - 1);
        }
    }

    // ---- status ----

    public static StatusResult Status(SgRoot root, bool checkSvn)
    {
        var git = root.Git;
        using var reading = git.Reading();
        var res = new StatusResult { Root = root.RootPath };
        // Two git calls answer every ref and every branch base. Asking one ref at a time cost a process
        // each, and the overview asks again on every refresh and on every monitor tick. Neither waits on
        // the other, so they go out together.
        var (refs, (bases, shared, backedUp)) = Fan.Two(
            () => git.RefIndex("refs/heads/", SgRoot.SnapshotRefPrefix, Shelf.RefPrefix.TrimEnd('/'), Backup.PushedPrefix + "heads"),
            () => (git.BranchBases(), git.BranchConfig("sgShared"), git.BranchConfig("sgBackedUp")));
        res.BackupUrl = root.Config.Backup?.Url;
        var shelves = Shelf.From(refs);

        foreach (var co in root.Config.Checkouts)
        {
            var cs = new CheckoutStatus { Name = co.Name, Kind = co.Kind, Path = co.Path, Url = co.Url };
            cs.Shelves = shelves.Count(s => s.IsCheckout && s.Checkout.Equals(co.Name, StringComparison.OrdinalIgnoreCase));
            if (refs.TryGetValue(root.SnapshotRef(co), out var snap))
            {
                cs.Snapshot = snap.Sha;
                cs.SnapshotTaken = snap.Committed;
                var meta = SnapshotMeta.Parse(snap.Message);
                cs.Revision = meta.Revision;
                cs.Commit = meta.Commit;
                cs.Externals = meta.Externals.Select(kv => new ExternalInfo(kv.Key, kv.Value, "")).ToList();
            }
            if (checkSvn)
            {
                try { cs.LocalEdits = root.Vcs(co).Scan(root, co).LocalEdits.Count; }
                catch (SgException ex) { root.Log.Warn(ex.Message); }
            }
            res.Checkouts.Add(cs);
        }

        var coPaths = root.Config.Checkouts.Select(c => c.Path.TrimEnd('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<(WorktreeInfo Wt, string Branch, Replay Stopped, bool Missing)>();
        foreach (var w in git.WorktreeList())
        {
            if (w.Bare || coPaths.Contains(w.Path.TrimEnd('\\', '/'))) continue;
            var missing = !Directory.Exists(w.Path);
            var branch = w.Branch;
            // A rebase detaches HEAD, so the branch has to be read out of the folder git left behind.
            // An import does not - it commits onto the branch, and the branch stays checked out - so
            // what stopped here is a separate question from what the branch is called.
            var stopped = missing ? Replay.None : git.ReplayInProgress(w.Path);
            if (branch == null && !missing) branch = git.RebaseHeadName(w.Path);
            if (branch == null) continue;
            found.Add((w, branch, stopped, missing));
        }

        // git status walks the whole worktree, and a worktree here holds tens of thousands of files.
        // One worktree at a time made the overview wait for the sum of them. How far each branch is from
        // its base is counted meanwhile, one git call per base where it was one per worktree.
        var (worktrees, counts) = Fan.Two(
            () => Fan.Map(found, w => WorktreeStatusOf(git, refs, bases, shared, w)),
            () => CountFromBases(git, refs, bases, found.Select(f => f.Branch)));
        res.Worktrees.AddRange(Fan.Map(worktrees, ws => Counted(git, refs, backedUp, counts, ws)));
        var backupFailed = git.BranchConfig(Backup.FailedKey);
        var backupRemote = git.BranchConfig(Backup.RemoteKey);
        var features = WorktreeFeature.All(root);
        foreach (var ws in res.Worktrees)
        {
            ws.Feature = features.GetValueOrDefault(ws.Branch);
            ws.OperationPending = Operations.Pending(root, ws.Path) != null;
            ws.Shelves = shelves.Count(s => !s.IsCheckout && s.Branch.Equals(ws.Branch, StringComparison.OrdinalIgnoreCase));
            ws.BackupFailed = backupFailed.GetValueOrDefault(ws.Branch);
            ws.BackupRemote = backupRemote.GetValueOrDefault(ws.Branch);
            ws.BackupExcluded = Backup.IsExcluded(root.Config.Backup, ws.Branch);
        }
        return res;
    }

    static WorktreeStatus WorktreeStatusOf(Git git, Dictionary<string, RefInfo> refs, Dictionary<string, string> bases,
        Dictionary<string, string> shared, (WorktreeInfo Wt, string Branch, Replay Stopped, bool Missing) w)
    {
        var (info, branch, stopped, missing) = w;
        var ws = new WorktreeStatus { Branch = branch, Path = info.Path, Missing = missing, Stopped = stopped };
        ws.BackupFinalizing = !missing && stopped == Replay.None && Backup.ReplayName(git, info.Path) != null;
        var rebasing = ws.RebaseInProgress;
        if (shared.TryGetValue(branch, out var how)) ws.Shared = how;
        if (bases.TryGetValue(branch, out var baseName)) ws.Base = baseName;
        if (!missing)
        {
            var dirty = rebasing ? 0 : git.DirtyCount(info.Path);
            ws.Dirty = dirty > 0;
            ws.DirtyFiles = dirty;
            if (rebasing) ws.Conflicts = git.ConflictedFiles(info.Path).Count;
        }
        if (refs.TryGetValue("refs/heads/" + branch, out var head)) ws.Pending = Push.IsPending(head.Subject);
        return ws;
    }

    /// <summary>Each branch against the snapshot of its base, in one git call per snapshot.</summary>
    static Dictionary<string, (int Left, int Right)> CountFromBases(Git git, Dictionary<string, RefInfo> refs,
        Dictionary<string, string> bases, IEnumerable<string> branches)
    {
        var bySnapshot = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var branch in branches)
            if (bases.TryGetValue(branch, out var baseName) && refs.TryGetValue(SgRoot.SnapshotRefPrefix + baseName, out var snap)
                && refs.ContainsKey("refs/heads/" + branch))
                (bySnapshot.TryGetValue(snap.Sha, out var list) ? list : bySnapshot[snap.Sha] = []).Add("refs/heads/" + branch);
        var res = new Dictionary<string, (int Left, int Right)>(StringComparer.Ordinal);
        foreach (var counted in Fan.Map(bySnapshot.ToList(), kv => git.CountBothEach(kv.Key, kv.Value)))
            foreach (var (branchRef, both) in counted) res[branchRef] = both;
        return res;
    }

    /// <summary>How far a worktree's branch is from its base, and how much of it a backup has not got.</summary>
    static WorktreeStatus Counted(Git git, Dictionary<string, RefInfo> refs, Dictionary<string, string> backedUp,
        Dictionary<string, (int Left, int Right)> counts, WorktreeStatus ws)
    {
        var branchRef = "refs/heads/" + ws.Branch;
        var snapRef = SgRoot.SnapshotRefPrefix + ws.Base;
        if (ws.Base.Length == 0 || !refs.TryGetValue(branchRef, out var head) || !refs.ContainsKey(snapRef)) return ws;
        // A branch the batch had no answer for - a git older than 2.41 has no ahead-behind - is counted alone.
        var (behind, ahead) = counts.TryGetValue(branchRef, out var both) ? both : git.CountBoth(snapRef, branchRef);
        ws.Ahead = ahead;
        ws.Behind = behind;
        ws.NeedsRebase = ws.Behind > 0 && !ws.RebaseInProgress;
        // The tip is read with every ref. What a half push left can sit under later commits too.
        if (!ws.Pending && ws.Ahead > 1) ws.Pending = git.Subjects(snapRef + ".." + branchRef).Any(Push.IsPending);
        ws.BackedUp = Backup.BackedUpAt(backedUp.GetValueOrDefault(ws.Branch));
        ws.NotBackedUp = Backup.NotBackedUp(git, ws.Branch, head.Sha, ws.Ahead, refs.GetValueOrDefault(Backup.PushedRef("branch", ws.Branch)));
        return ws;
    }

    // ---- edits made directly in the checkout ----

    /// <summary>Every local change in the checkout and its externals, with the working copy each one belongs to.</summary>
    public static List<CheckoutChange> CheckoutChanges(SgRoot root, CheckoutConfig co) => root.Vcs(co).Changes(root, co);

    /// <summary>Only the number. The overview asks for it on every refresh, so it skips building and sorting the rows.</summary>
    public static int LocalEditCount(SgRoot root, CheckoutConfig co) => root.Vcs(co).LocalEditCount(root, co);

    public sealed class SvnCommitGroup
    {
        public string Wc = "";
        public List<string> Paths = new();
        public string State = "pending";
        public long? Revision;
        /// <summary>The commit a git checkout made. Empty for SVN.</summary>
        public string Commit = "";
        public string? Error;
        public string Label => new CommitId(Revision, Commit).Label;
    }

    public sealed class SvnCommitResult
    {
        public List<SvnCommitGroup> Groups = new();
        public bool AllCommitted => Groups.All(g => g.State == "committed");
        public SyncResult? Sync;
    }

    /// <summary>
    /// Commits chosen local changes straight to the server, one commit per working copy: svn commit, or a
    /// git commit on the server's branch and a push of it. Unversioned files get added first, missing
    /// files get deleted. A choice of a folder takes everything under it. Then a sync, so the snapshot
    /// has the new revisions.
    /// </summary>
    public static SvnCommitResult SvnCommit(SgRoot root, CheckoutConfig co, IEnumerable<string> chosen, string message)
    {
        var vcs = root.Vcs(co);
        var log = root.Log;
        message = Push.CleanMessage(message);
        if (message.Length < root.Config.MinMessageLength)
            throw new SgException($"message too short: {message.Length} chars, the minimum is {root.Config.MinMessageLength}");
        using var _ = root.Lock();

        var all = CheckoutChanges(root, co);
        var picked = chosen.Select(PathUtil.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = all.Where(c => picked.Any(p => PathUtil.IsUnder(c.Path, p))).ToList();
        if (selected.Count == 0) throw new SgException("nothing chosen");
        if (selected.Any(c => c.Item is "conflicted" or "obstructed"))
            throw new SgException("some chosen files are in conflict or obstructed. Solve that in the checkout first.");
        var blockers = vcs.WriteBlockers(root, co);
        if (blockers.Count > 0) throw new SgException(string.Join("\n", blockers));

        var result = new SvnCommitResult();
        var byWc = selected.GroupBy(c => c.Wc, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key.Length == 0 ? 0 : 1).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        // A git submodule goes before the repository that pins it, and that one commits the new pin.
        var pins = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var failed = false;
        foreach (var (wc, pinnedIn) in vcs.CommitOrder(root, co, byWc.Keys.ToList()))
        {
            var changes = byWc.GetValueOrDefault(wc) ?? new List<CheckoutChange>();
            var g = new SvnCommitGroup { Wc = wc, Paths = changes.Select(c => c.Path).ToList() };
            result.Groups.Add(g);
            var label = g.Wc.Length == 0 ? "root" : g.Wc;
            // What pins a submodule whose commit failed would pin the old one again: nothing to send.
            if (failed && changes.Count == 0)
            {
                g.State = "skipped";
                continue;
            }
            log.Info(changes.Count == 0 ? $"committing the new pin(s) in {label}" : $"committing {g.Paths.Count} change(s) in {label}");
            try
            {
                var id = vcs.CommitChanges(root, co, g.Wc, changes, message,
                    pins.GetValueOrDefault(wc) ?? new Dictionary<string, string>());
                g.Revision = id.Revision;
                g.Commit = id.Commit;
                g.State = "committed";
                if (pinnedIn != null)
                {
                    if (!pins.TryGetValue(pinnedIn, out var into)) pins[pinnedIn] = into = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    into[wc] = id.Commit;
                }
                log.Info($"  {label}: {g.Label}");
            }
            catch (SgException ex)
            {
                g.State = "failed";
                g.Error = ex.Message;
                failed = true;
                log.Warn($"  {label} failed: " + ex.Message);
            }
        }

        try { result.Sync = Sync(root, co); }
        catch (SgException ex) { log.Warn("sync after the commit failed: " + ex.Message); }
        return result;
    }

    /// <summary>Throws away chosen local changes. Versioned ones are reverted, unversioned ones are deleted when asked.</summary>
    public static void SvnRevert(SgRoot root, CheckoutConfig co, IEnumerable<string> chosen, bool deleteUnversioned)
    {
        var vcs = root.Vcs(co);
        using var _ = root.Lock();
        var all = CheckoutChanges(root, co);
        var picked = chosen.Select(PathUtil.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = all.Where(c => picked.Any(p => PathUtil.IsUnder(c.Path, p))).ToList();
        var versioned = selected.Where(c => c.Versioned).Select(c => c.Path).ToList();
        if (versioned.Count > 0)
        {
            // A revert that did not go through is a failure, not a note: a discard reported as done must be done.
            if (vcs.Revert(root, co, versioned) is { } said) throw new SgException("revert failed: " + said);
        }
        if (!deleteUnversioned) return;
        foreach (var p in selected.Where(c => !c.Versioned || c.Item == "added").Select(c => c.Path))
        {
            var abs = PathUtil.Join(co.Path, p);
            if (File.Exists(abs)) File.Delete(abs);
            else if (Directory.Exists(abs)) Directory.Delete(abs, true);
        }
    }

    // ---- conflicts ----
    //
    // Reading what stopped and moving it on live in Conflicts, because a rebase is not the only thing
    // that stops: an import replays a patch series and stops the same way. Both are finished there.

    /// <summary>
    /// A clone or copy worktree holds its shared folders as of the branch, and a rebase is the moment
    /// the code moves, so the folders move with it: each is mirrored from the checkout. A junction
    /// worktree needs nothing; it looks into the checkout already. One folder that cannot be
    /// refreshed is a warning, not a failed rebase: the branch is already on the new snapshot.
    /// </summary>
    internal static List<string> RefreshShared(SgRoot root, CheckoutConfig co, string worktree, string branch)
    {
        var how = root.Git.ConfigGet($"branch.{branch}.sgShared");
        if (how is not ("clone" or "copy")) return new List<string>();
        var done = new List<string>();
        foreach (var rel in co.Junctions)
        {
            var source = PathUtil.Join(co.Path, rel);
            var target = PathUtil.Join(worktree, rel);
            if (!Directory.Exists(source)) { root.Log.Warn("not in the checkout, left alone: " + rel); continue; }
            if (PathUtil.IsReparsePoint(target)) { root.Log.Warn("a junction, left alone: " + rel); continue; }
            try
            {
                var m = SharedFolders.Mirror(root.Log, rel, source, target, clone: how == "clone");
                root.Log.Info($"{rel}: {m}");
                done.Add(rel);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                root.Log.Warn($"could not refresh {rel}: {e.Message}");
            }
        }
        return done;
    }

    // ---- remote check ----

    /// <summary>Asks the server whether the root or any external moved past the snapshot.</summary>
    public static RemoteCheckResult RemoteCheck(SgRoot root, CheckoutConfig co, bool countCommits = true)
    {
        var git = root.Git;
        var sha = git.RefSha(root.SnapshotRef(co)) ?? throw new SgException("no snapshot for " + co.Name);
        return root.Vcs(co).RemoteCheck(root, co, SnapshotMeta.Parse(git.Body(sha)), countCommits);
    }

    // ---- helpers ----

    public static CheckoutConfig BaseCheckout(SgRoot root, string branch)
    {
        var name = root.Git.ConfigGet($"branch.{branch}.sgBase")
                   ?? throw new SgException($"branch {branch} has no sg base. Make branches with 'sg branch'.");
        return root.Checkout(name);
    }

    /// <summary>Which checkout a command means: the named one, the one around cwd, the base of the worktree around cwd, or the only one.</summary>
    public static CheckoutConfig ResolveCheckout(SgRoot root, string? name, string cwd)
    {
        if (name != null) return root.Checkout(name);
        var co = root.CheckoutContaining(cwd);
        if (co != null) return co;
        if (root.Git.HeadBranch(cwd) is { } branch)
        {
            var b = root.Git.ConfigGet($"branch.{branch}.sgBase");
            if (b != null) return root.Checkout(b);
        }
        if (root.Config.Checkouts.Count == 1) return root.Config.Checkouts[0];
        throw new SgException("which checkout? Give a name: " + string.Join(", ", root.Config.Checkouts.Select(c => c.Name)));
    }
}
