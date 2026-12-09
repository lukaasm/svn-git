using System.Globalization;

namespace Sg.Core;

public sealed class PushGroup
{
    /// <summary>Working copy, relative to the checkout. "" is the root.</summary>
    public string Wc = "";
    public string ReposRoot = "";
    /// <summary>pending, committed, failed, skipped</summary>
    public string State = "pending";
    public long? Revision;
    /// <summary>The commit a git checkout pushed. Empty for SVN.</summary>
    public string Commit = "";
    public string? Error;
    public List<string> Files = new();
    public List<DiffEntry> Entries = new();
    internal List<string> Targets = new();
    internal List<string> AddedDirs = new();
    /// <summary>The files WriteInto made where nothing was before. A rollback deletes these and no other.</summary>
    internal List<string> Created = new();
    /// <summary>
    /// The folder of the server this working copy is, as the repository's id and the path in it. Two
    /// working copies can be one folder, under two host names too. Empty when the server does not say.
    /// </summary>
    internal string ServerFolder = "";
    /// <summary>The working copy that pins what this one commits: a git submodule's parent. Null for SVN.</summary>
    internal string? PinnedIn;
    /// <summary>New commits of the submodules this one pins, by path, filled in as they are made.</summary>
    internal Dictionary<string, string> Pins = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the server calls what this group made: r266, or the short commit. Empty before it made one.</summary>
    public string Label => new CommitId(Revision, Commit).Label;
}

/// <summary>
/// One pre-check, as the Push window shows it. Detail names the offending paths. Id says which check
/// this is, so a caller can offer the thing that clears it without matching on the display name.
/// </summary>
public sealed record PushCheck(string Id, string Name, bool Ok, string Detail)
{
    /// <summary>
    /// The paths this check is unhappy about. Detail is written for a reader and cuts the list off at
    /// three; a window that offers to clear the check needs all of them, exactly as they are.
    /// </summary>
    public List<string> Paths { get; init; } = new();
}

/// <summary>The checks push runs, by id. These are what a caller keys an offered fix off.</summary>
public static class PushChecks
{
    public const string Clean = "clean";
    public const string Rebasing = "rebasing";
    public const string Empty = "empty";
    public const string Types = "types";
    public const string Paths = "paths";
    public const string Collisions = "collisions";
    public const string Checkout = "checkout";
    public const string Alone = "alone";
}

public sealed class PushPreview
{
    public string Branch = "";
    public string Checkout = "";
    public string Worktree = "";
    public string Base = "";

    /// <summary>The last commit this push would send. The branch tip for a whole push, an earlier one for a partial.</summary>
    public string Tip = "";

    /// <summary>Where the branch actually is. The same as Tip unless only part of the branch is going.</summary>
    public string BranchTip = "";

    public bool Dirty;
    public bool NeedsRebase;

    /// <summary>Every commit on the branch, newest first, whether it is going now or staying.</summary>
    public List<LogEntry> Commits = new();

    /// <summary>How many of them go now, counting up from the snapshot. The rest stay on the branch.</summary>
    public int Sending;

    /// <summary>
    /// The one commit going on its own, cherry picked onto the snapshot, when the push was scoped to one.
    /// Empty for a push of the oldest few or of the whole branch. Tip is then the commit that carries it
    /// on the snapshot, and Base the snapshot, so what is shown is exactly what the server gets.
    /// </summary>
    public string Picked = "";

    /// <summary>Only part of the branch is going, so a commit will be left holding the rest.</summary>
    public bool Partial => Sending < Commits.Count;
    public List<PushGroup> Groups = new();
    public string DefaultMessage = "";
    public List<string> Problems = new();
    /// <summary>The checks push runs before it writes anything, answered up front.</summary>
    public List<PushCheck> Checks = new();
    public bool Ready => Checks.All(c => c.Ok);
    public IEnumerable<DiffEntry> Entries => Groups.SelectMany(g => g.Entries);
}

/// <summary>
/// One contiguous run of branch commits and the message it goes to SVN under. Through is the commit
/// that ends the run; the batches are applied oldest first, because SVN history is a line. MessageFor
/// gives a working copy a message of its own in this batch alone, keyed like Push.Run's messageFor.
/// </summary>
public sealed record PushBatch(string Through, string Message, IReadOnlyDictionary<string, string>? MessageFor = null);

/// <summary>
/// One branch commit sent as SVN revisions of its own, in a push that sends each commit separately.
/// Index counts up from the snapshot, 0 for the oldest. Sha is the commit as the window saw it: the
/// push's rebase renames it, so it is found again by Index and checked by author, date and message.
/// MessageFor gives a working copy of this commit a message of its own.
/// </summary>
public sealed record PushEach(int Index, string Sha, string Message, IReadOnlyDictionary<string, string>? MessageFor = null);

/// <summary>
/// One branch commit as a push of each commit separately offers it: its own message, and the working
/// copies its change lands in, the root first. Index counts up from the snapshot, 0 for the oldest.
/// </summary>
public sealed record PushCommit(int Index, string Sha, string Subject, string Message, IReadOnlyList<string> Wcs);

/// <summary>What a push does once it has the change in the checkout.</summary>
public enum PushFinish
{
    /// <summary>Commit it, one SVN commit per working copy, and put the branch back on the new snapshot.</summary>
    Commit,

    /// <summary>
    /// Stop there. The change sits in the checkout as local changes, to read, edit, or commit by hand
    /// with the changes window or with TortoiseSVN. Nothing reaches the server and the branch does not
    /// move, so the same push can be made again once those changes are dealt with.
    /// </summary>
    LeaveInCheckout,
}

/// <summary>
/// How much of the branch a push sends. The whole of it, or the oldest N commits, leaving the rest on
/// the branch for the next push. It counts rather than naming a commit on purpose: a push rebases the
/// branch onto a fresh snapshot before it sends anything, and that gives every commit a new sha. A
/// count says the same thing before and after, as long as the rebase is clean, which a push demands.
///
/// Or one commit from anywhere on the branch, on its own: a cherry pick onto the server. That one is
/// named, because a count cannot pick a commit out of the middle, and it is found again after the
/// rebase by what a rebase keeps: its author, its author date and its message.
/// </summary>
public readonly record struct PushScope(int? FirstCommits, string? Picked = null)
{
    /// <summary>Everything between the snapshot and the branch tip. What a push has always sent.</summary>
    public static PushScope Whole => new((int?)null);

    /// <summary>The oldest n commits of the branch, counting up from the snapshot.</summary>
    public static PushScope First(int n) => new(n);

    /// <summary>One of the branch's own commits on its own. The commits under and over it stay on the branch.</summary>
    public static PushScope Only(string commit) => new(null, commit);

    public bool Partial => FirstCommits.HasValue || Picked != null;
}

/// <summary>What one batch did: one SVN commit per working copy it touched.</summary>
public sealed class PushBatchResult
{
    public string Message = "";
    /// <summary>The commit this batch starts after, and the one it ends at.</summary>
    public string From = "";
    public string To = "";
    public List<PushGroup> Groups = new();
    /// <summary>False for a batch that was never tried, because an earlier one stopped the push.</summary>
    public bool Attempted;
    public bool AllCommitted => Attempted && Groups.All(g => g.State == "committed");
}

public sealed class PushResult
{
    public string Branch = "";
    public string Checkout = "";
    public string Message = "";
    public List<PushBatchResult> Batches = new();
    /// <summary>Every working copy commit of every batch, in the order they were made.</summary>
    public List<PushGroup> Groups => Batches.SelectMany(b => b.Groups).ToList();
    public bool AllCommitted;

    /// <summary>
    /// Everything that was asked for went, and the rest of the branch stays on it on purpose: a push of
    /// the oldest few commits, or of one on its own. Not a failure, though not the whole branch either.
    /// </summary>
    public bool OnPurpose;

    /// <summary>The change was written into the checkout and left there. Nothing reached the server.</summary>
    public bool AppliedOnly;

    public string BranchState = "";
    public long Revision;
    /// <summary>The server commit the new snapshot holds, for a git checkout. Empty for SVN.</summary>
    public string Commit = "";
    public string Label => Rev.Label(Revision, Commit);
    public List<string> Warnings = new();
}

/// <summary>
/// Push = sync, rebase, copy only the changed files into the checkout, one svn commit per working copy.
/// Not atomic across repositories. A failure stops the loop. What got in stays in. The rest stays on the branch.
/// </summary>
public static class Push
{
    public static PushResult Run(SgRoot root, string worktree, string? message, bool interactive, Func<string, string?>? editMessage = null,
        IReadOnlyDictionary<string, string>? messageFor = null, PushScope scope = default, PushFinish finish = PushFinish.Commit,
        IReadOnlyList<PushEach>? each = null) =>
        Run(root, worktree, null, message, interactive, editMessage, messageFor, scope, finish, each);

    /// <summary>
    /// Sends the branch to SVN. With no batches that is one SVN commit per working copy for the whole
    /// branch, as it always was. With batches it is that once per batch, oldest first, each under its
    /// own message: six commits can go out as three and three. A batch that ends before the branch tip
    /// leaves the rest on the branch, which is how a partial push is asked for on purpose.
    /// messageFor gives a working copy a message of its own, keyed by its path relative to the
    /// checkout with "" for the root; every other working copy commits under the batch message.
    /// each sends every commit it names as revisions of its own, oldest first: one batch per commit,
    /// found again after the rebase by its place on the branch. It names the oldest commits in order,
    /// and a scope or batches beside it are refused.
    /// </summary>
    public static PushResult Run(SgRoot root, string worktree, IReadOnlyList<PushBatch>? batches, string? message,
        bool interactive, Func<string, string?>? editMessage = null, IReadOnlyDictionary<string, string>? messageFor = null,
        PushScope scope = default, PushFinish finish = PushFinish.Commit, IReadOnlyList<PushEach>? each = null)
    {
        var git = root.Git;
        var log = root.Log;
        worktree = git.Toplevel(worktree);
        var branch = git.CurrentBranch(worktree);
        var co = Ops.BaseCheckout(root, branch);
        var vcs = root.Vcs(co);
        var server = vcs.ServerName;
        var snapRef = root.SnapshotRef(co);

        if (!interactive && !root.Config.AllowAgentPush)
            throw new SgException("sg push is for humans. Run it in an interactive terminal or from the GUI. Set allowAgentPush in .sg/sg.json to change that.");
        if (git.RebaseInProgress(worktree)) throw new SgException(Conflicts.Note(git, worktree) + ". " + Conflicts.Where);
        // Push sends the commits between the snapshot and the branch tip, and puts the branch back on the
        // new snapshot when it is done. Uncommitted work is not in those commits, so it would never reach
        // SVN, and the reset at the end would drop it. Say both, or the refusal reads as arbitrary.
        if (!git.IsClean(worktree))
            throw new SgException("worktree has uncommitted changes: " + worktree
                + $"\nPush sends commits, so these would not reach {server}, and the reset it ends with would drop them."
                + "\nCommit them on the branch first, or discard them, then push again.");
        // A message of a working copy's own is checked here, before anything is written: a refusal
        // after the sync and the rebase would come with the checkout already moved.
        var own = OwnMessages(root, messageFor, "");
        foreach (var b in batches ?? []) if (b.MessageFor != null) OwnMessages(root, b.MessageFor, "");
        // Each commit on its own is named before the rebase, by place and by what a rebase keeps, and
        // every message it carries is checked now for the same reason as the ones above.
        List<CommitIdentity>? eachWho = null;
        if (each is { Count: > 0 })
        {
            if (batches is { Count: > 0 } || scope.Partial)
                throw new SgException("a push of each commit separately names its commits itself: give no batches and no scope beside it");
            var mine = OwnCommits(git, worktree, snapRef);
            eachWho = [];
            for (var i = 0; i < each.Count; i++)
            {
                var e = each[i];
                if (e.Index != i || i >= mine.Count)
                    throw new SgException("a push of each commit separately names the oldest commits of the branch in order. Review the push again.");
                if (git.ResolveCommit(worktree, e.Sha) is not { } sha || !sha.Equals(mine[i], StringComparison.OrdinalIgnoreCase))
                    throw new SgException($"the branch changed since the push was reviewed: commit {i + 1} is no longer {Short(e.Sha)}. Nothing was sent. Review the push again.");
                CheckMessage(root, CleanMessage(e.Message), i + 1, each.Count);
                if (e.MessageFor != null) OwnMessages(root, e.MessageFor, $"commit {i + 1}: ");
                eachWho.Add(git.IdentityOf(sha));
            }
        }
        // A commit picked to go on its own is named before the rebase, and found again after it by what
        // a rebase keeps, since the rebase gives it a new sha.
        (CommitIdentity Who, int At)? picking = null;
        if (scope.Picked != null)
        {
            if (batches is { Count: > 0 }) throw new SgException("a push of one commit on its own goes as one batch");
            var mine = OwnCommits(git, worktree, snapRef);
            var sha = PickedCommit(git, worktree, mine, scope.Picked);
            picking = (git.IdentityOf(sha), mine.IndexOf(sha));
        }
        using var _ = root.Lock();

        // 1. Fresh base, branch on top of it.
        Ops.Sync(root, co);
        var rb = Ops.Rebase(root, worktree, abortOnConflict: true);
        if (rb.Conflict)
            throw new SgException("the branch does not rebase cleanly on the new snapshot. Run 'sg rebase', then 'sg resolve auto --all' to have the resolver settle it"
                                  + " or 'sg resolve' to pick a version per file, then push again.\n" + rb.Output);
        var tip = git.HeadSha(worktree);
        var snapSha = git.RefSha(snapRef) ?? throw new SgException("no snapshot for " + co.Name);
        // Each commit again after the rebase renamed it: the same place on the branch, and the same
        // author, date and message there. A rebase that dropped a commit, because the server already had
        // its change, moves every place above it, so that is refused rather than sent under the wrong text.
        if (each is { Count: > 0 } && eachWho != null)
        {
            var now = OwnCommits(git, worktree, snapRef);
            var moved = Enumerable.Range(0, each.Count).Where(i => i >= now.Count
                || git.IdentityOf(now[i]) is var who && !(SameAuthor(who.Author, eachWho[i].Author) && who.Body.TrimEnd() == eachWho[i].Body.TrimEnd())).ToList();
            if (moved.Count > 0)
                throw new SgException($"the rebase onto the new snapshot changed the branch's commits from commit {moved[0] + 1} on: the server already had part of them. "
                                      + "The checkout is synced and nothing was sent. Review the push again.");
            batches = each.Select(e => new PushBatch(now[e.Index], e.Message, e.MessageFor)).ToList();
        }
        var whole = git.DiffNameStatus(worktree, snapRef, tip);
        if (whole.Count == 0) throw new SgException("nothing to push: the branch equals " + snapRef);

        // The picked commit, cherry picked onto the snapshot in memory. What goes to the server is that
        // commit's own change and nothing the commits under it wrote; one that needs them is refused here,
        // before anything is written.
        string? picked = null, alone = null;
        if (picking is { } p)
        {
            var mine = OwnCommits(git, worktree, snapRef);
            picked = Refind(git, mine, p.Who, p.At);
            var (tree, conflicted) = Alone(git, snapSha, picked);
            if (tree == null)
                throw new SgException($"{Short(picked)} \"{git.Subject(picked)}\" does not go to {server} without the commits under it: it changes what they wrote in "
                                      + string.Join(", ", conflicted.Take(5)) + (conflicted.Count > 5 ? ", ..." : "")
                                      + ". Nothing was sent. Push it together with them, or push those first.");
            alone = git.CommitTree(tree, snapSha, git.Body(picked).TrimEnd() + "\n");
        }

        // 2. Refusals, over the whole push rather than per batch. A path this tool must not write is a
        // reason to send nothing at all, not a reason to stop after the second of five SVN commits.
        // "The whole push" is what is actually going: a commit further up a branch that is only partly
        // being sent has no say in whether the part below it can go.
        var lastSent = alone ?? LastSent(git, worktree, snapRef, tip, batches, scope);
        var going = lastSent == tip ? whole : git.DiffNameStatus(worktree, snapRef, lastSent);
        if (going.Count == 0) throw new SgException("nothing to push: the commits picked change no files");
        var scan = vcs.Scan(root, co);
        var bad = Refusals(going, co, scan.LocalEdits);
        bad.AddRange(vcs.WriteBlockers(root, co));
        var wcs = WorkingCopies(scan.Externals);
        var files = ServerFiles.Of(root, co, vcs, GroupsFor(going, wcs, co));
        bad.AddRange(files.TwoContents(lastSent));
        if (bad.Count > 0) throw new SgException("push refused:\n  " + string.Join("\n  ", bad));

        // 3. Or stop before the server: write the change into the checkout and leave it there. No
        // message is asked for, because nothing is being committed, and the branch does not move,
        // because nothing has left the machine.
        if (finish == PushFinish.LeaveInCheckout)
            return LeaveInCheckout(root, co, vcs, log, branch, lastSent, going, wcs);

        // 3. The plan: what goes out, in how many pieces, under which messages.
        var plan = ResolveBatches(root, git, worktree, snapRef, tip, batches, message, interactive, editMessage, scope, alone);

        var result = new PushResult { Branch = branch, Checkout = co.Name, Message = plan[0].Message };

        // From here on the tool writes to SVN, and stopping half way through a four repository
        // commit leaves the checkout in a state nothing can reason about. Cancelling is honoured
        // up to this line, in sync and rebase, which are safe to run again. Past it, the sequence
        // finishes and reports, including the rollback of a group that fails.
        using var uncancellable = Cancellation.Use(CancellationToken.None);

        // 4. Each batch in turn: its own diff, its own groups, its own commits. The first starts at the
        // snapshot's commit and not at its name: the sync at the end moves the name, and what came in
        // with it would then read as work of this branch.
        var from = snapSha;
        var failed = false;
        for (var i = 0; i < plan.Count; i++)
        {
            var b = plan[i];
            var br = new PushBatchResult { Message = b.Message, From = from, To = b.Through };
            result.Batches.Add(br);
            if (failed) continue;   // an earlier batch failed; this one was never tried

            var entries = git.DiffNameStatus(worktree, from, b.Through);
            if (entries.Count == 0)
            {
                // A run of commits that cancel out, or a merge of nothing. Say so and move on.
                br.Attempted = true;
                log.Info($"batch {i + 1}: no file changes, nothing sent");
                from = b.Through;
                continue;
            }

            br.Groups = InCommitOrder(root, co, vcs, GroupsFor(entries, wcs, co));
            vcs.FillRepositories(root, co, br.Groups);
            br.Attempted = true;
            if (plan.Count > 1) log.Info($"batch {i + 1} of {plan.Count}: {entries.Count} change(s) in {br.Groups.Count} working cop" + (br.Groups.Count == 1 ? "y" : "ies"));

            foreach (var g in br.Groups)
            {
                var label = g.Wc.Length == 0 ? "root" : g.Wc;
                if (files.TakeOutSent(g, b.Through) is { } other)
                {
                    var through = other.Wc.Length == 0 ? "root" : other.Wc;
                    if (g.Entries.Count == 0)
                    {
                        g.Revision = other.Revision;
                        g.State = "committed";
                        log.Info($"nothing to commit in {label}: {through} sent the same server folder as {g.Label}");
                        continue;
                    }
                    log.Info($"some of {label} went with {through}, which is the same server folder");
                }
                var ownHere = b.MessageFor ?? own;
                log.Info((g.Entries.Count == 0 ? $"committing the new pin(s) in {label}" : $"committing {g.Entries.Count} change(s) in {label}")
                         + $" ({g.ReposRoot})" + (ownHere.ContainsKey(g.Wc) ? ", under its own message" : ""));
                try
                {
                    Operations.Receipt(root, server + " publication started", "", ["Branch: " + branch, "Working copy: " + g.Wc, "Outcome unknown until a revision receipt follows. Do not retry based solely on this record."], required: true);
                    vcs.WriteInto(root, co, g, b.Through);
                    var made = vcs.CommitWritten(root, co, g, ownHere.TryGetValue(g.Wc, out var mine) ? mine : b.Message);
                    g.Revision = made.Revision;
                    g.Commit = made.Commit;
                    g.State = "committed";
                    files.Sent(g, b.Through);
                    if (g.PinnedIn != null && br.Groups.FirstOrDefault(x => x.Wc.Equals(g.PinnedIn, StringComparison.OrdinalIgnoreCase)) is { } around)
                        around.Pins[g.Wc] = made.Commit;
                    Operations.Receipt(root, server + " revision published", "", ["Branch: " + branch, "Working copy: " + g.Wc, "Repository: " + g.ReposRoot, "Revision: " + g.Label]);
                    log.Info($"  {label}: {g.Label}");
                }
                catch (Exception ex) when (ex is SgException or IOException or UnauthorizedAccessException)
                {
                    g.State = "failed";
                    g.Error = ex.Message;
                    log.Warn($"  {label} failed: " + ex.Message);
                    // Put this working copy back to where this batch started, not to the snapshot:
                    // an earlier batch may already be in SVN and on disk.
                    vcs.Rollback(root, co, g, from, result.Warnings);
                    foreach (var rest in br.Groups.Where(x => x.State == "pending")) rest.State = "skipped";
                    failed = true;
                    break;
                }
            }
            if (!failed) from = b.Through;
        }

        // 5. New snapshot, then put the branch where it belongs.
        var sync = Ops.Sync(root, co);
        result.Revision = sync.Revision;
        result.Commit = sync.Commit;

        // Everything from here on did not reach SVN: the batch that failed, or the tail of a push that
        // was asked to stop early. Both are the same shape, and both are rebuilt onto the new snapshot.
        // Never by writing the branch's files over it: it can hold what somebody else committed meanwhile.
        var sentAll = picked == null && !failed && git.ResolveCommit(worktree, plan[^1].Through) == tip;
        if (picked != null)
        {
            // Every commit of the branch stays but the one that went, and stays the commit it was. When
            // only part of it went, it stays too: replayed onto a snapshot that has that part, it keeps
            // what has not gone yet.
            var went = !failed;
            var rest = git.RevList(worktree, snapSha + ".." + tip).AsEnumerable().Reverse().Where(c => !went || c != picked).ToList();
            if (rest.Count == 0)
            {
                result.AllCommitted = true;
                if (MoveBranch(git, worktree, snapRef, result)) result.BranchState = "reset to " + snapRef;
            }
            else if (Ops.ReplayOnto(git, sync.Sha, rest, dropEmpty: true) is { StoppedAt: null } replay)
            {
                if (MoveBranch(git, worktree, replay.Tip, result))
                {
                    var left = git.CountCommits(snapRef, "refs/heads/" + branch);
                    result.BranchState = (went ? "sent " + Short(picked) + " on its own; " : "")
                                         + (left == 1 ? "1 commit still on the branch" : $"{left} commits still on the branch");
                }
            }
            else
            {
                // What went is in the snapshot, so a rebase leaves it out and stops where the rest does not fit.
                ReplayRest(git, worktree, branch, sync.Sha, snapSha, result);
            }
        }
        else if (sentAll)
        {
            result.AllCommitted = true;
            if (MoveBranch(git, worktree, snapRef, result)) result.BranchState = "reset to " + snapRef;
        }
        else
        {
            var (onto, sent) = failed
                ? AfterFailure(git, sync.Sha, result.Batches.First(b => b.Attempted && !b.AllCommitted))
                : (sync.Sha, plan[^1].Through);
            ReplayRest(git, worktree, branch, onto, sent, result, pending: onto != sync.Sha);
        }
        // A push that stopped where it was asked to stop sent all it was asked for. Only a failure is not that.
        result.OnPurpose = !result.AllCommitted && !failed;
        Operations.Receipt(root, "Push to " + server, worktree, result.Batches.SelectMany(x => x.Groups).Select(g => g.Wc + ": " + g.State + (g.Label.Length == 0 ? "" : " " + g.Label)).Append(result.BranchState));
        return result;
    }

    /// <summary>
    /// Writes the change into the checkout and stops. What lands is the same bytes a push would have
    /// committed, sitting as local changes: read them in the changes window, edit them, commit them
    /// there or with TortoiseSVN, or revert them and it is as if this never ran.
    ///
    /// The branch is left exactly where it was. Until those changes are committed or reverted, a real
    /// push refuses to touch the same files, which is the rule that stops the two ways of sending the
    /// same work from writing over each other.
    /// </summary>
    static PushResult LeaveInCheckout(SgRoot root, CheckoutConfig co, ICheckoutVcs vcs, ILog log,
        string branch, string tip, List<DiffEntry> entries, List<string> wcs)
    {
        var result = new PushResult { Branch = branch, Checkout = co.Name, AppliedOnly = true };
        var groups = GroupsFor(entries, wcs, co);
        vcs.FillRepositories(root, co, groups);
        result.Batches.Add(new PushBatchResult { From = "", To = tip, Groups = groups, Attempted = true });

        // Past here files are being written. Cancelling half way would leave the checkout in a state
        // nothing can reason about, the same as it would for a commit.
        using var uncancellable = Cancellation.Use(CancellationToken.None);
        var done = new List<PushGroup>();
        foreach (var g in groups)
        {
            var label = g.Wc.Length == 0 ? "root" : g.Wc;
            log.Info($"writing {g.Entries.Count} change(s) into {label}, without committing");
            try
            {
                vcs.WriteInto(root, co, g, tip);
                g.State = "applied";
                done.Add(g);
            }
            catch (Exception ex) when (ex is SgException or IOException or UnauthorizedAccessException)
            {
                g.State = "failed";
                g.Error = ex.Message;
                log.Warn($"  {label} failed: " + ex.Message);
                // Nothing was committed, so everything already written goes back: a half applied
                // checkout is worse than one that was never touched.
                foreach (var back in done) vcs.Rollback(root, co, back, tip, result.Warnings);
                vcs.Rollback(root, co, g, tip, result.Warnings);
                foreach (var rest in groups.Where(x => x.State == "pending")) rest.State = "skipped";
                result.BranchState = "nothing was applied";
                return result;
            }
        }

        var files = groups.Sum(g => g.Entries.Count);
        result.BranchState = $"{branch} is unchanged; {files} file(s) are waiting in the checkout";
        log.Info("nothing was committed. The changes are in " + co.Path + ", to read and commit there.");
        return result;
    }

    /// <summary>
    /// A push that stopped where it was asked to stop leaves proper commits behind, so they stay proper
    /// commits: replayed one for one onto the new snapshot. That is what makes "send the first two" a
    /// thing you can do again tomorrow for the next two, instead of a thing that flattens the rest into
    /// one blob. Their changes are already in the snapshot up to what went, so the replay is normally
    /// empty of conflict. Where somebody else's change is in the way it stops the way any rebase does.
    /// </summary>
    /// <summary>
    /// Puts the branch on what the push left. A push takes minutes, and a file saved in the worktree
    /// meanwhile must not be thrown away: when one is in the way the branch stays where it was.
    /// </summary>
    static bool MoveBranch(Git git, string worktree, string target, PushResult result)
    {
        if (git.ResetKeep(worktree, target)) return true;
        result.Warnings.Add("files in the worktree changed while the push ran. The branch was left where it was, so nothing was lost. Commit or shelve those edits, then run sg rebase.");
        result.BranchState = "left as it was: the worktree has edits made during the push";
        return false;
    }

    static void ReplayRest(Git git, string worktree, string branch, string onto, string sent, PushResult result, bool pending = false)
    {
        var replay = git.RebaseOnto(worktree, onto, sent, branch);
        if (replay.Ok)
        {
            var left = git.CountCommits(onto, "refs/heads/" + branch);
            var commits = left == 1 ? "1 commit" : $"{left} commits";
            result.BranchState = !pending ? commits + " still on the branch"
                : "pending commit " + onto[..10] + " holds what did not go" + (left == 0 ? "" : ", " + commits + " above it");
            return;
        }
        if (!git.RebaseInProgress(worktree)) replay.EnsureOk();
        result.Warnings.Add("the commits that were not pushed do not replay onto the new snapshot cleanly: " + Conflicts.Note(git, worktree) + ". " + Conflicts.Where);
        result.BranchState = "the commits still on the branch wait for their conflicts to be settled";
    }

    /// <summary>
    /// What the rest of a branch goes onto after a push that failed, and the last commit that is not part
    /// of the rest. A batch that went in part leaves one pending commit with what of it did not go: its
    /// change merged onto the new snapshot, which has the other part already and whatever anybody else
    /// committed. A batch that sent nothing is part of the rest.
    /// </summary>
    static (string Onto, string Sent) AfterFailure(Git git, string newSnap, PushBatchResult stopped)
    {
        if (stopped.Groups.All(g => g.State != "committed")) return (newSnap, stopped.From);
        var m = git.MergeTree(stopped.From, newSnap, stopped.To);
        if (!m.Clean) return (newSnap, stopped.From);
        if (m.Tree == git.TreeOf(newSnap)) return (newSnap, stopped.To);
        var left = string.Join(", ", stopped.Groups.Where(g => g.State != "committed").Select(g => g.Wc.Length == 0 ? "root" : g.Wc));
        return (git.CommitTree(m.Tree, newSnap, NotPushed + ": " + left + "\n\n" + stopped.Message + "\n"), stopped.To);
    }

    /// <summary>The first words of the commit a push that failed half way leaves behind.</summary>
    const string NotPushed = "not pushed yet";

    /// <summary>Whether a commit is what a push that failed half way left behind.</summary>
    internal static bool IsPending(string subject) => subject.StartsWith(NotPushed, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The server files of a push whose working copies overlap. One folder of a server can be in a
    /// checkout twice, through two externals, and a branch changes both places alike. That is one change
    /// to the server: the first working copy sends it, and for the second one the file is out of date
    /// from then on, with the same content. It gets that with the update the push ends with.
    /// </summary>
    sealed class ServerFiles
    {
        readonly Git _git;
        readonly List<PushGroup> _overlapping;
        readonly Dictionary<string, (string? Blob, PushGroup By)> _sent = new(StringComparer.Ordinal);

        ServerFiles(Git git, List<PushGroup> overlapping)
        {
            _git = git;
            _overlapping = overlapping;
        }

        /// <summary>groups are all the working copies a push writes, whatever batch they are in.</summary>
        public static ServerFiles Of(SgRoot root, CheckoutConfig co, ICheckoutVcs vcs, List<PushGroup> groups)
        {
            if (groups.Count > 1) vcs.FillRepositories(root, co, groups);
            return new ServerFiles(root.Git, groups.Where(g => g.ServerFolder.Length > 0 && groups.Any(o => o != g && o.ServerFolder.Length > 0
                && (PathUtil.IsUnder(o.ServerFolder, g.ServerFolder) || PathUtil.IsUnder(g.ServerFolder, o.ServerFolder)))).ToList());
        }

        /// <summary>The files that are one file on the server and that the branch leaves with two contents.</summary>
        public IEnumerable<string> TwoContents(string tip)
        {
            var seen = new Dictionary<string, Left>(StringComparer.Ordinal);
            foreach (var f in _overlapping.SelectMany(g => Leaves(g, tip).Values.SelectMany(f => f)))
                if (!seen.TryAdd(f.File, f) && seen[f.File].Blob != f.Blob)
                    yield return $"{seen[f.File].Path} and {f.Path} (one file on the server, and the branch gives it two contents)";
        }

        /// <summary>
        /// Takes out of a group the changes an earlier one put on the server, and says which one it was.
        /// Null when the group is sent as it is.
        /// </summary>
        public PushGroup? TakeOutSent(PushGroup g, string tip)
        {
            if (!Overlaps(g) || _sent.Count == 0) return null;
            PushGroup? by = null;
            foreach (var (e, left) in Leaves(g, tip))
            {
                if (!left.All(f => _sent.TryGetValue(f.File, out var s) && s.Blob == f.Blob)) continue;
                by = _sent[left[0].File].By;
                g.Entries.Remove(e);
            }
            return by;
        }

        /// <summary>A group is on the server now.</summary>
        public void Sent(PushGroup g, string tip)
        {
            if (!Overlaps(g)) return;
            foreach (var f in Leaves(g, tip).Values.SelectMany(f => f)) _sent[f.File] = (f.Blob, g);
        }

        bool Overlaps(PushGroup g) => _overlapping.Any(o => o.Wc.Equals(g.Wc, StringComparison.OrdinalIgnoreCase));

        /// <summary>A file as a change leaves it: its place on the server, its content there, or null when it goes away, and its path in the checkout.</summary>
        sealed record Left(string File, string? Blob, string Path);

        /// <summary>What each change of a group leaves on the server.</summary>
        Dictionary<DiffEntry, List<Left>> Leaves(PushGroup g, string tip)
        {
            string File(string path) => g.ServerFolder + "/" + (g.Wc.Length == 0 ? path : path[(g.Wc.Length + 1)..]);
            var written = g.Entries.Where(e => e.Status != 'D').Select(e => e.Path).ToList();
            var blobs = written.Count == 0 ? [] : _git.LsTree(tip, written).Where(e => e.Type == "blob")
                .ToDictionary(e => e.Path, e => e.Sha, StringComparer.Ordinal);
            return g.Entries.ToDictionary(e => e, e =>
            {
                var left = new List<Left> { new(File(e.Path), e.Status == 'D' ? null : blobs.GetValueOrDefault(e.Path), e.Path) };
                if (e is { Status: 'R', OldPath: { } old }) left.Add(new(File(old), null, old));
                return left;
            });
        }
    }

    /// <summary>
    /// The last commit this push will send, worked out before any message is asked for so the refusals
    /// can be scoped to it. Counted from the snapshot up, on the branch as it stands right now.
    /// </summary>
    static string LastSent(Git git, string worktree, string snapRef, string tip, IReadOnlyList<PushBatch>? batches, PushScope scope)
    {
        if (batches is { Count: > 0 })
            return git.ResolveCommit(worktree, batches[^1].Through)
                   ?? throw new SgException("no such commit: " + batches[^1].Through);
        var own = git.RevList(worktree, snapRef + ".." + tip);
        var sending = Sending(scope, own.Count);
        return sending >= own.Count ? tip : own[own.Count - sending];
    }

    /// <summary>
    /// How many commits a scope asks for, clamped to what the branch has. Asking for more than there is
    /// means the whole branch, which is the same answer as asking for all of it.
    /// </summary>
    static int Sending(PushScope scope, int onBranch)
    {
        if (scope.Picked != null) return Math.Min(1, onBranch);
        if (!scope.Partial) return onBranch;
        var n = scope.FirstCommits!.Value;
        if (n < 1) throw new SgException("a push of the first commits needs at least one of them");
        return Math.Min(n, onBranch);
    }

    /// <summary>
    /// Turns what the caller asked for into a list this can run: real commits, in order, each with a
    /// message the server will take. One batch through the branch tip is the plain push, and a scope
    /// narrows that one batch to the oldest few commits.
    /// </summary>
    static List<PushBatch> ResolveBatches(SgRoot root, Git git, string worktree, string snapRef, string tip,
        IReadOnlyList<PushBatch>? batches, string? message, bool interactive, Func<string, string?>? editMessage,
        PushScope scope, string? alone = null)
    {
        if (batches == null || batches.Count == 0)
        {
            // A commit going on its own goes as the commit that carries it on the snapshot, whose
            // message is its own, so the message offered is that commit's alone.
            var through = alone ?? LastSent(git, worktree, snapRef, tip, null, scope);
            var msg = CleanMessage(message ?? git.LogBodies(snapRef, through));
            if (message == null && interactive && editMessage != null)
                msg = CleanMessage(editMessage(msg) ?? throw new SgException("push aborted: empty message"));
            CheckMessage(root, msg, 1, 1);
            return [new PushBatch(through, msg)];
        }

        var plan = new List<PushBatch>();
        var previous = snapRef;
        for (var i = 0; i < batches.Count; i++)
        {
            var through = git.ResolveCommit(worktree, batches[i].Through)
                          ?? throw new SgException($"batch {i + 1}: no such commit: {batches[i].Through}");
            if (!git.IsAncestor(through, tip))
                throw new SgException($"batch {i + 1}: {batches[i].Through} is not on this branch");
            if (!git.IsAncestor(previous, through) || git.ResolveCommit(worktree, previous) == through)
                throw new SgException($"batch {i + 1}: {batches[i].Through} does not come after the batch before it");
            var msg = CleanMessage(batches[i].Message);
            CheckMessage(root, msg, i + 1, batches.Count);
            plan.Add(new PushBatch(through, msg, batches[i].MessageFor is { } mf ? OwnMessages(root, mf, $"batch {i + 1}: ") : null));
            previous = through;
        }
        return plan;
    }

    /// <summary>
    /// Messages of working copies' own, cleaned as they are committed and keyed by the working copy's path
    /// as the push groups it. One under the server's minimum is refused, named with where.
    /// </summary>
    static Dictionary<string, string> OwnMessages(SgRoot root, IReadOnlyDictionary<string, string>? messageFor, string where)
    {
        var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (wc, text) in messageFor ?? new Dictionary<string, string>())
        {
            var clean = CleanMessage(text);
            if (clean.Length < root.Config.MinMessageLength)
                throw new SgException($"{where}message for {(wc.Length == 0 ? "root" : wc)} too short: {clean.Length} chars, the minimum is {root.Config.MinMessageLength}");
            own[PathUtil.Rel(wc)] = clean;
        }
        return own;
    }

    /// <summary>
    /// The commits a push of each commit separately would send, oldest first: the oldest ones the scope
    /// takes, each with its own message and the working copies its change lands in. A window reads this
    /// when it offers that kind of push, so the preview it refreshes on every pick stays as cheap as it was.
    /// </summary>
    public static List<PushCommit> EachCommit(SgRoot root, string worktree, PushScope scope = default)
    {
        if (scope.Picked != null) throw new SgException("a commit going on its own is one revision already");
        var git = root.Git;
        using var reading = git.Reading();
        worktree = git.Toplevel(worktree);
        var co = Ops.BaseCheckout(root, git.CurrentBranch(worktree));
        var snap = git.RefSha(root.SnapshotRef(co)) ?? throw new SgException("no snapshot for " + co.Name);
        var own = OwnCommits(git, worktree, snap);
        var wcs = WorkingCopies(SnapshotMeta.Parse(git.Body(snap)).Externals.Keys);
        return Fan.Map(Enumerable.Range(0, Sending(scope, own.Count)).ToList(), i =>
        {
            var sha = own[i];
            var touched = git.ShowNameStatus(sha)
                .SelectMany(e => e.OldPath != null ? new[] { e.Path, e.OldPath } : [e.Path])
                .Select(p => InnermostWc(wcs, p)).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(w => w.Length == 0 ? 0 : 1).ThenBy(w => w, StringComparer.OrdinalIgnoreCase).ToList();
            return new PushCommit(i, sha, git.Subject(sha), CleanMessage(git.Body(sha)), touched);
        }).ToList();
    }

    static void CheckMessage(SgRoot root, string msg, int index, int count)
    {
        if (msg.Length >= root.Config.MinMessageLength) return;
        var which = count > 1 ? $"batch {index}: " : "";
        throw new SgException($"{which}message too short: {msg.Length} chars, the minimum is {root.Config.MinMessageLength}");
    }

    // ---- one commit on its own ----

    /// <summary>
    /// Whether a commit is still one of the branch's own, the ones a push of one commit can name. A push or
    /// a rewrite since it was picked can have sent it or renamed it, and a window asks before it previews.
    /// </summary>
    public static bool IsOwnCommit(SgRoot root, string worktree, string commit)
    {
        var git = root.Git;
        worktree = git.Toplevel(worktree);
        var snapRef = root.SnapshotRef(Ops.BaseCheckout(root, git.CurrentBranch(worktree)));
        return git.ResolveCommit(worktree, commit) is { } sha && OwnCommits(git, worktree, snapRef).Contains(sha, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The branch's own commits, oldest first: everything between the snapshot and HEAD.</summary>
    static List<string> OwnCommits(Git git, string worktree, string snapRef)
    {
        var own = git.RevList(worktree, snapRef + "..HEAD");
        own.Reverse();
        return own;
    }

    /// <summary>The commit a push of one commit names, checked to be the branch's own: a snapshot already is on the server.</summary>
    static string PickedCommit(Git git, string worktree, List<string> own, string rev)
    {
        var sha = git.ResolveCommit(worktree, rev) ?? throw new SgException("no such commit: " + rev);
        if (!own.Contains(sha, StringComparer.OrdinalIgnoreCase))
            throw new SgException($"{Short(sha)} is not one of this branch's own commits. A snapshot is on the server already, and another branch's commit is that branch's to push.");
        return sha;
    }

    /// <summary>
    /// The picked commit again after the rebase renamed it: the one with the same author, author date and
    /// message. Two such commits are told apart by where they sat, counting up from the snapshot.
    /// </summary>
    static string Refind(Git git, List<string> own, CommitIdentity who, int at)
    {
        var body = who.Body.TrimEnd();
        var hits = own.Where(c => git.IdentityOf(c) is var i && SameAuthor(i.Author, who.Author) && i.Body.TrimEnd() == body).ToList();
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 1 && at >= 0 && at < own.Count && hits.Contains(own[at])) return own[at];
        throw new SgException(hits.Count == 0
            ? "the commit picked to go on its own is not on the branch after the rebase: what it changed came in from the server already, so the rebase dropped it. Nothing was sent."
            : "the commit picked to go on its own cannot be told apart from another one with the same author, date and message after the rebase. Nothing was sent. Pick it again.");
    }

    /// <summary>
    /// The same person at the same moment. The date is compared as a moment rather than as text: git
    /// writes a zone of +0000 as Z in one place and as +00:00 in another.
    /// </summary>
    static bool SameAuthor(Author a, Author b) =>
        a.Name == b.Name && a.Email == b.Email
        && (a.Date == b.Date
            || DateTimeOffset.TryParse(a.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var x)
            && DateTimeOffset.TryParse(b.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var y)
            && x == y && x.Offset == y.Offset);

    /// <summary>
    /// The tree of the snapshot with one commit's own change in it, and nothing the commits under it
    /// wrote: a cherry pick, in memory. Null with the paths it could not settle when the change needs
    /// those commits under it.
    /// </summary>
    static (string? Tree, List<string> Conflicted) Alone(Git git, string snap, string commit)
    {
        var under = git.ParentOf(commit) ?? throw new SgException(Short(commit) + " has nothing under it");
        if (under == snap) return (git.TreeOf(commit), []);
        var m = git.MergeTree(under, snap, commit);
        return m.Clean ? (m.Tree, []) : (null, m.Conflicted);
    }

    static string Short(string sha) => sha.Length >= 8 ? sha[..8] : sha;

    /// <summary>One group per working copy. A rename across working copies becomes delete plus add.</summary>
    static List<PushGroup> GroupsFor(List<DiffEntry> entries, List<string> wcs, CheckoutConfig co)
    {
        string WcOf(string p) => InnermostWc(wcs, p);
        var work = new List<DiffEntry>();
        foreach (var e in entries)
        {
            if (e.Status is 'R' or 'C' && e.OldPath != null && !WcOf(e.OldPath).Equals(WcOf(e.Path), StringComparison.OrdinalIgnoreCase))
            {
                if (e.Status == 'R') work.Add(new DiffEntry('D', e.OldPath, null));
                work.Add(new DiffEntry('A', e.Path, null));
            }
            else if (e.Status == 'C') work.Add(new DiffEntry('A', e.Path, null));
            else work.Add(e);
        }
        return work.GroupBy(e => WcOf(e.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => new PushGroup { Wc = g.Key, Entries = g.ToList(), Files = g.Select(x => x.Path).ToList() })
            .OrderBy(g => g.Wc.Length == 0 ? 0 : 1)
            .ThenBy(g =>
            {
                var i = co.PushOrder.FindIndex(x => PathUtil.Rel(x).Equals(g.Wc, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? int.MaxValue : i;
            })
            .ThenBy(g => g.Wc, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The groups in the order the checkout commits them. A git submodule goes before the repository
    /// that pins it, and that repository gets a group of its own when it has no change but the pin.
    /// </summary>
    static List<PushGroup> InCommitOrder(SgRoot root, CheckoutConfig co, ICheckoutVcs vcs, List<PushGroup> groups)
    {
        var order = vcs.CommitOrder(root, co, groups.Select(g => g.Wc).ToList());
        return order.Select(o =>
        {
            var g = groups.FirstOrDefault(x => x.Wc.Equals(o.Wc, StringComparison.OrdinalIgnoreCase)) ?? new PushGroup { Wc = o.Wc };
            g.PinnedIn = o.PinnedIn;
            return g;
        }).ToList();
    }

    /// <summary>
    /// What a push would send, without sending it. scope narrows it to the oldest few commits, or to one
    /// commit on its own; the list of commits is the whole branch either way, so a window can show what
    /// stays as well as what goes.
    /// </summary>
    public static PushPreview Preview(SgRoot root, string worktree, PushScope scope = default)
    {
        var git = root.Git;
        using var reading = git.Reading();
        worktree = git.Toplevel(worktree);
        var branch = git.CurrentBranch(worktree);
        var co = Ops.BaseCheckout(root, branch);
        var snapRef = root.SnapshotRef(co);
        var snap = git.RefSha(snapRef) ?? throw new SgException("no snapshot for " + co.Name);
        var branchTip = git.HeadSha(worktree);
        // The worktree's status walks every file in it, and nothing else here waits on it; what does wait
        // is the snapshot and the tip, and the four reads of those wait on none of each other. The window
        // used to wait for the eight one after another.
        var (dirty, read) = Fan.Two(
            () => !git.IsClean(worktree),
            () =>
            {
                var commits = git.Log(worktree, snap + ".." + branchTip, 200);
                var sending = Sending(scope, commits.Count);
                // The oldest `sending` commits, so the boundary is the one that many up from the snapshot.
                var tip = sending >= commits.Count ? branchTip : commits[commits.Count - sending].Sha;
                var from = snap;
                var picked = "";
                List<string> conflicted = [];
                if (scope.Picked != null)
                {
                    // One commit on its own: its change cherry picked onto the snapshot, so the files and
                    // the diff are what the server would get. One that needs the commits under it shows
                    // its own change instead, and a check that says why it cannot go.
                    picked = PickedCommit(git, worktree, OwnCommits(git, worktree, snap), scope.Picked);
                    var (tree, bad) = Alone(git, snap, picked);
                    if (tree != null) tip = git.CommitTree(tree, snap, git.Body(picked).TrimEnd() + "\n");
                    else
                    {
                        tip = picked;
                        from = git.ParentOf(picked)!;
                        conflicted = bad;
                    }
                }
                var ((ancestor, message), (meta, entries)) = Fan.Two(
                    () => Fan.Two(() => git.IsAncestor(snap, branchTip), () => CleanMessage(picked.Length > 0 ? git.Body(picked) : git.LogBodies(snap, tip))),
                    () => Fan.Two(() => SnapshotMeta.Parse(git.Body(snap)), () => git.DiffNameStatus(worktree, from, tip)));
                return (Commits: commits, Sending: sending, Tip: tip, From: from, Picked: picked, Conflicted: conflicted,
                    Ancestor: ancestor, Message: message, Meta: meta, Entries: entries);
            });
        var p = new PushPreview
        {
            Branch = branch, Checkout = co.Name, Worktree = worktree, Base = read.From, Tip = read.Tip, BranchTip = branchTip,
            Dirty = dirty,
            NeedsRebase = !read.Ancestor,
            Commits = read.Commits,
            Sending = read.Sending,
            Picked = read.Picked,
            DefaultMessage = read.Message,
        };
        var wcs = WorkingCopies(read.Meta.Externals.Keys);
        string WcOf(string path) => InnermostWc(wcs, path);
        var entries = read.Entries;
        p.Groups = entries.GroupBy(e => WcOf(e.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => new PushGroup { Wc = g.Key, Entries = g.ToList(), Files = g.Select(x => x.Path).ToList() })
            .OrderBy(g => g.Wc.Length == 0 ? 0 : 1).ThenBy(g => g.Wc, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var g in p.Groups)
            foreach (var e in g.Entries)
                if (co.Skip.Any(s => PathUtil.IsUnder(e.Path, s))) p.Problems.Add(e.Path + " is a skipped path");

        var rebasing = git.RebaseInProgress(worktree);
        var paths = entries.SelectMany(e => e.OldPath != null ? new[] { e.Path, e.OldPath } : new[] { e.Path }).Distinct().ToList();
        var vcs = root.Vcs(co);
        var localEdits = vcs.LocalEditsOn(root, co, paths);
        var unsupported = entries.Where(e => e.Status is not ('A' or 'M' or 'D' or 'R' or 'T' or 'C'))
            .Select(e => $"{e.Path} ({e.Status})").ToList();
        var unwritable = paths.Where(x => co.Skip.Any(sk => PathUtil.IsUnder(x, sk)) || PathUtil.HasReservedName(x)).ToList();
        var collisions = paths.Where(localEdits.Contains).Concat(Occupied(entries, co)).Distinct().ToList();

        p.Checks =
        [
            new PushCheck(PushChecks.Clean, "Worktree is clean", !p.Dirty,
                p.Dirty ? "commit or discard what is uncommitted in " + worktree : "nothing uncommitted"),
            new PushCheck(PushChecks.Rebasing, "No rebase in progress", !rebasing,
                rebasing ? "finish or abort the rebase first" : "none"),
            new PushCheck(PushChecks.Empty, "Something to push", entries.Count > 0,
                entries.Count > 0
                    ? $"{entries.Count} changed path(s) across {p.Groups.Count} working cop" + (p.Groups.Count == 1 ? "y" : "ies")
                    : "the branch is the same as svn/" + co.Name),
            Check(PushChecks.Types, $"Change types {vcs.ServerName} takes", unsupported, "add, modify, delete and rename only"),
            Check(PushChecks.Paths, "Paths sg may write", unwritable, "none skipped, no reserved names"),
            Check(PushChecks.Collisions, "No local edit in the checkout on the same file", collisions, "no collisions"),
        ];
        if (p.Picked.Length > 0)
            p.Checks.Add(Check(PushChecks.Alone, "Goes without the commits under it", read.Conflicted, "its change applies onto svn/" + co.Name + " on its own"));
        // A checkout that cannot take a commit at all says why. SVN always can, so it shows no row for it.
        var blockers = vcs.WriteBlockers(root, co);
        if (blockers.Count > 0)
            p.Checks.Add(new PushCheck(PushChecks.Checkout, "Checkout can take a commit", false, string.Join("; ", blockers)));
        return p;
    }

    /// <summary>
    /// The working copies a path can belong to, longest first, with the root last. Sorted once here
    /// rather than once per path: a push groups thousands of changed paths against every external.
    /// </summary>
    static List<string> WorkingCopies(IEnumerable<string> externals) =>
        externals.OrderByDescending(w => w.Length).Append("").ToList();

    /// <summary>The innermost working copy the path sits in. "" is the root, and it always matches.</summary>
    static string InnermostWc(List<string> wcs, string path)
    {
        foreach (var w in wcs)
            if (PathUtil.IsUnder(path, w)) return w;
        return "";
    }

    /// <summary>Every reason this set of changes cannot go to SVN. Empty means it can.</summary>
    static List<string> Refusals(IEnumerable<DiffEntry> entries, CheckoutConfig co, HashSet<string> localEdits)
    {
        var list = entries.ToList();
        var bad = Occupied(list, co).Select(p => p + " (a file the server does not have is already there in the checkout, move it away first)").ToList();
        foreach (var e in list)
        {
            if (e.Status is not ('A' or 'M' or 'D' or 'R' or 'T' or 'C'))
                bad.Add(e.Path + " (unsupported change type " + e.Status + ")");
            foreach (var path in new[] { e.Path, e.OldPath })
            {
                if (path == null) continue;
                if (co.Skip.Any(sk => PathUtil.IsUnder(path, sk))) bad.Add(path + " (skipped path, sg never writes it to SVN)");
                if (PathUtil.HasReservedName(path)) bad.Add(path + " (reserved Windows name)");
                if (localEdits.Contains(path)) bad.Add(path + " (has a local edit in the checkout, commit or revert it there first)");
            }
        }
        return bad.Distinct().ToList();
    }

    /// <summary>
    /// Paths the push adds that are already on disk in the checkout: an unversioned or ignored file of the
    /// user's, which the push would write over. A case twin of a path the push removes is that path's own
    /// file, not one of these.
    /// </summary>
    static List<string> Occupied(IReadOnlyList<DiffEntry> entries, CheckoutConfig co)
    {
        var leaving = entries.Where(e => e.Status == 'D').Select(e => e.Path)
            .Concat(entries.Where(e => e.Status == 'R' && e.OldPath != null).Select(e => e.OldPath!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return entries.Where(e => e.Status is 'A' or 'R' or 'C').Select(e => e.Path)
            .Where(p => !leaving.Contains(p))
            .Where(p => File.Exists(PathUtil.Join(co.Path, p)) || Directory.Exists(PathUtil.Join(co.Path, p)))
            .ToList();
    }

    static PushCheck Check(string id, string name, IReadOnlyList<string> offenders, string clear)
    {
        if (offenders.Count == 0) return new PushCheck(id, name, true, clear);
        var shown = string.Join(", ", offenders.Take(3));
        return new PushCheck(id, name, false, offenders.Count > 3 ? $"{shown}, and {offenders.Count - 3} more" : shown)
        {
            Paths = offenders.ToList(),
        };
    }

    public static string CleanMessage(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Where(l => !l.TrimStart().StartsWith('#')).Select(l => l.TrimEnd());
        var sb = new System.Text.StringBuilder();
        var blank = 0;
        foreach (var l in lines)
        {
            if (l.Length == 0) { blank++; if (blank > 1) continue; }
            else blank = 0;
            sb.Append(l).Append('\n');
        }
        return sb.ToString().Trim();
    }
}
