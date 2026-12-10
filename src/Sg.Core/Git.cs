using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sg.Core;

public sealed record DiffEntry(char Status, string Path, string? OldPath);
public sealed record TreeEntry(string Mode, string Type, string Sha, string Path);
public sealed record WorktreeInfo(string Path, string? Head, string? Branch, bool Bare);

/// <summary>
/// The two kinds of half done replay a worktree can be holding. Both stop the same way - some files
/// in conflict, and a commit waiting to be made - and both are carried on, skipped or undone by the
/// same three verbs, so everything above here can treat them as one thing that knows which it is.
/// </summary>
public enum Replay
{
    None,

    /// <summary>The branch is being moved onto a newer snapshot.</summary>
    Rebase,

    /// <summary>A patch series from an export is being replayed onto the branch.</summary>
    Import,
}

/// <summary>Where a stopped replay got to: patch 3 of 20, and the subject of the one it stopped on.</summary>
public sealed record ReplayProgress(int At, int Of, string Subject);

/// <summary>A ref read in bulk: its commit, that commit's whole message, and when it was committed.</summary>
public sealed record RefInfo(string Sha, string Message, DateTimeOffset? Committed = null)
{
    public string Subject
    {
        get
        {
            var i = Message.IndexOf('\n');
            return (i < 0 ? Message : Message[..i]).Trim();
        }
    }
}

/// <summary>Thin wrapper over git.exe. Every call names the folder it runs in. The store is a bare repo.</summary>
public sealed class Git
{
    static readonly Regex InvalidPath = new(@"invalid path '([^']+)'", RegexOptions.Compiled);
    // Runs against every line git checkout prints, so it is built once.
    static readonly Regex CheckoutCounts = new(@"\((\d+)/(\d+)\)", RegexOptions.Compiled);

    readonly string _exe;
    readonly ILog _log;
    readonly Dictionary<string, string> _env;
    public string Store { get; }

    public Git(string exe, string store, ILog log)
    {
        var git = GitExecutable.Resolve(exe);
        _exe = git.Exe;
        Store = store;
        _log = log;
        _env = new Dictionary<string, string>(git.Env)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_OPTIONAL_LOCKS"] = "0",
            ["LC_ALL"] = "C",
            ["GIT_AUTHOR_NAME"] = "sg",
            ["GIT_AUTHOR_EMAIL"] = "sg@localhost",
            ["GIT_COMMITTER_NAME"] = "sg",
            ["GIT_COMMITTER_EMAIL"] = "sg@localhost",
            ["GIT_EDITOR"] = "true",
            ["GIT_PAGER"] = "cat",
        };
    }

    // ---- running ----

    public ProcResult Run(string? cwd, IEnumerable<string> args, byte[]? stdin = null, IReadOnlyDictionary<string, string>? extraEnv = null,
        bool asUser = false, string? stdoutToFile = null)
    {
        cwd ??= Store;
        var list = new List<string> { "-C", cwd };
        list.AddRange(args);
        IReadOnlyDictionary<string, string> env = EnvFor(cwd);
        if (extraEnv != null || asUser)
        {
            var d = new Dictionary<string, string>(env);
            if (asUser && HasUserIdentity) foreach (var k in Ident) d.Remove(k);
            if (extraEnv != null) foreach (var kv in extraEnv) d[kv.Key] = kv.Value;
            env = d;
        }
        if (Changes(list, out var collects) && collects) StopReader();
        var result = Proc.Run(_exe, list, cwd, _log, stdin, env, stdoutToFile);
        Wrote(list);
        return result;
    }

    // ---- what one operation has read already ----

    /// <summary>
    /// Bumped by every git command this store runs that could change a ref, the config, the worktrees or a
    /// remote, and for everyone by what changes git behind a store's back: a clone's fetch or push, a file
    /// written into .git. What was remembered before the last bump is not trusted after it.
    /// </summary>
    long _writes;
    static long s_writes;

    readonly object _memoGate = new();
    readonly Dictionary<string, (long Writes, object Value)> _memo = new(StringComparer.Ordinal);
    int _remembering;

    long Writes => Interlocked.Read(ref _writes) + Interlocked.Read(ref s_writes);

    /// <summary>
    /// While an sg operation holds its root, the refs, the branch config, the worktree list and a remote's
    /// refs are read once and asked again only after a git command that could change them. One backup asked
    /// the same ls-remote ten times - ten round trips to a hosted remote - and listed the worktrees twelve.
    /// </summary>
    internal void BeginRemembering()
    {
        lock (_memoGate) _remembering++;
        Interlocked.Increment(ref s_scopes);
        s_flow.Value++;
    }

    /// <summary>Operations and reads remembering, in every store of the process: the last to end forgets what clones said.</summary>
    static int s_scopes;

    /// <summary>
    /// The operations and reads the code running now is inside of: it and what it starts, its Fan and its
    /// tasks. A clone's answers are kept only there. Kept for the whole process, one operation's scope made
    /// every other caller's clone reads stale too - a remote added in between went unseen.
    /// </summary>
    static readonly AsyncLocal<int> s_flow = new();

    /// <summary>Every write anywhere - a store's command, a clone's, a file written into .git - moves this on.</summary>
    static long s_anyWrites;

    internal static bool AnyRemembering => s_flow.Value > 0;
    internal static long AnyWrites => Interlocked.Read(ref s_anyWrites);

    /// <summary>
    /// What a read that asks many questions - the overview, the Backup page - holds while it asks: the
    /// same memory and reader an operation has, without the operation's lock. A write in between still
    /// ends what was remembered; the reader stops when the last reader or operation lets go.
    /// </summary>
    public IDisposable Reading()
    {
        BeginRemembering();
        return new ReadingScope(this);
    }

    sealed class ReadingScope(Git git) : IDisposable
    {
        int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) git.EndRemembering(); }
    }

    internal void EndRemembering()
    {
        if (s_flow.Value > 0) s_flow.Value--;
        if (Interlocked.Decrement(ref s_scopes) == 0) GitRepo.ForgetAll();
        lock (_memoGate)
        {
            if (--_remembering > 0) return;
            _memo.Clear();
        }
        StopReader();
    }

    GitReader? _reader;

    /// <summary>
    /// The object a revision names in the store, or null when it names nothing. Inside an operation it
    /// is asked of the operation's reader; outside one, or when the reader cannot answer, of git.
    /// </summary>
    string? ReadOid(string rev, Func<string?> ask) =>
        Reader() is { } reader && reader.TryInfo(rev, out var oid) ? oid : ask();

    /// <summary>The operation's reader, started on the first question; none outside an operation.</summary>
    GitReader? Reader()
    {
        lock (_memoGate) return _remembering == 0 ? null : _reader ??= new GitReader(_exe, Store, _env, _log);
    }

    GitRefWriter? _refWriter;

    /// <summary>The operation's ref writer, started on the first write; none outside an operation.</summary>
    GitRefWriter? RefWriter()
    {
        lock (_memoGate) return _remembering == 0 ? null : _refWriter ??= new GitRefWriter(_exe, Store, _env, _log);
    }

    /// <summary>The operation's reader and ref writer end with it, or before anything that collects objects.</summary>
    void StopReader()
    {
        GitReader? reader;
        GitRefWriter? writer;
        lock (_memoGate) { reader = _reader; _reader = null; writer = _refWriter; _refWriter = null; }
        reader?.Dispose();
        writer?.Dispose();
    }

    /// <summary>For a change made to git's files from outside this store's own commands, as a clone's push does: nothing read before it is trusted, in any store.</summary>
    public static void Forget()
    {
        Interlocked.Increment(ref s_writes);
        Interlocked.Increment(ref s_anyWrites);
    }

    /// <summary>For a file this store wrote into its own .git directly: nothing it read before is trusted.</summary>
    public void Changed()
    {
        Interlocked.Increment(ref _writes);
        Interlocked.Increment(ref s_anyWrites);
    }

    /// <summary>Commands that change no ref, no config, no worktree and no remote: reads, and writes of objects and the index only.</summary>
    static readonly HashSet<string> Harmless = new(StringComparer.Ordinal)
    {
        "rev-parse", "rev-list", "log", "show", "cat-file", "ls-tree", "ls-files", "ls-remote", "for-each-ref", "show-ref",
        "merge-base", "diff", "diff-tree", "diff-index", "diff-files", "blame", "grep", "check-ref-format", "var", "name-rev",
        "check-ignore", "check-attr", "status", "hash-object", "mktree", "commit-tree", "write-tree", "read-tree",
        "update-index", "merge-file", "apply", "checkout-index", "count-objects", "archive", "format-patch",
    };

    /// <summary>What deletes objects: an object once seen may be gone after it.</summary>
    static readonly HashSet<string> Collects = new(StringComparer.Ordinal) { "gc", "prune", "repack", "reflog" };

    void Wrote(IEnumerable<string> args)
    {
        if (!Changes(args, out var collects)) return;
        if (collects) _commits.Clear();
        Changed();
    }

    /// <summary>
    /// Whether a git command could change a ref, the config, the worktrees or a remote. Anything not known
    /// to be harmless is taken to: a stale answer is a wrong one, a question asked twice only a slow one.
    /// </summary>
    public static bool Changes(IEnumerable<string> args, out bool collects)
    {
        collects = false;
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var a = e.Current;
            if (a is "-c" or "-C") { e.MoveNext(); continue; }
            if (a.StartsWith('-')) continue;
            if (Harmless.Contains(a)
                || a == "worktree" && e.MoveNext() && e.Current == "list"
                || a == "reflog" && e.MoveNext() && e.Current == "show"
                || a == "config" && ReadsConfig(e))
                return false;
            collects = Collects.Contains(a);
            return true;
        }
        return true;
    }

    /// <summary>
    /// A config command that only reads: one of its options asks for a value or the list. Options like
    /// -z or --local may come first, and a read that was taken for a write threw away what was remembered
    /// every time it ran.
    /// </summary>
    static bool ReadsConfig(IEnumerator<string> rest)
    {
        while (rest.MoveNext())
            if (rest.Current is "--get" or "--get-all" or "--get-regexp" or "--list" or "-l" or "--get-urlmatch" or "--get-color" or "--get-colorbool")
                return true;
        return false;
    }

    /// <summary>Read once per operation: the first answer while nothing was written since, else a fresh one.</summary>
    T Remembered<T>(string key, Func<T> read) where T : class
    {
        long writes;
        // Only for the flow that holds the operation: another caller reading at the same time is not its reader.
        var inside = AnyRemembering;
        lock (_memoGate)
        {
            writes = Writes;
            if (inside && _remembering > 0 && _memo.TryGetValue(key, out var known) && known.Writes == writes) return (T)known.Value;
        }
        var value = read();
        lock (_memoGate) if (inside && _remembering > 0 && Writes == writes) _memo[key] = (writes, value);
        return value;
    }

    /// <summary>
    /// What is known of a commit by its full sha never changes: its parent, who wrote it, that it exists. They
    /// are kept for as long as the process runs, until something collects objects.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _commits = new(StringComparer.Ordinal);

    static bool FullSha(string rev) => rev.Length == 40 && rev.All(Uri.IsHexDigit);

    T OfCommit<T>(string kind, string sha, Func<T> read) where T : class
    {
        if (!FullSha(sha)) return read();
        var key = kind + sha;
        if (_commits.TryGetValue(key, out var known)) return (T)known;
        var value = read();
        if (_commits.Count > 50_000) _commits.Clear();
        _commits[key] = value;
        return value;
    }

    // ---- git checkouts, seen from the store ----

    volatile GitTunnel[] _tunnels = [];

    /// <summary>
    /// The git checkouts of this root. A command this class runs inside one of them is a store command:
    /// it reads the store's objects and the store's snapshot, not the clone's own .git. See <see cref="GitTunnel"/>.
    /// </summary>
    public void SetTunnels(IEnumerable<GitTunnel> tunnels) => _tunnels = tunnels.ToArray();

    /// <summary>
    /// The tunnel a folder is inside, or null when it is a store worktree or the store itself. A folder
    /// with a .git of its own between it and the clone - a worktree, a nested repository - is not the
    /// clone's, and neither is anything under the store.
    /// </summary>
    public GitTunnel? TunnelOf(string? cwd)
    {
        if (cwd == null) return null;
        var tunnels = _tunnels;
        if (tunnels.Length == 0) return null;
        var p = Path.GetFullPath(cwd).TrimEnd('\\', '/');
        var store = Store.TrimEnd('\\', '/');
        if (p.Equals(store, StringComparison.OrdinalIgnoreCase) || p.StartsWith(store + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;
        GitTunnel? best = null;
        foreach (var t in tunnels)
            if ((p.Equals(t.WorkTree, StringComparison.OrdinalIgnoreCase)
                 || p.StartsWith(t.WorkTree + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                && (best == null || t.WorkTree.Length > best.WorkTree.Length))
                best = t;
        if (best == null) return null;
        for (var d = p; d.Length > best.WorkTree.Length; d = Path.GetDirectoryName(d) ?? best.WorkTree)
        {
            var dotGit = Path.Combine(d, ".git");
            if (File.Exists(dotGit) || Directory.Exists(dotGit)) return null;
        }
        return best;
    }

    IReadOnlyDictionary<string, string> EnvFor(string? cwd)
    {
        var t = TunnelOf(cwd);
        if (t == null) return _env;
        var d = new Dictionary<string, string>(_env);
        foreach (var kv in t.Env) d[kv.Key] = kv.Value;
        return d;
    }

    public ProcResult Run(string? cwd, params string[] args) => Run(cwd, (IEnumerable<string>)args);
    public ProcResult Ok(string? cwd, params string[] args) => Run(cwd, args).EnsureOk();
    public string Out(string? cwd, params string[] args) => Ok(cwd, args).StdOut.Trim();

    static readonly string[] Ident = ["GIT_AUTHOR_NAME", "GIT_AUTHOR_EMAIL", "GIT_COMMITTER_NAME", "GIT_COMMITTER_EMAIL"];

    /// <summary>
    /// Whether this machine has a git identity of its own. asUser means "the person at the keyboard owns
    /// this commit", and it works by taking sg's own identity out of the environment and letting git find
    /// one. A machine that never set one makes git refuse outright rather than guess, and importing a
    /// branch happens on exactly that machine: a fresh PC that has only the archive. So when there is
    /// nothing to find, sg's identity stays and the commit is made rather than lost.
    ///
    /// git is asked, rather than user.name and user.email being read. It builds the ident from more than
    /// those two keys - EMAIL in the environment is one - so reading the keys called a machine nameless
    /// that git would have committed for, and threw away a name its owner had set. The answer is not
    /// kept: nothing in sg writes the identity, so the only way it appears is from outside this process,
    /// and a held answer would stay wrong until the app was restarted.
    /// </summary>
    bool HasUserIdentity
    {
        get
        {
            var d = new Dictionary<string, string>(_env);
            foreach (var k in Ident) d.Remove(k);
            return Proc.Run(_exe, ["-C", Store, "var", "GIT_COMMITTER_IDENT"], Store, _log, null, d).Ok;
        }
    }

    static Dictionary<string, string>? IndexEnv(string? indexFile) =>
        indexFile == null ? null : new Dictionary<string, string> { ["GIT_INDEX_FILE"] = indexFile };

    // ---- store ----

    /// <summary>
    /// A new repository in the format sg reads and GitHub hosts: SHA-1 objects and files for refs. Git 3.0
    /// makes SHA-256 and reftable the default for a new repository, and sg's commit IDs are 40 characters.
    /// As variables rather than --object-format and --ref-format, which a git older than 2.45 refuses: an
    /// older git does not know them and makes this format anyway. They also win over a user's own
    /// GIT_DEFAULT_HASH and init.default* settings, which are for the user's repositories, not sg's.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> InitFormat = new Dictionary<string, string>
    {
        ["GIT_DEFAULT_HASH"] = "sha1",
        ["GIT_DEFAULT_REF_FORMAT"] = "files",
    };

    public void InitBare()
    {
        Directory.CreateDirectory(Store);
        var env = new Dictionary<string, string>(_env);
        foreach (var kv in InitFormat) env[kv.Key] = kv.Value;
        Proc.Run(_exe, ["init", "--bare", "-q", PathUtil.Git(Store)], Path.GetDirectoryName(Store), _log, null, env).EnsureOk();
        Changed();
    }

    public void Config(string key, string value) => Ok(null, "config", key, value);

    /// <summary>
    /// Many store settings for one read and one write instead of a git process each. A key that already
    /// holds the value is left alone and one that holds another is set as before, so no key is ever in
    /// the file twice; the new ones are added in a section each after what is there. For plain
    /// "section.key" names and values that need no quoting, which is what sg's own settings are.
    /// </summary>
    public void ConfigMany(IEnumerable<(string Key, string Value)> settings)
    {
        var have = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Run(null, "config", "--local", "--list", "-z").StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var nl = entry.IndexOf('\n');
            if (nl > 0) have[entry[..nl]] = entry[(nl + 1)..];
        }
        var text = new StringBuilder();
        foreach (var (key, value) in settings)
        {
            if (have.TryGetValue(key, out var current))
            {
                if (current != value) Config(key, value);
                continue;
            }
            var dot = key.IndexOf('.');
            if (dot <= 0 || dot != key.LastIndexOf('.') || value.IndexOfAny(['"', '\\', ';', '#', '\n']) >= 0 || value.Trim() != value)
                throw new ArgumentException("not a plain setting: " + key);
            text.Append('[').Append(key[..dot]).Append("]\n\t").Append(key[(dot + 1)..]).Append(" = ").Append(value).Append('\n');
        }
        if (text.Length == 0) return;
        File.AppendAllText(Path.Combine(Store, "config"), text.ToString());
        Changed();
    }

    public string? ConfigGet(string key)
    {
        var r = Run(null, "config", "--get", key);
        return r.Ok ? r.StdOut.Trim() : null;
    }

    public void ConfigUnset(string key) => Run(null, "config", "--unset", key);

    public string Version() => Out(null, "--version");

    /// <summary>
    /// The tree with the entry at path set to (mode, sha), or taken out when mode is null, every tree
    /// above it rebuilt with mktree. This is how a submodule's own tree goes where its parent only pins
    /// a commit: one mktree per folder on the way down, however big the trees around it are. Objects it
    /// names need not be in the store.
    /// </summary>
    public string ReplaceEntry(string tree, string path, string? mode, string? sha)
    {
        var parts = PathUtil.Rel(path).Split('/');
        string Rebuild(string at, int depth)
        {
            var sb = new StringBuilder();
            var found = false;
            foreach (var entry in LsTree(at))
            {
                var name = entry.Path;
                var line = $"{entry.Mode} {entry.Type} {entry.Sha}\t{name}";
                string[] meta = [entry.Mode, entry.Type, entry.Sha];
                if (name == parts[depth])
                {
                    found = true;
                    if (depth == parts.Length - 1)
                    {
                        if (mode != null) sb.Append(mode).Append(' ').Append(TypeOf(mode)).Append(' ').Append(sha).Append('\t').Append(name).Append('\0');
                    }
                    else if (meta[1] == "tree")
                        sb.Append(meta[0]).Append(" tree ").Append(Rebuild(meta[2], depth + 1)).Append('\t').Append(name).Append('\0');
                    else throw new SgException($"{string.Join("/", parts[..(depth + 1)])} is not a folder in {tree}");
                    continue;
                }
                sb.Append(line).Append('\0');
            }
            if (!found) throw new SgException($"{path} is not in the tree {tree}");
            var entries = sb.ToString().Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l =>
            {
                var tab = l.IndexOf('\t');
                var meta = l[..tab].Split(' ');
                return new TreeEntry(meta[0], meta[1], meta[2], l[(tab + 1)..]);
            }).ToList();
            return MakeTree(entries, missing: true);
        }
        return Rebuild(tree, 0);
    }

    static string TypeOf(string mode) => mode switch
    {
        "040000" or "40000" => "tree",
        "160000" => "commit",
        _ => "blob",
    };

    public string EnsureRootCommit()
    {
        var sha = RefSha(SgRoot.RootRef);
        if (sha != null) return sha;
        var commit = CommitTree(EmptyTree(), null, "sg root\n");
        UpdateRef(SgRoot.RootRef, commit);
        return commit;
    }

    // ---- refs ----

    public string? RefSha(string refName)
    {
        var sha = Remembered("ref " + refName, () => ReadOid(refName + "^{commit}", () =>
        {
            var r = Run(null, "rev-parse", "--verify", "--quiet", refName + "^{commit}");
            return r.Ok ? r.StdOut.Trim() : null;
        }) ?? "");
        return sha.Length == 0 ? null : sha;
    }

    /// <summary>
    /// Every ref under the given prefixes, with its sha and its whole message, in one git call.
    /// Status used to spend a git process per ref; a root with ten worktrees paid for thirty of them.
    /// </summary>
    public Dictionary<string, RefInfo> RefIndex(params string[] prefixes)
    {
        var a = new List<string> { "for-each-ref", "--format=%(refname)%1f%(objectname)%1f%(committerdate:unix)%1f%(contents)%1e" };
        a.AddRange(prefixes);
        var r = Ok(null, a.ToArray());
        var res = new Dictionary<string, RefInfo>(StringComparer.Ordinal);
        foreach (var record in r.StdOut.Split('\x1e'))
        {
            // Four fields at most, so a separator inside a commit message stays part of the message.
            var p = record.TrimStart('\n', '\r').Split('\x1f', 4);
            if (p.Length < 4 || p[0].Length == 0) continue;
            // A tag or a tree has no committer, and the field comes back empty for it.
            DateTimeOffset? when = long.TryParse(p[2], out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
            res[p[0]] = new RefInfo(p[1], p[3], when);
        }
        return res;
    }

    /// <summary>Branch name to sg base checkout, from one git call instead of one per branch.</summary>
    public Dictionary<string, string> BranchBases() => BranchConfig("sgBase");

    /// <summary>Branch name to the value of branch.&lt;name&gt;.&lt;key&gt;, for every branch that has one, in one git call.</summary>
    public Dictionary<string, string> BranchConfig(string key)
    {
        if (!key.StartsWith("sg", StringComparison.OrdinalIgnoreCase))
            return new(Remembered("branch config " + key, () => ReadBranchConfig(key)), StringComparer.OrdinalIgnoreCase);
        // Every key sg keeps on a branch starts with sg, so one read serves them all: the overview asked
        // for five of them one process each, on every refresh.
        return Settings().Branches.TryGetValue(key, out var values)
            ? new(values, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What sg reads of git's config in an operation, in one read: branch.&lt;name&gt;.sg* for every branch
    /// (key as git spells it, lower case, to branch to value), and the few settings that decide whether git
    /// has to answer a question itself - the commit encoding, a mailmap, submodules left out of diffs. Each
    /// was a process of its own in every operation that asked.
    /// </summary>
    sealed record ConfigRead(Dictionary<string, Dictionary<string, string>> Branches, Dictionary<string, string> Values);

    ConfigRead Settings() => Remembered("config", () =>
    {
        var branches = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // git config exits 1 when nothing matches, which is not an error here. -z keeps a value whole.
        var r = Run(null, "config", "-z", "--get-regexp", @"^(branch\..*\.sg[^.]*|i18n\.commitencoding|mailmap\..*|diff\.ignoresubmodules)$");
        if (!r.Ok) return new ConfigRead(branches, values);
        foreach (var entry in r.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var nl = entry.IndexOf('\n');
            var k = nl < 0 ? entry : entry[..nl];
            var v = nl < 0 ? "true" : entry[(nl + 1)..];
            if (k.StartsWith("branch.", StringComparison.OrdinalIgnoreCase))
            {
                var dot = k.LastIndexOf('.');
                if (dot <= 7) continue;
                // git lowercases the section and the variable but keeps the branch name as it is.
                if (!branches.TryGetValue(k[(dot + 1)..], out var byBranch)) branches[k[(dot + 1)..]] = byBranch = new(StringComparer.OrdinalIgnoreCase);
                byBranch[k[7..dot]] = v;
            }
            else values[k] = v;
        }
        return new ConfigRead(branches, values);
    });

    Dictionary<string, string> ReadBranchConfig(string key)
    {
        var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // git config exits 1 when nothing matches, which is not an error here.
        var r = Run(null, "config", "--get-regexp", @"^branch\..*\." + key + "$");
        if (!r.Ok) return res;
        var suffix = "." + key;
        foreach (var raw in r.StdOut.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            var k = line[..sp];
            // git lowercases the section and the variable but keeps the branch name as it is.
            if (!k.StartsWith("branch.", StringComparison.OrdinalIgnoreCase)
                || !k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var branch = k[7..^suffix.Length];
            if (branch.Length > 0) res[branch] = line[(sp + 1)..];
        }
        return res;
    }

    /// <summary>Commits each side has that the other has not, for "left...right". One call instead of two.</summary>
    public (int Left, int Right) CountBoth(string left, string right)
    {
        var r = Run(null, "rev-list", "--left-right", "--count", left + "..." + right);
        if (!r.Ok) return (0, 0);
        var p = r.StdOut.Split(['\t', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        return p.Length >= 2 && int.TryParse(p[0], out var l) && int.TryParse(p[1], out var rr) ? (l, rr) : (0, 0);
    }

    /// <summary>
    /// CountBoth of one commit against many refs, in one process: for-each-ref counts every ref against the
    /// same commit in one walk, where rev-list took a process a ref. Keyed by the ref's full name; a ref
    /// git gave no answer for is missing, for the caller to ask CountBoth.
    /// </summary>
    public Dictionary<string, (int Left, int Right)> CountBothEach(string leftSha, IReadOnlyCollection<string> rights)
    {
        var res = new Dictionary<string, (int Left, int Right)>(StringComparer.Ordinal);
        // The format takes the commit between parentheses, which only a sha is sure never to hold.
        if (!FullSha(leftSha) || rights.Count == 0) return res;
        var wanted = rights.ToHashSet(StringComparer.Ordinal);
        foreach (var chunk in wanted.Chunk(200))
        {
            // A pattern also matches the refs below it, refs/heads/a matching refs/heads/a/b: only the asked are kept.
            var r = Run(null, ["for-each-ref", "--format=%(refname)%1f%(ahead-behind:" + leftSha + ")", .. chunk]);
            if (!r.Ok) return res;
            foreach (var line in r.StdOut.Split('\n'))
            {
                var sep = line.IndexOf('\x1f');
                if (sep <= 0 || !wanted.Contains(line[..sep])) continue;
                // ahead-behind is what the ref has that the commit has not, then the other way round.
                var p = line[(sep + 1)..].Trim().Split(' ');
                if (p.Length == 2 && int.TryParse(p[0], out var ahead) && int.TryParse(p[1], out var behind))
                    res[line[..sep]] = (behind, ahead);
            }
        }
        return res;
    }

    /// <summary>
    /// The git folder of a worktree, read from its .git file. A linked worktree points at
    /// &lt;store&gt;/worktrees/&lt;name&gt;, which is what "rev-parse --git-path" would answer, without the process.
    /// </summary>
    public static string? GitDirOf(string worktree)
    {
        var dotGit = Path.Combine(worktree, ".git");
        try
        {
            if (Directory.Exists(dotGit)) return dotGit;
            if (!File.Exists(dotGit)) return null;
            var line = File.ReadAllText(dotGit).Trim();
            if (!line.StartsWith("gitdir:")) return null;
            var gd = line[7..].Trim();
            return Path.GetFullPath(Path.IsPathRooted(gd) ? gd : Path.Combine(worktree, gd));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A file of sg's own inside the worktree's git folder: where git keeps its own state, and nowhere the branch would see it.</summary>
    public string PrivateFile(string worktree, string name) => GitPath(worktree, "sg-" + name);

    /// <summary>A path inside the worktree's git folder. Falls back to git when the .git file cannot be read.</summary>
    string GitPath(string worktree, string name)
    {
        // A git checkout's own .git is the clone's; the store's files for it live in its tunnel.
        var dir = TunnelOf(worktree)?.GitDir ?? GitDirOf(worktree);
        if (dir != null) return Path.Combine(dir, name);
        var p = Out(worktree, "rev-parse", "--git-path", name);
        return Path.IsPathRooted(p) ? p : Path.Combine(worktree, p);
    }

    /// <summary>The sha a revision names, or null when it names nothing. Runs where the branch is.</summary>
    public string? ResolveCommit(string? cwd, string rev)
    {
        string? Ask()
        {
            var r = Run(cwd, "rev-parse", "--verify", "--quiet", rev + "^{commit}");
            return r.Ok ? r.StdOut.Trim() : null;
        }
        // HEAD and the like mean something else in a worktree: only the store's own questions go to the reader.
        return cwd == null || Path.GetFullPath(cwd).TrimEnd('/', Path.DirectorySeparatorChar).Equals(Path.GetFullPath(Store).TrimEnd('/', Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ? ReadOid(rev + "^{commit}", Ask) : Ask();
    }

    /// <summary>The tree a commit holds. A name that has none fails the way git says it does.</summary>
    public string TreeOf(string commitish) =>
        ReadOid(commitish + "^{tree}", () => null) ?? Out(null, "rev-parse", commitish + "^{tree}");
    public void UpdateRef(string refName, string sha)
    {
        if (RefWriter() is { } writer && writer.TryUpdate(refName, sha)) { Changed(); return; }
        Ok(null, "update-ref", refName, sha);
    }

    public void DeleteRef(string refName)
    {
        if (RefWriter() is { } writer && writer.TryDelete(refName)) { Changed(); return; }
        Run(null, "update-ref", "-d", refName);
    }
    public void SetHeadDetached(string worktree, string sha) => Ok(worktree, "update-ref", "--no-deref", "HEAD", sha);
    public string HeadSha(string worktree) => Out(worktree, "rev-parse", "HEAD");
    /// <summary>
    /// A commit's whole message as `git log -1 --format=%B` prints it. Inside an operation it is read from
    /// the commit's own bytes through the operation's reader; a sync asked it of git three times over.
    /// </summary>
    public string Body(string sha) => OfCommit("body ", sha, () =>
        Reader() is { } reader && reader.TryContents(sha + "^{commit}", out var header, out var raw) && header is { Type: "commit" }
        && raw != null && CommitText.Message(raw) is { } message
            ? message : BodyByGit(sha));

    internal string BodyByGit(string sha) => Ok(null, "log", "-1", "--format=%B", sha).StdOut;
    /// <summary>The first line of a commit message. %s cuts at a \n and not at a lone \r, so Msg does the rest.</summary>
    public string Subject(string sha) => Msg.Subject(Out(null, "log", "-1", "--format=%s", sha));

    public string CurrentBranch(string worktree) => HeadBranch(worktree) ?? throw new SgException("not on a branch: " + worktree);

    /// <summary>
    /// `git symbolic-ref --short -q HEAD` in a worktree: the branch it is on, or null when HEAD is
    /// detached. Read from the worktree's HEAD file, which is where git reads it - the .git file says
    /// which folder that is - and asked of git when the file says anything else than a branch, or when
    /// the folder is a clone's, where the store's commands read another HEAD.
    /// </summary>
    public string? HeadBranch(string worktree)
    {
        if (HeadFileBranch(worktree) is { } known) return known.Length == 0 ? null : known;
        var r = Run(worktree, "symbolic-ref", "--short", "-q", "HEAD");
        return r.Ok ? r.StdOut.Trim() : null;
    }

    /// <summary>The branch in the HEAD file, "" when HEAD is detached, null when git has to be asked.</summary>
    string? HeadFileBranch(string worktree)
    {
        try
        {
            if (TunnelOf(worktree) != null) return null;
            var dotGit = Path.Combine(worktree, ".git");
            string gitDir;
            if (File.Exists(dotGit))
            {
                var line = File.ReadAllText(dotGit).Trim();
                if (!line.StartsWith("gitdir: ", StringComparison.Ordinal)) return null;
                gitDir = line[8..].Trim();
                if (!Path.IsPathRooted(gitDir)) gitDir = Path.GetFullPath(Path.Combine(worktree, gitDir));
            }
            else if (Directory.Exists(dotGit)) gitDir = dotGit;
            else return null;
            var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).TrimEnd('\n', '\r');
            if (head.Length == 40 && head.All(Uri.IsHexDigit)) return "";
            const string heads = "ref: refs/heads/";
            if (!head.StartsWith(heads, StringComparison.Ordinal)) return null;
            var branch = head[heads.Length..];
            // reftable keeps a placeholder here and the real HEAD elsewhere.
            return branch.Length == 0 || branch == ".invalid" || branch.IndexOfAny(['\n', '\r', ' ']) >= 0 ? null : branch;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void CheckBranchName(string name)
    {
        if (!Run(null, "check-ref-format", "--branch", name).Ok) throw new SgException("bad branch name: " + name);
    }

    // ---- worktrees ----

    public void WorktreeAddDetachedNoCheckout(string path, string commitish) =>
        Ok(null, "worktree", "add", "--no-checkout", "--detach", PathUtil.Git(path), commitish);

    public void WorktreeAddBranchNoCheckout(string path, string branch, string startPoint) =>
        Ok(null, "worktree", "add", "--no-checkout", "--no-track", "-b", branch, PathUtil.Git(path), startPoint);

    public void WorktreeRepair(string path) => Ok(null, "worktree", "repair", PathUtil.Git(path));

    public void WorktreeRemove(string path, bool force)
    {
        var a = new List<string> { "worktree", "remove" };
        if (force) a.Add("--force");
        a.Add(PathUtil.Git(path));
        Ok(null, a.ToArray());
    }

    public void WorktreePrune() => Run(null, "worktree", "prune");
    public void BranchDelete(string name) => Ok(null, "branch", "-D", name);

    public List<WorktreeInfo> WorktreeList() => [.. Remembered("worktrees", ReadWorktreeList)];

    List<WorktreeInfo> ReadWorktreeList() => WorktreesFromFiles() ?? WorktreeListByGit();

    /// <summary>
    /// `git worktree list --porcelain` read from the files git keeps it in, without a process: the bare
    /// store first, then each worktrees/&lt;id&gt; that has a gitdir file - its folder is that file's path
    /// without /.git - sorted by path as git sorts them (ASCII letters in either case alike, as core.ignorecase
    /// has it here), each with its HEAD resolved through the branch it names, loose or in packed-refs.
    /// Null when the files say anything git might read another way: git lists them then.
    /// </summary>
    internal List<WorktreeInfo>? WorktreesFromFiles()
    {
        try
        {
            var store = Path.GetFullPath(Store);
            if (!File.Exists(Path.Combine(store, "HEAD")) || File.Exists(Path.Combine(store, "reftable"))) return null;
            var packed = new Lazy<Dictionary<string, string>>(() => PackedRefs(store));
            var linked = new List<WorktreeInfo>();
            var dir = Path.Combine(store, "worktrees");
            if (Directory.Exists(dir))
                foreach (var entry in Directory.EnumerateDirectories(dir))
                {
                    var gitdirFile = Path.Combine(entry, "gitdir");
                    if (!File.Exists(gitdirFile)) continue;
                    var gitdir = File.ReadAllText(gitdirFile).Trim();
                    if (gitdir.Length == 0) return null;
                    var path = gitdir.EndsWith("/.git", StringComparison.Ordinal) || gitdir.EndsWith("\\.git", StringComparison.Ordinal) ? gitdir[..^5] : gitdir;
                    var head = File.ReadAllText(Path.Combine(entry, "HEAD")).Trim();
                    string? sha, branch = null;
                    if (IsSha(head)) sha = head;
                    else if (head.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                    {
                        branch = head[16..];
                        var loose = Path.Combine(store, "refs", "heads", branch.Replace('/', Path.DirectorySeparatorChar));
                        sha = File.Exists(loose) ? File.ReadAllText(loose).Trim() : packed.Value.GetValueOrDefault("refs/heads/" + branch);
                        if (sha == null || !IsSha(sha)) return null;
                    }
                    else return null;
                    // worktree.useRelativePaths writes the path relative to the entry's own folder.
                    linked.Add(new WorktreeInfo(Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(entry, path)), sha, branch, false));
                }
            linked.Sort((x, y) => AsciiCaseless(x.Path.Replace('\\', '/'), y.Path.Replace('\\', '/')));
            return [new WorktreeInfo(store, null, null, true), .. linked];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        static bool IsSha(string s) => s.Length == 40 && s.All(Uri.IsHexDigit);
    }

    static Dictionary<string, string> PackedRefs(string store)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        var file = Path.Combine(store, "packed-refs");
        if (!File.Exists(file)) return refs;
        foreach (var line in File.ReadLines(file))
            if (line.Length > 41 && line[40] == ' ' && line[0] != '#' && line[0] != '^') refs[line[41..]] = line[..40];
        return refs;
    }

    /// <summary>strcasecmp: bytes in order, with only the ASCII letters folded.</summary>
    static int AsciiCaseless(string a, string b)
    {
        var x = Encoding.UTF8.GetBytes(a);
        var y = Encoding.UTF8.GetBytes(b);
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            int cx = x[i] is >= (byte)'A' and <= (byte)'Z' ? x[i] + 32 : x[i];
            int cy = y[i] is >= (byte)'A' and <= (byte)'Z' ? y[i] + 32 : y[i];
            if (cx != cy) return cx - cy;
        }
        return x.Length - y.Length;
    }

    internal List<WorktreeInfo> WorktreeListByGit()
    {
        var r = Ok(null, "worktree", "list", "--porcelain");
        var res = new List<WorktreeInfo>();
        string? path = null, head = null, branch = null;
        var bare = false;
        void Flush()
        {
            if (path != null) res.Add(new WorktreeInfo(path, head, branch, bare));
            path = null; head = null; branch = null; bare = false;
        }
        foreach (var raw in r.StdOut.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) { Flush(); continue; }
            if (line.StartsWith("worktree ")) path = Path.GetFullPath(line[9..]);
            else if (line.StartsWith("HEAD ")) head = line[5..];
            else if (line.StartsWith("branch refs/heads/")) branch = line[18..];
            else if (line == "bare") bare = true;
        }
        Flush();
        return res;
    }

    /// <summary>
    /// The top of the worktree a folder is in, as git names it: the folder on disk, in the case the disk
    /// spells it. Every worktree command asked this first, a process each; git's answer is now kept per
    /// folder for a linked worktree, and asked again when the .git it rests on is not the first one above
    /// the folder any more, reads differently, or points at a folder git would no longer take.
    /// </summary>
    public string Toplevel(string cwd)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var link = TunnelOf(full) == null && !DiscoveryRedirected() ? LinkedWorktreeAbove(full) : null;
        if (link != null && s_toplevels.TryGetValue(full, out var known) && string.Equals(known.Link, link, StringComparison.OrdinalIgnoreCase)) return known.Top;
        var top = Path.GetFullPath(Out(cwd, "rev-parse", "--show-toplevel"));
        if (link != null)
        {
            if (s_toplevels.Count > 10_000) s_toplevels.Clear();
            s_toplevels[full] = (link, top);
        }
        return top;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Link, string Top)> s_toplevels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What git would be told to look elsewhere by, instead of walking up from the folder.</summary>
    bool DiscoveryRedirected() =>
        new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_CEILING_DIRECTORIES", "GIT_DISCOVERY_ACROSS_FILESYSTEM" }
            .Any(v => _env.ContainsKey(v) || Environment.GetEnvironmentVariable(v) != null);

    /// <summary>
    /// The first .git above a folder when it is a linked worktree's - a file naming a folder that holds HEAD
    /// and commondir - as its folder and what the file says; null for anything else. A linked worktree's top
    /// is where its .git file is, whatever the config says: git reads core.worktree and core.bare only for a
    /// repository of its own.
    /// </summary>
    static string? LinkedWorktreeAbove(string folder)
    {
        try
        {
            // git -C fails on a folder that is gone, whatever is above it.
            if (!Directory.Exists(folder)) return null;
            for (var d = folder; d != null; d = Path.GetDirectoryName(d))
            {
                var dotGit = Path.Combine(d, ".git");
                if (Directory.Exists(dotGit)) return null;
                if (!File.Exists(dotGit)) continue;
                var line = File.ReadAllText(dotGit).Trim();
                if (!line.StartsWith("gitdir: ", StringComparison.Ordinal)) return null;
                var gitDir = Path.GetFullPath(Path.Combine(d, line[8..].Trim()));
                if (!File.Exists(Path.Combine(gitDir, "HEAD")) || !File.Exists(Path.Combine(gitDir, "commondir"))) return null;
                return d + "\n" + line;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // ---- index and trees ----

    string WritePathspecFile(IEnumerable<string> specs)
    {
        var f = Path.Combine(Path.GetTempPath(), "sg-ps-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllBytes(f, Encoding.UTF8.GetBytes(string.Join("\0", specs)));
        return f;
    }

    /// <summary>
    /// git add -A -f with exclusions. Streams each added path to onAdded as git reports it.
    /// Retries around paths git refuses (reserved Windows names) and returns those paths.
    /// </summary>
    public List<string> AddAllForced(string worktree, IEnumerable<string> excludeRelPaths, Action<string>? onAdded = null)
    {
        var excludes = excludeRelPaths.ToList();
        var invalid = new List<string>();
        var lockRemoved = false;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var specs = new List<string> { "." };
            specs.AddRange(excludes.Concat(invalid).Select(p => ":(exclude,literal)" + p));
            var f = WritePathspecFile(specs);
            try
            {
                // Case-sensitive, so a file whose letter case changed on disk comes in under its new name.
                // The old name stays in the index too; CaseStaleIndexPaths finds it.
                var args = new List<string> { "-c", "core.ignorecase=false", "-C", worktree, "add", "-A", "-f", "--pathspec-from-file=" + f, "--pathspec-file-nul" };
                if (onAdded != null) args.Add("-v");
                var r = Proc.RunStreaming(_exe, args, worktree, _log,
                    onAdded == null ? null : line =>
                    {
                        if (line.StartsWith("add '") && line.EndsWith('\'')) onAdded(line[5..^1]);
                    },
                    null, EnvFor(worktree), keepStdout: false);
                if (r.Ok) return invalid;
                var m = InvalidPath.Match(r.StdErr);
                if (m.Success && !invalid.Contains(m.Groups[1].Value))
                {
                    invalid.Add(m.Groups[1].Value);
                    continue;
                }
                if (!lockRemoved && r.StdErr.Contains("index.lock") && RemoveStaleIndexLock(worktree))
                {
                    lockRemoved = true;
                    continue;
                }
                r.EnsureOk();
            }
            finally { File.Delete(f); }
        }
        throw new SgException("git add gave up: too many invalid paths in " + worktree);
    }

    /// <summary>
    /// Index entries whose name differs only in letter case from another entry and is not the case the
    /// file has on disk. A case-insensitive disk holds one file for all of them; only the disk's name is real.
    /// </summary>
    public List<string> CaseStaleIndexPaths(string worktree)
    {
        var paths = Ok(worktree, "ls-files", "-z").StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var stale = new List<string>();
        foreach (var group in paths.GroupBy(p => p, StringComparer.OrdinalIgnoreCase).Where(g => g.Skip(1).Any()))
        {
            if (PathUtil.CaseOnDisk(worktree, group.Key) is not { } real) continue;
            stale.AddRange(group.Where(p => !p.Equals(real, StringComparison.Ordinal)));
        }
        return stale;
    }

    /// <summary>
    /// The worktree reads no .gitattributes from its own tree, for every git command run in it, sg's and
    /// the user's. A .gitattributes inside an SVN tree (imgui has "* text=auto") would otherwise turn the
    /// snapshot into LF and a push into CRLF, and rewrite every line of a file in SVN. A git clone keeps
    /// its own rules: this is set only on the worktrees of SVN checkouts.
    /// </summary>
    public bool IgnoreTreeAttributes(string worktree)
    {
        EnsureWorktreeConfig();
        Ok(worktree, "config", "--worktree", "attr.tree", GitRepo.EmptyTree);
        return true;
    }

    /// <summary>
    /// Per-worktree config, turned on the way git sparse-checkout turns it on: core.bare moves from the
    /// shared config into the store's own config.worktree first, or every worktree would read itself as bare.
    /// </summary>
    void EnsureWorktreeConfig()
    {
        if (Run(null, "config", "--bool", "extensions.worktreeConfig").StdOut.Trim() == "true") return;
        if (Run(null, "config", "--file", Path.Combine(Store, "config"), "--bool", "core.bare").StdOut.Trim() == "true")
        {
            Ok(null, "config", "--file", Path.Combine(Store, "config.worktree"), "core.bare", "true");
            Ok(null, "config", "--file", Path.Combine(Store, "config"), "--unset", "core.bare");
        }
        Ok(null, "config", "extensions.worktreeConfig", "true");
    }

    /// <summary>
    /// Hashes again every tracked file in the folders that hold a .gitattributes. Their index entries may
    /// still hold what an attribute made of them before the store unset it; git add alone only rehashes
    /// files whose stat changed. Once per worktree: what is hashed after that is hashed without them.
    /// </summary>
    public void RenormalizeAttributeFolders(string worktree)
    {
        var marker = GitPath(worktree, "sg-attributes-renormalized");
        if (File.Exists(marker)) return;
        IgnoreTreeAttributes(worktree);
        var folders = Ok(worktree, "ls-files", "-z", "--", ":(glob)**/.gitattributes").StdOut
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Contains('/') ? p[..p.LastIndexOf('/')] : ".")
            .Distinct(StringComparer.Ordinal).ToList();
        if (folders.Count > 0)
        {
            var f = WritePathspecFile(folders.Select(p => ":(literal)" + p));
            try { Ok(worktree, "add", "--renormalize", "--pathspec-from-file=" + f, "--pathspec-file-nul"); }
            finally { File.Delete(f); }
        }
        File.WriteAllText(marker, "");
    }

    /// <summary>Takes exactly these paths out of the index. Unlike a pathspec, the match is case-sensitive.</summary>
    public void ForceRemoveFromIndex(string worktree, IEnumerable<string> relPaths)
    {
        foreach (var chunk in relPaths.Chunk(200))
            Ok(worktree, ["update-index", "--force-remove", "--", .. chunk]);
    }

    /// <summary>A killed git add leaves index.lock behind. Remove it when it is older than a minute.</summary>
    bool RemoveStaleIndexLock(string worktree)
    {
        var p = GitPath(worktree, "index.lock");
        if (!File.Exists(p) || DateTime.UtcNow - File.GetLastWriteTimeUtc(p) < TimeSpan.FromMinutes(1)) return false;
        _log.Warn("removing a stale " + p);
        File.Delete(p);
        return true;
    }

    /// <summary>Writes every file of the branch into an empty worktree. Reports git's "Updating files" progress.</summary>
    public void CheckoutForceProgress(string worktree, string branch, Action<long, long>? onProgress)
    {
        var args = new List<string> { "-C", worktree, "checkout", "--progress", "-f", branch };
        var r = Proc.RunStreaming(_exe, args, worktree, _log, null, line =>
        {
            var m = CheckoutCounts.Match(line);
            if (m.Success && onProgress != null) onProgress(long.Parse(m.Groups[1].Value), long.Parse(m.Groups[2].Value));
        }, EnvFor(worktree));
        r.EnsureOk();
    }

    public void RmCached(string worktree, IEnumerable<string> relPaths)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var f = WritePathspecFile(list.Select(p => ":(literal)" + p));
        try { Ok(worktree, "rm", "--cached", "-r", "-q", "--ignore-unmatch", "--pathspec-from-file=" + f, "--pathspec-file-nul"); }
        finally { File.Delete(f); }
    }

    /// <summary>
    /// The tree that is baseTreeish's (or an empty one's) with these entries put in - mode "0" takes the
    /// path out - as read-tree, update-index --index-info and write-tree on a private index make it.
    /// Inside an operation it is built in-process on the reader; outside one, or when git has to
    /// decide, git builds it.
    /// </summary>
    public string EditTree(string? baseTreeish, IReadOnlyList<(string Mode, string Sha, string Path)> entries)
    {
        if (Reader() is { } reader)
        {
            (string, byte[])? Read(string rev) =>
                reader.TryContents(rev, out var header, out var data) && header is { Type: "tree" } h && data != null ? (h.Oid, data) : null;
            bool Exists(string oid) => reader.TryContents(oid, out var header, out _, headerOnly: true) && header != null;
            if (TreeEditor.Edit(Read, Exists, bytes => ObjectWriter.Write(Store, "tree", bytes), baseTreeish, entries) is { } tree) return tree;
        }
        var index = Path.Combine(Path.GetTempPath(), "sg-" + Guid.NewGuid().ToString("N")[..12] + ".index");
        try
        {
            if (baseTreeish != null) ReadTree(Store, baseTreeish, index);
            UpdateIndexInfo(Store, entries, index);
            return WriteTree(Store, index);
        }
        finally { try { File.Delete(index); } catch (IOException) { } }
    }

    /// <summary>Entries with mode "0" remove the path from the index.</summary>
    public void UpdateIndexInfo(string worktree, IEnumerable<(string Mode, string Sha, string Path)> entries, string? indexFile = null)
    {
        var sb = new StringBuilder();
        foreach (var e in entries) sb.Append(e.Mode).Append(' ').Append(e.Sha).Append('\t').Append(e.Path).Append('\0');
        if (sb.Length == 0) return;
        Run(worktree, ["update-index", "-z", "--index-info"], Encoding.UTF8.GetBytes(sb.ToString()), IndexEnv(indexFile)).EnsureOk();
    }

    public string WriteTree(string worktree, string? indexFile = null) =>
        Run(worktree, ["write-tree"], null, IndexEnv(indexFile)).EnsureOk().StdOut.Trim();

    public void ReadTree(string worktree, string treeish, string indexFile) =>
        Run(worktree, ["read-tree", treeish], null, IndexEnv(indexFile)).EnsureOk();

    public string CommitTree(string tree, string? parent, string message)
    {
        if (!_env.ContainsKey("GIT_AUTHOR_DATE") && !_env.ContainsKey("GIT_COMMITTER_DATE")
            && _env.TryGetValue("GIT_AUTHOR_NAME", out var an) && _env.TryGetValue("GIT_AUTHOR_EMAIL", out var ae)
            && _env.TryGetValue("GIT_COMMITTER_NAME", out var cn) && _env.TryGetValue("GIT_COMMITTER_EMAIL", out var ce))
        {
            var (seconds, zone) = ObjectWriter.Ident.Now();
            if (WriteCommit(tree, parent, message, new(an, ae, seconds, zone), new(cn, ce, seconds, zone)) is { } made) return made;
        }
        return CommitTreeByGit(tree, parent, message);
    }

    internal string CommitTreeByGit(string tree, string? parent, string message)
    {
        var args = new List<string> { "commit-tree", tree };
        if (parent != null) { args.Add("-p"); args.Add(parent); }
        args.Add("-F"); args.Add("-");
        return Run(null, args, Encoding.UTF8.GetBytes(message)).EnsureOk().StdOut.Trim();
    }

    /// <summary>Who wrote a commit, and when. A commit that replaces others keeps the first one's author.</summary>
    public Author AuthorOf(string sha)
    {
        var p = Ok(null, "log", "-1", "--format=%an%x1f%ae%x1f%aI", sha).StdOut.Trim().Split('\x1f');
        return p.Length >= 3 ? new Author(p[0], p[1], p[2]) : new Author("", "", "");
    }

    /// <summary>
    /// The same as CommitTree, with the author kept and the committer taken from the user's own git
    /// config. That is what git does when it squashes: the work stays yours, the rewrite is theirs.
    /// </summary>
    public string CommitTreeAs(string tree, string? parent, string message, Author author)
    {
        var args = new List<string> { "commit-tree", tree };
        if (parent != null) { args.Add("-p"); args.Add(parent); }
        args.Add("-F"); args.Add("-");
        var env = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = author.Name,
            ["GIT_AUTHOR_EMAIL"] = author.Email,
            ["GIT_AUTHOR_DATE"] = author.Date,
        };
        return Run(null, args, Encoding.UTF8.GetBytes(message), env, asUser: true).EnsureOk().StdOut.Trim();
    }

    /// <summary>
    /// Whether what a commit changed is in a tree already: its patch taken back out of the tree applies
    /// cleanly, which is only so when every line it added is there and every line it took out is not.
    /// The test runs against a private index read from the tree, so the store's own index and the
    /// worktrees are untouched. A commit that changed nothing counts as in there.
    /// </summary>
    public bool ChangeIsIn(string commit, string tree)
    {
        var parent = ParentOf(commit);
        if (parent == null) return false;
        var patch = Path.GetTempFileName();
        var index = Path.GetTempFileName();
        try
        {
            File.Delete(index);
            Run(null, ["diff", "--binary", "--full-index", parent, commit], stdoutToFile: patch).EnsureOk();
            if (new FileInfo(patch).Length == 0) return true;
            ReadTree(Store, tree, index);
            return Run(null, ["apply", "--cached", "--check", "--reverse", patch], null, IndexEnv(index)).Ok;
        }
        finally
        {
            File.Delete(patch);
            if (File.Exists(index)) File.Delete(index);
        }
    }

    /// <summary>The commit under this one, or null when it is a root commit.</summary>
    public string? ParentOf(string sha)
    {
        var parent = OfCommit("parent ", sha, () => ReadOid(sha + "^", () =>
        {
            var r = Run(null, "rev-parse", "--verify", "--quiet", sha + "^");
            return r.Ok ? r.StdOut.Trim() : null;
        }) ?? "");
        return parent.Length == 0 ? null : parent;
    }

    /// <summary>
    /// The commits of a range, newest first. Used to tell whether a picked set is one unbroken run, and
    /// to count what a branch has that its snapshot does not. Null runs it in the store, which is where a
    /// question about a branch with no worktree has to be asked.
    /// </summary>
    public List<string> RevList(string? worktree, string range) =>
        Ok(worktree, "rev-list", range).StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();

    /// <summary>The first lines of the commits of a range, newest first.</summary>
    public List<string> Subjects(string range) =>
        Ok(null, "log", "--format=%s", range).StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Msg.Subject).ToList();

    /// <summary>
    /// How every replay merges. The histogram diff lines the two sides up on the lines that matter
    /// rather than on the braces and blank lines C++ repeats, so fewer commits stop on a conflict that
    /// was only two functions ending the same way, and the ones that do stop hold a smaller one.
    /// </summary>
    static readonly string[] RebaseMergeOptions = ["-X", "diff-algorithm=histogram"];

    /// <summary>Replays the commits after upstream onto newBase and puts the branch there. Nothing to replay just moves it.</summary>
    public ProcResult RebaseOnto(string worktree, string newBase, string upstream, string branch) =>
        Run(worktree, ["rebase", .. RebaseMergeOptions, "--onto", newBase, upstream, branch]);

    /// <summary>
    /// Takes the changes of these commits back out, into the worktree and the index, without committing.
    /// The caller commits, so a run of reverts becomes one commit that says what it undid.
    /// </summary>
    public ProcResult RevertNoCommit(string worktree, IEnumerable<string> shas)
    {
        var a = new List<string> { "revert", "--no-commit", "--no-edit" };
        a.AddRange(shas);
        return Run(worktree, a);
    }

    /// <summary>
    /// Who last changed each line of a file, and which line it was in the commit that changed it. That
    /// original line number is what lets a line traced back to a snapshot be looked up in svn's answer
    /// for the same file, without diffing the two by hand.
    /// </summary>
    public List<GitBlameLine> BlamePorcelain(string worktree, string relPath)
    {
        var r = Run(worktree, "blame", "--line-porcelain", "--", relPath);
        return r.Ok ? ParseBlame(r.StdOut) : new();
    }

    /// <summary>What git blame --line-porcelain wrote, one entry per line of the file.</summary>
    public static List<GitBlameLine> ParseBlame(string stdout)
    {
        var res = new List<GitBlameLine>();
        string sha = "", author = "", date = "", summary = "";
        var original = 0;
        var number = 0;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            // The content line is the only one that starts with a tab, and it ends each entry.
            if (line[0] == '\t')
            {
                res.Add(new GitBlameLine(number, original, sha, author, date, summary, line[1..]));
                continue;
            }
            // "<sha> <original line> <final line> [<lines in this group>]" opens every entry.
            if (line.Length > 40 && Uri.IsHexDigit(line[0]) && line[40] == ' ')
            {
                var p = line.Split(' ');
                sha = p[0];
                original = p.Length > 1 && int.TryParse(p[1], out var o) ? o : 0;
                number = p.Length > 2 && int.TryParse(p[2], out var f) ? f : res.Count + 1;
                author = date = summary = "";
                continue;
            }
            if (line.StartsWith("author ", StringComparison.Ordinal)) author = line[7..];
            else if (line.StartsWith("summary ", StringComparison.Ordinal)) summary = line[8..];
            else if (line.StartsWith("author-time ", StringComparison.Ordinal)
                     && long.TryParse(line[12..], out var when))
                date = DateTimeOffset.FromUnixTimeSeconds(when).ToString("yyyy-MM-dd");
        }
        return res;
    }

    /// <summary>Puts the worktree back the way it was when a revert did not apply, or was not wanted.</summary>
    public void RevertAbort(string worktree)
    {
        // "revert --abort" only works while git thinks a revert is in progress; the reset covers the
        // rest, including a revert that applied and is only sitting in the index.
        Run(worktree, "revert", "--abort");
        Run(worktree, "reset", "-q", "--hard", "HEAD");
    }

    /// <summary>
    /// Stores the files as blobs and names them. Inside a git checkout, given as worktree, they go through
    /// its tunnel and so through the clone's own line-ending rules, the way its git would store them;
    /// everywhere else the bytes go in as they are.
    /// </summary>
    public List<string> HashObjects(IEnumerable<string> files, string? worktree = null)
    {
        var list = files.ToList();
        if (list.Count == 0) return new();
        var stdin = Encoding.UTF8.GetBytes(string.Join("\n", list) + "\n");
        var r = TunnelOf(worktree) != null
            ? Run(worktree, ["hash-object", "-w", "--stdin-paths"], stdin).EnsureOk()
            : Run(null, ["hash-object", "-w", "--no-filters", "--stdin-paths"], stdin).EnsureOk();
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
    }

    /// <summary>What git would call these files, without writing anything into the store. Answers whether a
    /// file on disk still holds what a tree says it held.</summary>
    public Dictionary<string, string> HashFiles(IEnumerable<string> absolutePaths, string? worktree = null)
    {
        var list = absolutePaths.ToList();
        var res = new Dictionary<string, string>(StringComparer.Ordinal);
        if (list.Count == 0) return res;
        var stdin = Encoding.UTF8.GetBytes(string.Join("\n", list) + "\n");
        // A git checkout's files are what its own git would store only after its line-ending rules, so
        // they are hashed in its tunnel, through them. Everywhere else git never changes bytes.
        if (TunnelOf(worktree) != null)
        {
            var t = Run(worktree, ["hash-object", "--stdin-paths"], stdin);
            if (t.Ok)
            {
                var shas = t.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < shas.Length && i < list.Count; i++) res[list[i]] = shas[i].Trim();
                return res;
            }
        }
        var r = Run(null, ["hash-object", "--no-filters", "--stdin-paths"], stdin);
        if (r.Ok)
        {
            var shas = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < shas.Length && i < list.Count; i++) res[list[i]] = shas[i].Trim();
            return res;
        }
        // One file another process is holding open fails the whole batch, and an empty answer says every
        // file changed. Ask again one at a time, so the one that cannot be read is the only one missing.
        foreach (var file in list)
        {
            var one = Run(null, "hash-object", "--no-filters", PathUtil.Git(file));
            if (one.Ok) res[file] = one.StdOut.Trim();
        }
        return res;
    }

    /// <summary>
    /// Adds these paths to an index of its own. Forced, because a shelf has to be able to hold a file the
    /// ignore rules cover: svn calls it unversioned, the snapshot leaves it out, and it is still the
    /// reader's work. -A, so a path that is gone from disk goes in as a deletion.
    /// </summary>
    public void AddPathsForced(string worktree, IEnumerable<string> relPaths, string? indexFile = null, IEnumerable<string>? exclude = null)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var specs = list.Select(p => ":(literal)" + p);
        if (exclude != null) specs = specs.Concat(exclude.Select(p => ":(exclude,literal)" + p));
        var f = WritePathspecFile(specs);
        try { Run(worktree, ["add", "-A", "-f", "--pathspec-from-file=" + f, "--pathspec-file-nul"], null, IndexEnv(indexFile)).EnsureOk(); }
        finally { File.Delete(f); }
    }

    /// <summary>The size of each of these objects, in one cat-file. An id the store does not have is left out, so the keys also say which ones it has.</summary>
    public Dictionary<string, long> ObjectSizes(IEnumerable<string> shas)
    {
        var res = new Dictionary<string, long>(StringComparer.Ordinal);
        var list = shas.Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0) return res;
        // Inside an operation the reader has every size already; a list it cannot finish goes to git whole.
        if (Reader() is { } reader)
        {
            var answered = true;
            foreach (var sha in list)
            {
                if (!reader.TryContents(sha, out var header, out _, headerOnly: true)) { answered = false; break; }
                // Keyed by the id git names, as %(objectname) is; an object the store lacks has no size.
                if (header is { } h) res[h.Oid] = h.Size;
            }
            if (answered) return res;
            res.Clear();
        }
        var r = Run(Store, ["cat-file", "--batch-check=%(objectname) %(objectsize)"], Encoding.UTF8.GetBytes(string.Join("\n", list) + "\n"));
        foreach (var line in r.StdOut.Split('\n'))
        {
            var parts = line.Trim().Split(' ');
            if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)) res[parts[0]] = size;
        }
        return res;
    }

    /// <summary>
    /// What the objects of a commit take in the store and not under any of these, compressed as they
    /// sit: close to the size of the pack a push of it would send to a remote that has the others.
    /// </summary>
    public long DiskUsage(string tip, IEnumerable<string> haves)
    {
        var stdin = tip + "\n" + string.Concat(haves.Distinct(StringComparer.Ordinal).Select(h => "^" + h + "\n"));
        var r = Run(Store, ["rev-list", "--objects", "--disk-usage", "--stdin"], Encoding.UTF8.GetBytes(stdin)).EnsureOk();
        return long.Parse(r.StdOut.Trim(), CultureInfo.InvariantCulture);
    }

    /// <summary>The same as CheckoutPaths, into an index of its own, so the real one is left as it was.</summary>
    public void CheckoutPathsWithIndex(string worktree, string treeish, IEnumerable<string> relPaths, string indexFile)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var f = WritePathspecFile(list.Select(p => ":(literal)" + p));
        try { Run(worktree, ["checkout", treeish, "--pathspec-from-file=" + f, "--pathspec-file-nul"], null, IndexEnv(indexFile)).EnsureOk(); }
        finally { File.Delete(f); }
    }

    /// <summary>One blob, byte for byte, into a file. A merge needs the real bytes, not a decoded string.</summary>
    /// <summary>
    /// A blob as a file of the given worktree would hold it. In a git checkout that is after its
    /// line-ending rules, the way its own git writes the file; everywhere else the bytes are the blob's.
    /// </summary>
    public void BlobToFileAs(string? worktree, string relPath, string sha, string file)
    {
        if (TunnelOf(worktree) == null) { BlobToFile(sha, file); return; }
        Run(worktree, ["cat-file", "--filters", "--path=" + relPath, sha], null, null, false, file).EnsureOk();
    }

    public void BlobToFile(string sha, string file) =>
        Proc.Run(_exe, ["-C", Store, "cat-file", "blob", sha], Store, _log, null, _env, file).EnsureOk();

    /// <summary>
    /// The three way merge itself, written into current. Returns the number of parts it could not settle,
    /// which it leaves as conflict markers, and -1 when it could not run at all. This is what git uses for
    /// a merge and what svn uses for an update, so a file that comes back from a shelf reads like both.
    /// </summary>
    public int MergeFile(string current, string ancestor, string other, string labelCurrent, string labelOther)
    {
        var r = Run(null, ["merge-file", "-L", labelCurrent, "-L", "the file when it was shelved", "-L", labelOther,
            PathUtil.Git(current), PathUtil.Git(ancestor), PathUtil.Git(other)]);
        if (r.ExitCode < 0 || r.ExitCode > 127) return -1;
        return r.ExitCode;
    }

    public List<DiffEntry> DiffNameStatus(string worktree, string from, string to, bool renames = true)
    {
        // Without renames, between two trees of the store, inside an operation: both trees walked on
        // the reader. diff.ignoreSubmodules would have git leave submodules out, so then git answers.
        if (!renames && (worktree == null || worktree == Store) && Reader() is { } reader
            && !Settings().Values.ContainsKey("diff.ignoresubmodules"))
        {
            (string, byte[])? Read(string rev) =>
                reader.TryContents(rev, out var header, out var data) && header is { Type: "tree" } h && data != null ? (h.Oid, data) : null;
            if (TreeDiff.NameStatus(Read, from, to) is { } diff) return diff;
        }
        // A patch that is going to be applied again must not carry rename headers: git apply takes such
        // a file only as a whole, and a shelf is written back file by file.
        var r = Ok(worktree, "diff", "--name-status", "-z", renames ? "-M" : "--no-renames", "--no-color", from, to);
        var tok = r.StdOut.Split('\0');
        var res = new List<DiffEntry>();
        var i = 0;
        while (i < tok.Length)
        {
            var s = tok[i++];
            if (s.Length == 0) break;
            var c = s[0];
            if (c is 'R' or 'C')
            {
                var old = tok[i++];
                var nw = tok[i++];
                res.Add(new DiffEntry(c, PathUtil.Rel(nw), PathUtil.Rel(old)));
            }
            else res.Add(new DiffEntry(c, PathUtil.Rel(tok[i++]), null));
        }
        return res;
    }

    /// <summary>Writes the given paths from a tree-ish into the worktree and its index.</summary>
    public void CheckoutPaths(string worktree, string treeish, IEnumerable<string> relPaths)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var f = WritePathspecFile(list.Select(p => ":(literal)" + p));
        try { Ok(worktree, "checkout", treeish, "--pathspec-from-file=" + f, "--pathspec-file-nul"); }
        finally { File.Delete(f); }
    }

    public List<TreeEntry> LsTree(string treeish, IEnumerable<string>? paths = null, bool recursive = false)
    {
        var list = paths?.ToList();
        if (Reader() is { } reader)
        {
            (string, byte[])? Read(string rev) =>
                reader.TryContents(rev, out var header, out var data) && header is { Type: "tree" } h && data != null ? (h.Oid, data) : null;
            if (TreeListing.List(Read, treeish, list, recursive) is { } listed)
            {
                _log.Cmd("[" + Store + "] git cat-file --batch-command < ls-tree -z" + (recursive ? " -r " : " ") + treeish
                    + (list is { Count: > 0 } ? " -- " + string.Join(" ", list) : ""));
                return listed;
            }
        }
        return LsTreeByGit(treeish, list, recursive);
    }

    /// <summary>The same listing from `git ls-tree`, the way it was always read: outside an operation, and whenever the reader cannot.</summary>
    internal List<TreeEntry> LsTreeByGit(string treeish, IReadOnlyList<string>? paths, bool recursive)
    {
        var a = new List<string> { "ls-tree", "-z" };
        if (recursive) a.Add("-r");
        a.Add(treeish);
        if (paths != null) { a.Add("--"); a.AddRange(paths); }
        var r = Ok(null, a.ToArray());
        var res = new List<TreeEntry>();
        foreach (var line in r.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var meta = line[..tab].Split(' ');
            res.Add(new TreeEntry(meta[0], meta[1], meta[2], line[(tab + 1)..]));
        }
        return res;
    }

    public List<TreeEntry> LsTreeChildren(string treeish, string dirRel) =>
        dirRel.Length == 0 ? LsTree(treeish) : LsTree(treeish, [dirRel + "/"]);

    /// <summary>Exact tree entries in bounded argument batches, without scanning unrelated subtrees.</summary>
    public List<TreeEntry> EntriesAt(string treeish, IEnumerable<string> paths)
    {
        var result = new List<TreeEntry>();
        var batch = new List<string>(); var length = 0;
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            if (batch.Count > 0 && length + path.Length + 3 > 8000) Flush();
            batch.Add(path); length += path.Length + 3;
        }
        Flush();
        return result;

        void Flush()
        {
            if (batch.Count == 0) return;
            var wanted = batch.ToHashSet(StringComparer.Ordinal);
            result.AddRange(LsTree(treeish, batch).Where(e => wanted.Contains(e.Path)));
            batch.Clear(); length = 0;
        }
    }

    // ---- worktree state ----

    public bool IsClean(string worktree) => DirtyCount(worktree) == 0;

    /// <summary>
    /// How many tracked files are changed and not committed. Untracked files do not count, the same
    /// way they do not stop a push; this is the number the overview puts on the card.
    /// </summary>
    public int DirtyCount(string worktree) => StatusEntries(worktree, untracked: false).Count;

    public bool IsAncestor(string a, string b) => Run(null, "merge-base", "--is-ancestor", a, b).ExitCode == 0;
    public int CountCommits(string from, string to) => int.Parse(Out(null, "rev-list", "--count", from + ".." + to));
    public string LogBodies(string from, string to) => Ok(null, "log", "--reverse", "--format=%B", from + ".." + to).StdOut;

    public ProcResult Rebase(string worktree, string onto) => Run(worktree, ["rebase", .. RebaseMergeOptions, onto]);
    public void RebaseAbort(string worktree) => Run(worktree, "rebase", "--abort").EnsureOk();
    public ProcResult RebaseContinue(string worktree) => Run(worktree, "rebase", "--continue");

    /// <summary>Drops the commit the rebase stopped on and goes on with the ones after it.</summary>
    public ProcResult RebaseSkip(string worktree) => Run(worktree, "rebase", "--skip");

    /// <summary>
    /// Every commit this branch has pointed at in this store, newest first, out of its reflog. A rebase, a
    /// squash and an amend all leave the commit they replaced in here, which is what says a copy somewhere
    /// else holds an older state of this branch rather than somebody else's work. Empty when git kept no
    /// log for it, and then nothing is claimed from it either.
    /// </summary>
    public List<string> BranchWas(string branch)
    {
        var r = Run(null, "reflog", "show", "--format=%H", "refs/heads/" + branch);
        return r.Ok
            ? r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList()
            : new List<string>();
    }

    /// <summary>During a rebase HEAD is detached. This gives the branch the rebase works on.</summary>
    public string? RebaseHeadName(string worktree)
    {
        foreach (var dir in new[] { "rebase-merge", "rebase-apply" })
        {
            var p = GitPath(worktree, dir + "/head-name");
            if (!File.Exists(p)) continue;
            var name = File.ReadAllText(p).Trim();
            return name.StartsWith("refs/heads/") ? name[11..] : name;
        }
        return null;
    }

    /// <summary>The branch, also in the middle of a rebase.</summary>
    public string BranchOrRebaseHead(string worktree) =>
        HeadBranch(worktree) ?? RebaseHeadName(worktree) ?? throw new SgException("not on a branch: " + worktree);

    // ---- conflicts ----

    public List<string> ConflictedFiles(string worktree) =>
        Ok(worktree, "diff", "--name-only", "--diff-filter=U", "-z").StdOut
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(PathUtil.Rel).ToList();

    /// <summary>
    /// Stage 1 is the common base, 2 is "ours" and 3 is "theirs". Which side is which depends on the
    /// replay: during a rebase ours is the snapshot and theirs is the branch commit being replayed,
    /// during an import ours is the branch as it stands and theirs is the patch coming in.
    /// </summary>
    public string ShowStage(string worktree, int stage, string path)
    {
        var r = Run(worktree, "show", $":{stage}:{path}");
        return r.Ok ? r.StdOut : "";
    }

    /// <summary>
    /// The same, byte for byte: every byte of the blob as one Latin-1 char, so a BOM and the line endings
    /// are there to read and compare, where a decoded string has had its BOM eaten by the reader.
    /// </summary>
    /// <remarks>Null when the index holds no such stage, which is how a file one side deleted looks.</remarks>
    public string? ShowStageRaw(string worktree, int stage, string path)
    {
        var tmp = Path.GetTempFileName();
        try
        {
            var r = Run(worktree, ["show", $":{stage}:{path}"], stdoutToFile: tmp);
            return r.Ok ? File.ReadAllText(tmp, Encoding.Latin1) : null;
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>Resolves conflicts by taking one whole side of them. ShowStage says which side is which.</summary>
    /// <summary>
    /// Settles files in conflict with one side's version. A side that deleted the file has no version
    /// to check out - git's checkout --ours/--theirs refuses it - and taking that side means deleting
    /// the file too, so those go through git rm instead.
    /// </summary>
    public void TakeSide(string worktree, IEnumerable<string> relPaths, bool ours)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var stages = UnmergedStages(worktree);
        var wanted = ours ? 2 : 3;
        var gone = list.Where(p => stages.TryGetValue(p, out var s) && !s.Contains(wanted)).ToList();
        var take = list.Except(gone, StringComparer.Ordinal).ToList();
        if (take.Count > 0)
        {
            var f = WritePathspecFile(take.Select(p => ":(literal)" + p));
            try
            {
                Run(worktree, ["checkout", ours ? "--ours" : "--theirs", "--pathspec-from-file=" + f, "--pathspec-file-nul"]).EnsureOk();
                Run(worktree, ["add", "--pathspec-from-file=" + f, "--pathspec-file-nul"]).EnsureOk();
            }
            finally { File.Delete(f); }
        }
        if (gone.Count > 0)
        {
            var f = WritePathspecFile(gone.Select(p => ":(literal)" + p));
            try { Run(worktree, ["rm", "-q", "-f", "--pathspec-from-file=" + f, "--pathspec-file-nul"]).EnsureOk(); }
            finally { File.Delete(f); }
        }
    }

    /// <summary>The stages git holds for each file in conflict: 1 the base, 2 ours, 3 theirs.</summary>
    public Dictionary<string, HashSet<int>> UnmergedStages(string worktree)
    {
        var res = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var line in Out(worktree, "ls-files", "-u", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // "<mode> <sha> <stage>\t<path>"
            var tab = line.IndexOf('\t');
            if (tab < 0) continue;
            var meta = line[..tab].Split(' ');
            if (meta.Length < 3 || !int.TryParse(meta[2], out var stage)) continue;
            var path = line[(tab + 1)..];
            if (!res.TryGetValue(path, out var set)) res[path] = set = new HashSet<int>();
            set.Add(stage);
        }
        return res;
    }

    public void MarkResolved(string worktree, IEnumerable<string> relPaths) => AddPaths(worktree, relPaths);

    /// <summary>
    /// Which replay this worktree stopped in the middle of, if any. git keeps a rebase and an "am" in
    /// the same rebase-apply folder, and only the "applying" file inside it tells them apart, so that
    /// file is what gets asked. A modern rebase writes rebase-merge instead; the older backend still
    /// writes rebase-apply, and both of those are a rebase.
    /// </summary>
    public Replay ReplayInProgress(string worktree)
    {
        if (File.Exists(GitPath(worktree, Path.Combine("rebase-apply", "applying")))) return Replay.Import;
        foreach (var name in new[] { "rebase-merge", "rebase-apply" })
            if (Directory.Exists(GitPath(worktree, name))) return Replay.Rebase;
        return Replay.None;
    }

    /// <summary>Anything half done is in the way of the same things, so every refusal asks this one question.</summary>
    public bool RebaseInProgress(string worktree) => ReplayInProgress(worktree) != Replay.None;

    /// <summary>
    /// How far a stopped replay got, read out of the folder git left behind. A rebase names the commit
    /// it is on and how many are left; a patch series names its place in the series, which is the
    /// number a person waits to see move. Zeroes and an empty subject when git wrote nothing to read.
    /// </summary>
    public ReplayProgress Progress(string worktree)
    {
        var kind = ReplayInProgress(worktree);
        if (kind == Replay.None) return new ReplayProgress(0, 0, "");
        var dir = Directory.Exists(GitPath(worktree, "rebase-apply")) ? "rebase-apply" : "rebase-merge";
        var series = dir == "rebase-apply";
        return new ReplayProgress(
            Number(worktree, Path.Combine(dir, series ? "next" : "msgnum")),
            Number(worktree, Path.Combine(dir, series ? "last" : "end")),
            StoppedSubject(worktree, dir));
    }

    int Number(string worktree, string name) =>
        int.TryParse(ReadGitFile(worktree, name).Trim(), out var n) ? n : 0;

    /// <summary>
    /// The whole message of the commit or patch the replay stopped on, for whoever has to work out what
    /// it meant to do. Empty when git wrote nothing to read.
    /// </summary>
    public string StoppedMessage(string worktree)
    {
        var kind = ReplayInProgress(worktree);
        if (kind == Replay.None) return "";
        var dir = Directory.Exists(GitPath(worktree, "rebase-apply")) ? "rebase-apply" : "rebase-merge";
        foreach (var name in new[] { "message", "final-commit", "msg-clean" })
        {
            var text = ReadGitFile(worktree, Path.Combine(dir, name)).Trim();
            if (text.Length > 0) return text;
        }
        var at = Number(worktree, Path.Combine(dir, "next"));
        if (at <= 0) return "";
        // A patch file: the subject is a header and the body follows the blank line, up to the diff.
        var subject = "";
        var body = new StringBuilder();
        var inBody = false;
        foreach (var raw in ReadGitFile(worktree, Path.Combine(dir, at.ToString("D4"))).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!inBody)
            {
                if (line.StartsWith("Subject: ", StringComparison.Ordinal)) subject = line[9..].Trim();
                else if (line.Length == 0 && subject.Length > 0) inBody = true;
                continue;
            }
            if (line == "---" || line.StartsWith("diff --git ", StringComparison.Ordinal)) break;
            body.AppendLine(line);
        }
        return (subject + "\n\n" + body.ToString().Trim()).Trim();
    }

    /// <summary>
    /// The subject of the commit or patch the replay stopped on. git writes the message it was about to
    /// use beside the counters, under one of a few names depending on the backend; when none of them is
    /// there the numbered patch file still carries the header.
    /// </summary>
    string StoppedSubject(string worktree, string dir)
    {
        foreach (var name in new[] { "msg-clean", "final-commit", "message" })
        {
            var first = ReadGitFile(worktree, Path.Combine(dir, name))
                .Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
            if (first.Length > 0) return first;
        }
        var at = Number(worktree, Path.Combine(dir, "next"));
        if (at <= 0) return "";
        foreach (var line in ReadGitFile(worktree, Path.Combine(dir, at.ToString("D4"))).Split('\n'))
        {
            if (line.StartsWith("Subject: ", StringComparison.Ordinal)) return line[9..].Trim();
            if (line.Trim().Length == 0) break;
        }
        return "";
    }

    string ReadGitFile(string worktree, string name)
    {
        try
        {
            var p = GitPath(worktree, name);
            return File.Exists(p) ? File.ReadAllText(p) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    public void ResetHard(string worktree, string? target = null)
    {
        if (target == null) Ok(worktree, "reset", "--hard", "-q");
        else Ok(worktree, "reset", "--hard", "-q", target);
    }

    /// <summary>git reset --keep: moves like --hard but keeps local edits, and refuses (false) when one is in the way.</summary>
    public bool ResetKeep(string worktree, string target) => Run(worktree, "reset", "--keep", "-q", target).Ok;

    public void SparseSetCone(string worktree, IEnumerable<string> dirs)
    {
        var a = new List<string> { "sparse-checkout", "set", "--cone" };
        a.AddRange(dirs);
        Ok(worktree, a.ToArray());
    }

    public string Editor()
    {
        var r = Run(null, "var", "GIT_EDITOR");
        return r.Ok ? r.StdOut.Trim() : "notepad";
    }

    // ---- reading for the GUI ----

    /// <summary>git status --porcelain: X is the index column, Y the worktree column, "??" is untracked.</summary>
    public List<StatusEntry> StatusEntries(string worktree, bool untracked = true) => Status(worktree, untracked).Entries;

    /// <summary>
    /// The status and the branch it belongs to, from one git process. On a checkout of this size the
    /// status walk is the slow part of every refresh, and asking for the branch name separately paid
    /// for a second walk of the same index.
    /// </summary>
    public StatusSnapshot Status(string worktree, bool untracked = true)
    {
        // Untracked files the way git's untracked cache holds them, a new folder as the folder: git keeps
        // that cache for the mode the config names, normal unless set, and -uall walked every folder of the
        // checkout on every call. The folders are opened afterwards, into the files -uall would list.
        var status = Status(worktree, untracked ? "normal" : "no", out var folders);
        if (folders.Count == 0) return status;
        if (folders.Count > FoldersOpened) return Status(worktree, "all", out _);
        var inside = FilesIn(folders, a => Run(worktree, a));
        var opened = new List<StatusEntry>();
        foreach (var e in status.Entries)
        {
            if (!e.Untracked || !folders.Contains(e.Path + "/")) opened.Add(e);
            else if (inside.TryGetValue(e.Path + "/", out var files)) opened.AddRange(files.Select(f => new StatusEntry("?", "?", PathUtil.Rel(f), null)));
        }
        return new StatusSnapshot(status.Branch, opened);
    }

    /// <summary>Past this many new folders, a status asks -uall itself rather than name them all on one command line.</summary>
    internal const int FoldersOpened = 200;

    /// <summary>
    /// The files in the untracked folders a normal-mode status named - "dir/", with the slash - keyed by the
    /// folder, as -uall lists them: one ls-files over those folders only, with the same ignore rules.
    /// </summary>
    internal static Dictionary<string, List<string>> FilesIn(IReadOnlySet<string> folders, Func<IEnumerable<string>, ProcResult> run)
    {
        var inside = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var r = run(["ls-files", "-z", "--others", "--exclude-standard", "--full-name", "--", .. folders.Select(f => ":(top,literal)" + f)]).EnsureOk();
        foreach (var file in r.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // The folders never hold one another, so the one a file is in is the first of its parents named.
            for (var slash = file.IndexOf('/'); slash >= 0; slash = file.IndexOf('/', slash + 1))
                if (folders.Contains(file[..(slash + 1)]))
                {
                    (inside.TryGetValue(file[..(slash + 1)], out var list) ? list : inside[file[..(slash + 1)]] = []).Add(file);
                    break;
                }
        }
        return inside;
    }

    /// <summary>One git status in the given untracked mode, and the untracked folders it named as folders.</summary>
    StatusSnapshot Status(string worktree, string untrackedMode, out HashSet<string> folders)
    {
        folders = new HashSet<string>(StringComparer.Ordinal);
        var r = Ok(worktree, "status", "--porcelain=v1", "-b", "-z", "--untracked-files=" + untrackedMode);
        var tok = r.StdOut.Split('\0');
        var res = new List<StatusEntry>();
        string? branch = null;
        var i = 0;
        // With -b the first record is "## <branch>", or "## <branch>...<upstream> [ahead N]", or
        // "## HEAD (no branch)" when nothing is checked out by name.
        if (tok.Length > 0 && tok[0].StartsWith("## ", StringComparison.Ordinal))
        {
            var head = tok[0][3..];
            var dots = head.IndexOf("...", StringComparison.Ordinal);
            if (dots >= 0) head = head[..dots];
            branch = head.Trim();
            if (branch.StartsWith("HEAD (", StringComparison.Ordinal)) branch = null;
            i = 1;
        }
        while (i < tok.Length)
        {
            var s = tok[i++];
            if (s.Length < 4) break;
            var x = s[0].ToString();
            var y = s[1].ToString();
            var path = PathUtil.Rel(s[3..]);
            string? old = null;
            if (x is "R" or "C") old = PathUtil.Rel(tok[i++]);
            // A repository inside the checkout is named as a folder by -uall too, and opens into itself.
            if (x == "?" && s.EndsWith('/') && untrackedMode == "normal") folders.Add(path + "/");
            res.Add(new StatusEntry(x, y, path, old));
        }
        return new StatusSnapshot(branch, res);
    }

    /// <summary>The identity, parents and whole message of HEAD in one read.</summary>
    public HeadSummary HeadSummary(string worktree)
    {
        var r = Run(worktree, "log", "-1", "--format=%H%x1f%P%x1f%B", "HEAD");
        if (!r.Ok) return new HeadSummary("", "");
        var p = r.StdOut.Split('\x1f', 3);
        return new HeadSummary(p.Length > 1 ? p[1].Trim() : "", p.Length > 2 ? p[2].TrimEnd() : "") { Sha = p[0].Trim() };
    }

    /// <summary>
    /// Lines added and removed per file, without the file contents. This is what the numbers beside
    /// each row of a commit list need, and it is a fraction of the cost of the patch they used to
    /// be counted from: on a monorepo this size that patch is tens of megabytes and these are a few hundred bytes.
    /// </summary>
    public Dictionary<string, DiffStats.Count> NumStat(string worktree, string from, string? to = null)
    {
        var a = new List<string> { "diff", "--numstat", "--no-color", "--no-ext-diff", "-M", from };
        if (to != null) a.Add(to);
        var r = Run(worktree, a);
        var res = new Dictionary<string, DiffStats.Count>(StringComparer.OrdinalIgnoreCase);
        if (!r.Ok) return res;
        foreach (var raw in r.StdOut.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            // A binary file is reported as "-\t-\tpath"; it has no line counts, so it counts as zero.
            var added = int.TryParse(parts[0], out var na) ? na : 0;
            var removed = int.TryParse(parts[1], out var nr) ? nr : 0;
            // A rename is "old => new", or "dir/{old => new}/rest". The name a row wears is the new one.
            res[PathUtil.Rel(NewSideOf(parts[2]))] = new DiffStats.Count(added, removed);
        }
        return res;
    }

    /// <summary>The path a renamed file has now, out of the shorthand --numstat writes for one.</summary>
    static string NewSideOf(string path)
    {
        var open = path.IndexOf('{');
        var arrow = path.IndexOf(" => ", StringComparison.Ordinal);
        if (arrow < 0) return path;
        if (open < 0 || open > arrow) return path[(arrow + 4)..];
        var close = path.IndexOf('}', arrow);
        if (close < 0) return path[(arrow + 4)..];
        return path[..open] + path[(arrow + 4)..close] + path[(close + 1)..];
    }

    /// <summary>Content of a path at a revision, as text. Empty when the path is not there. NUL bytes mean binary.</summary>
    public string ShowText(string rev, string path) => ShowTextIn(null, rev, path);

    /// <summary>
    /// The same, read where the revision means what the caller thinks it means. HEAD is a different
    /// commit in every worktree, so anything but a sha has to name the folder it is read from.
    /// </summary>
    public string ShowTextIn(string? cwd, string rev, string path)
    {
        var r = Run(cwd, "show", rev + ":" + PathUtil.Rel(path));
        return r.Ok ? r.StdOut : "";
    }

    /// <summary>The content of a path as the index holds it: what a commit would take for it right now.</summary>
    public string ShowIndexText(string worktree, string path)
    {
        var r = Run(worktree, "show", ":" + PathUtil.Rel(path));
        return r.Ok ? r.StdOut : "";
    }

    public string UnifiedDiff(string worktree, string from, string? to, string? path = null)
    {
        var a = new List<string> { "diff", "--no-color", "-M", from };
        if (to != null) a.Add(to);
        if (path != null) { a.Add("--"); a.Add(path); }
        var r = Run(worktree, a);
        return r.Ok ? r.StdOut : r.StdErr;
    }

    // ---- carrying a branch to another machine ----

    /// <summary>
    /// The commits in a range, one patch file each, named so that sorting them by name is the order
    /// they must be replayed in. --keep-subject leaves every subject exactly as its commit has it, so
    /// one that starts with a bracket is not read as a "[PATCH]" tag at the far end. --full-index names
    /// the blob each change starts from, which is what lets the far end merge rather than only apply.
    /// </summary>
    public List<string> FormatPatch(string worktree, string range, string outDir)
    {
        Directory.CreateDirectory(outDir);
        Ok(worktree, "format-patch", "--keep-subject", "--binary", "--full-index", "--no-signature", "-o", outDir, range);
        return Directory.GetFiles(outDir, "*.patch").OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Packs the objects named on stdin into "&lt;baseName&gt;-&lt;hash&gt;.pack", and answers the file it wrote.
    /// git writes the pack itself rather than handing it back down a pipe, because everything this
    /// class reads from a process it reads as UTF-8 text and a pack is not text.
    /// </summary>
    public string PackObjects(IEnumerable<string> ids, string baseName)
    {
        var list = ids.Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0) throw new SgException("nothing to pack");
        var r = Run(Store, ["pack-objects", "-q", baseName], Encoding.UTF8.GetBytes(string.Join("\n", list) + "\n")).EnsureOk();
        var hash = r.StdOut.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
        var pack = baseName + "-" + hash + ".pack";
        if (hash.Length == 0 || !File.Exists(pack)) throw new SgException("git pack-objects wrote no pack");
        return pack;
    }

    /// <summary>
    /// Reads a pack into the store as loose objects. Nothing points at them, which is the point: they
    /// are the versions a three way merge starts from, and without them git can only apply a patch
    /// whose base it already has, which a machine that never saw this branch does not.
    /// </summary>
    public void UnpackObjects(string packFile) =>
        Run(Store, ["unpack-objects", "-q"], File.ReadAllBytes(packFile)).EnsureOk();

    /// <summary>
    /// Replays a patch series onto the branch that is checked out, merging where the base has moved.
    /// --keep-non-patch is the other half of format-patch --keep-subject. asUser so the commits are
    /// made by whoever is importing; each patch carries its own author and that is kept.
    ///
    /// The whole series goes in one call. git splits it into its own folder before it applies the
    /// first one, so a run that stops in the middle still knows about the patches after it, and
    /// carrying on finishes them. Handing them over one at a time meant a stop was the end of the
    /// series, and the only way out of it was to throw the rest away.
    /// </summary>
    public ProcResult ApplyMailbox(string worktree, IEnumerable<string> patchFiles)
    {
        var args = new List<string> { "am", "--3way", "--keep-non-patch", "--keep-cr", "--quoted-cr=nowarn" };
        args.AddRange(patchFiles);
        return Run(worktree, args, asUser: true);
    }

    /// <summary>
    /// Nothing is staged: the index holds exactly what HEAD holds. During a replay that means the step
    /// has nothing to commit, which is what tells a patch that would not apply at all apart from one
    /// whose conflicts have all been resolved. Both look the same from the conflict list, which is empty.
    /// </summary>
    public bool NothingStaged(string worktree) => Run(worktree, "diff", "--cached", "--quiet").ExitCode == 0;

    /// <summary>The patch a stopped series is standing on, as git kept it. Null when there is none to read.</summary>
    public string? StoppedPatchFile(string worktree)
    {
        var p = GitPath(worktree, Path.Combine("rebase-apply", "patch"));
        return File.Exists(p) ? p : null;
    }

    /// <summary>
    /// Applies what of a patch still fits and writes the rest beside each file as "&lt;name&gt;.rej".
    /// The way on from a patch git will not take at all: the hunks that land are in the working tree to
    /// read, and the ones that did not are there in full to put in by hand. Nothing is staged by it,
    /// because half a patch is not a thing to commit without looking at it first.
    /// </summary>
    public ProcResult ApplyReject(string worktree, string patchFile) =>
        Run(worktree, ["apply", "--reject", "--verbose", patchFile]);

    /// <summary>
    /// Commits what is staged for the patch that stopped, then goes on to the rest of the series.
    /// asUser for the same reason applying it was: the person importing owns the commit.
    /// </summary>
    public ProcResult ContinueMailbox(string worktree) => Run(worktree, ["am", "--continue"], asUser: true);

    /// <summary>Drops the patch that stopped and goes on with the ones after it.</summary>
    public ProcResult SkipMailbox(string worktree) => Run(worktree, ["am", "--skip"], asUser: true);

    /// <summary>Puts back what a stopped series left behind, all of it, so the branch is usable again.</summary>
    public void AbortMailbox(string worktree) => Run(worktree, "am", "--abort").EnsureOk();

    /// <summary>
    /// The blob each of these paths held at a commit, in one cat-file rather than one process each:
    /// a branch that touched a hundred files would otherwise cost a hundred git runs. A path the
    /// commit does not have is left out, which is exactly what a file the branch added looks like.
    /// </summary>
    public List<string> BlobIdsAt(string rev, IEnumerable<string> paths)
    {
        var list = paths.Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0) return new List<string>();
        var stdin = string.Join("\n", list.Select(p => rev + ":" + p)) + "\n";
        var r = Run(Store, ["cat-file", "--batch-check=%(objectname) %(objecttype)"], Encoding.UTF8.GetBytes(stdin));
        if (!r.Ok) return new List<string>();
        var ids = new List<string>();
        foreach (var line in r.StdOut.Split('\n'))
        {
            var parts = line.Trim().Split(' ');
            if (parts.Length == 2 && parts[1] == "blob" && parts[0].Length >= 40) ids.Add(parts[0]);
        }
        return ids;
    }

    /// <summary>The whole patch of one commit, also for a root commit.</summary>
    public string CommitPatch(string sha)
    {
        var r = Run(null, "show", "--format=", "--no-color", "-M", sha);
        return r.Ok ? r.StdOut : r.StdErr;
    }

    public List<LogEntry> Log(string worktree, string range, int limit)
    {
        var r = Run(worktree, "log", "--format=%H%x1f%an%x1f%ad%x1f%s", "--date=short", "-n", limit.ToString(), range);
        if (!r.Ok) return new();
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\x1f'))
            .Where(p => p.Length >= 4)
            .Select(p => new LogEntry(p[0], p[1], p[2], Msg.Subject(p[3])))
            .ToList();
    }

    public CommitDetails Details(string sha)
    {
        var r = Ok(null, "show", "-s", "--format=%H%x1f%an%x1f%ae%x1f%ad%x1f%P%x1f%B", "--date=iso", sha);
        var p = r.StdOut.Split('\x1f');
        return p.Length >= 6
            ? new CommitDetails(p[0].Trim(), p[1], p[2], p[3], p[4].Trim(), Msg.Body(p[5]))
            : new CommitDetails(sha, "", "", "", "", r.StdOut);
    }

    public List<DiffEntry> ShowNameStatus(string sha)
    {
        var r = Ok(null, "show", "--name-status", "-z", "--format=", "-M", "--no-color", sha);
        return ParseNameStatus(r.StdOut);
    }

    static List<DiffEntry> ParseNameStatus(string text)
    {
        var tok = text.Split('\0');
        var res = new List<DiffEntry>();
        var i = 0;
        while (i < tok.Length)
        {
            var s = tok[i++];
            if (s.Length == 0) continue;
            var c = s[0];
            if (c is 'R' or 'C')
            {
                if (i + 1 >= tok.Length) break;
                var old = tok[i++];
                var nw = tok[i++];
                res.Add(new DiffEntry(c, PathUtil.Rel(nw), PathUtil.Rel(old)));
            }
            else if (i < tok.Length) res.Add(new DiffEntry(c, PathUtil.Rel(tok[i++]), null));
        }
        return res;
    }

    // ---- writing for the GUI, under the user's own git identity ----

    public void AddPaths(string worktree, IEnumerable<string> relPaths)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var f = WritePathspecFile(list.Select(p => ":(literal)" + p));
        try { Run(worktree, ["add", "-A", "--pathspec-from-file=" + f, "--pathspec-file-nul"]).EnsureOk(); }
        finally { File.Delete(f); }
    }

    public string CommitAsUser(string worktree, string message)
    {
        Run(worktree, ["commit", "-q", "-F", "-"], Encoding.UTF8.GetBytes(message), null, asUser: true).EnsureOk();
        return HeadSha(worktree);
    }

    // ---- the index, so a commit can hold part of a file ----

    /// <summary>HEAD against the index: what is staged and would go in a commit as it stands.</summary>
    public string DiffStaged(string worktree, string? path = null) => DiffFor(worktree, path, cached: true);

    /// <summary>The index against the working tree: what is changed and not staged yet.</summary>
    public string DiffUnstaged(string worktree, string? path = null) => DiffFor(worktree, path, cached: false);

    string DiffFor(string worktree, string? path, bool cached)
    {
        // No rename detection: these patches are fed back to git apply, and a rename header makes a
        // patch that only applies as a whole. Three lines of context is what git add --patch uses.
        var a = new List<string> { "diff", "--no-color", "--no-ext-diff", "--no-renames", "-U3" };
        if (cached) a.Add("--cached");
        if (path != null) { a.Add("--"); a.Add(path); }
        var r = Run(worktree, a);
        return r.Ok ? r.StdOut : r.StdErr;
    }

    /// <summary>
    /// Feeds a patch to git apply. cached writes it to the index and leaves the working tree alone, which
    /// is how one block is staged; reverse takes it away again. Throws with git's own words when it will
    /// not apply, which is what happens when the file moved on since the diff was read.
    /// </summary>
    public void ApplyPatch(string worktree, string patch, bool cached, bool reverse)
    {
        if (patch.Length == 0) return;
        if (patch.Contains('\uFFFD'))
            throw new SgException("this file is not UTF-8, so a single block of it cannot be staged without changing the other bytes. Use the whole file instead.");
        var a = new List<string> { "apply", "--recount", "--whitespace=nowarn" };
        if (cached) a.Add("--cached");
        if (reverse) a.Add("--reverse");
        a.Add("-");
        var r = Run(worktree, a, Encoding.UTF8.GetBytes(patch));
        if (!r.Ok)
        {
            var why = (r.StdErr.Trim() + "\n" + r.StdOut.Trim()).Trim();
            throw new SgException("git could not apply the block: " + (why.Length == 0 ? "no reason given" : why.Split('\n')[0]));
        }
    }

    /// <summary>Takes the given paths out of the index, back to what HEAD has. The working tree is untouched.</summary>
    public void Unstage(string worktree, IEnumerable<string> relPaths)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var f = WritePathspecFile(list.Select(p => ":(literal)" + p));
        try { Run(worktree, ["reset", "-q", "HEAD", "--pathspec-from-file=" + f, "--pathspec-file-nul"]).EnsureOk(); }
        finally { File.Delete(f); }
    }

    /// <summary>
    /// Commits exactly these paths and nothing else. A path with something staged goes in as the index has
    /// it, which is how a commit holds only the blocks that were staged; every other path goes in as the
    /// working tree has it. Whatever is staged for a path that is not named stays staged and out of the
    /// commit. amend replaces HEAD instead of adding a commit under it.
    /// </summary>
    public string CommitPathsAsUser(string worktree, IEnumerable<string> relPaths, IEnumerable<string> stagedPaths, string message, bool amend = false)
    {
        var paths = relPaths.Distinct(StringComparer.Ordinal).ToList();
        var staged = new HashSet<string>(stagedPaths, StringComparer.Ordinal);

        // A commit is built in an index of its own, so what the real one holds for the files nobody
        // picked survives it. It starts as a copy, so a picked file's staged blocks are already in.
        var real = GitPath(worktree, "index");
        var temp = GitPath(worktree, "sg-commit-index");
        try
        {
            File.Copy(real, temp, overwrite: true);
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = temp };

            var unpicked = StatusEntries(worktree, untracked: false)
                .Where(e => e.X.Trim().Length > 0 && e.X != "?" && !paths.Contains(e.Path, StringComparer.Ordinal))
                .SelectMany(e => e.OldPath != null ? new[] { e.Path, e.OldPath } : new[] { e.Path })
                .Distinct(StringComparer.Ordinal).ToList();
            if (unpicked.Count > 0) WithPathspec(worktree, unpicked, f =>
                Run(worktree, ["reset", "-q", "HEAD", "--pathspec-from-file=" + f, "--pathspec-file-nul"], null, env).EnsureOk());

            // A picked file with nothing staged goes in as it is on disk. One with staged blocks is
            // already right in the copy, and adding it would drag the rest of the file in with it.
            var whole = paths.Where(p => !staged.Contains(p)).ToList();
            if (whole.Count > 0) WithPathspec(worktree, whole, f =>
                Run(worktree, ["add", "-A", "--pathspec-from-file=" + f, "--pathspec-file-nul"], null, env).EnsureOk());

            var args = new List<string> { "commit", "-q", "--allow-empty", "-F", "-" };
            if (amend) args.Add("--amend");
            Run(worktree, args, Encoding.UTF8.GetBytes(message), env, asUser: true).EnsureOk();
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { /* it goes on the next commit */ }
        }

        // The real index still holds what was staged before the commit. For the files that went in it
        // now says the same as HEAD, so putting those back to HEAD costs nothing and keeps git status right.
        Unstage(worktree, paths);
        return HeadSha(worktree);
    }

    void WithPathspec(string worktree, IEnumerable<string> paths, Action<string> use)
    {
        var f = WritePathspecFile(paths.Select(p => ":(literal)" + p));
        try { use(f); }
        finally { File.Delete(f); }
    }

    /// <summary>Deletes the file and stages the deletion. Used by "delete" on a line of the commit list.</summary>
    public void RemovePaths(string worktree, IEnumerable<string> relPaths)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        WithPathspec(worktree, list, f =>
            Run(worktree, ["rm", "-q", "-f", "-r", "--pathspec-from-file=" + f, "--pathspec-file-nul"]).EnsureOk());
    }

    /// <summary>Throws away changes to tracked paths, staged or not.</summary>
    public void RestoreFromHead(string worktree, IEnumerable<string> relPaths)
    {
        var list = relPaths.ToList();
        if (list.Count == 0) return;
        var f = WritePathspecFile(list.Select(p => ":(literal)" + p));
        try
        {
            // Restore both sides in one operation: staged additions and rename destinations do not
            // exist in HEAD, so resetting first would turn them into unmatched, untracked paths.
            Run(worktree, ["restore", "--source=HEAD", "--staged", "--worktree", "--pathspec-from-file=" + f, "--pathspec-file-nul"]).EnsureOk();
        }
        finally { File.Delete(f); }
    }

    // ---- backups: thin histories and the repository they go to ----

    /// <summary>The tree with nothing in it, written into the store so a commit can point at it.</summary>
    public string EmptyTree() => ObjectWriter.Write(Store, "tree", []);

    // ---- objects written in-process ----

    /// <summary>`git hash-object -w --stdin`: bytes as a blob, with no filters, which is what stdin gets.</summary>
    public string HashBlob(byte[] content) => ObjectWriter.Blob(Store, content);

    /// <summary>
    /// `git mktree`: a tree of these entries. Without missing, every object has to be in the store and
    /// be what its mode says, as mktree checks; inside an operation the reader checks it, outside one git does.
    /// </summary>
    public string MakeTree(IReadOnlyList<TreeEntry> entries, bool missing = false)
    {
        if (ObjectWriter.TreeBytes(entries) is { } bytes && (missing || ObjectsAre(entries.Where(e => e.Type != "commit").Select(e => (e.Sha, e.Type)))))
            return ObjectWriter.Write(Store, "tree", bytes);
        var text = string.Concat(entries.Select(e => $"{e.Mode} {e.Type} {e.Sha}\t{e.Path}\0"));
        return Run(null, missing ? ["mktree", "-z", "--missing"] : ["mktree", "-z"], Encoding.UTF8.GetBytes(text)).EnsureOk().StdOut.Trim();
    }

    /// <summary>Whether each object is in the store with that type, asked of the operation's reader. False outside an operation.</summary>
    bool ObjectsAre(IEnumerable<(string Oid, string Type)> objects)
    {
        if (Reader() is not { } reader) return false;
        foreach (var (oid, type) in objects)
            if (!reader.TryContents(oid, out var header, out _, headerOnly: true) || header?.Type != type) return false;
        return true;
    }

    /// <summary>
    /// commit-tree's commit, written here when git would write exactly this: inside an operation, with
    /// the tree and the parent in the store, and no other encoding asked for in git's config. Signing is
    /// not a reason: commit-tree signs only when told -S, whatever commit.gpgSign says. Null leaves it to git.
    /// </summary>
    string? WriteCommit(string tree, string? parent, string message, ObjectWriter.Ident author, ObjectWriter.Ident committer)
    {
        if (Reader() is null || !PlainCommits()) return null;
        if (!ObjectsAre(parent == null ? [(tree, "tree")] : [(tree, "tree"), (parent, "commit")])) return null;
        if (!FullSha(tree) || parent != null && !FullSha(parent)) return null;
        return ObjectWriter.CommitBytes(tree, parent == null ? [] : [parent], author, committer, message) is { } bytes
            ? ObjectWriter.Write(Store, "commit", bytes) : null;
    }

    /// <summary>No date for commits in the environment, and no i18n.commitEncoding other than UTF-8 in git's config, which commit-tree writes into the commit.</summary>
    bool PlainCommits()
    {
        if (System.Environment.GetEnvironmentVariable("GIT_AUTHOR_DATE") != null || System.Environment.GetEnvironmentVariable("GIT_COMMITTER_DATE") != null)
            return false;
        return !Settings().Values.TryGetValue("i18n.commitencoding", out var said)
            || said.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || said.Equals("utf8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Who wrote a commit and who committed it, both dates in the form git reads back, and its whole message.</summary>
    public CommitIdentity IdentityOf(string sha) => OfCommit("identity ", sha, () =>
        Reader() is { } reader && NoMailmap() && reader.TryContents(sha + "^{commit}", out var header, out var raw) && header is { Type: "commit" }
            && raw != null && CommitText.Identity(raw) is { } read
            ? read : IdentityByGit(sha));

    internal CommitIdentity IdentityByGit(string sha)
    {
        var p = Ok(null, "log", "-1", "--format=%an%x1f%ae%x1f%aI%x1f%cn%x1f%ce%x1f%cI%x1f%B", sha).StdOut.Split('\x1f', 7);
        if (p.Length < 7) throw new SgException("cannot read commit " + sha);
        return new CommitIdentity(p[0], p[1], p[2], p[3], p[4], p[5], p[6]);
    }

    /// <summary>No mailmap in git's config: git log would print the names it maps to, not the commit's own.</summary>
    bool NoMailmap() => !Settings().Values.Keys.Any(k => k.StartsWith("mailmap.", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A commit with every field taken from the caller: author, committer and both dates. The same
    /// inputs make the same sha, which is what lets a thin history be built again on another day and
    /// land on the very objects the remote already holds.
    /// </summary>
    public string CommitTreeExact(string tree, string? parent, string message, CommitIdentity who)
    {
        if (ObjectWriter.Ident.Date(who.AuthorDate) is { } a && ObjectWriter.Ident.Date(who.CommitterDate) is { } c
            && WriteCommit(tree, parent, message, new(who.AuthorName, who.AuthorEmail, a.Seconds, a.Zone),
                new(who.CommitterName, who.CommitterEmail, c.Seconds, c.Zone)) is { } made)
            return made;
        return CommitTreeExactByGit(tree, parent, message, who);
    }

    internal string CommitTreeExactByGit(string tree, string? parent, string message, CommitIdentity who)
    {
        var args = new List<string> { "commit-tree", tree };
        if (parent != null) { args.Add("-p"); args.Add(parent); }
        args.Add("-F"); args.Add("-");
        var env = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = who.AuthorName, ["GIT_AUTHOR_EMAIL"] = who.AuthorEmail, ["GIT_AUTHOR_DATE"] = who.AuthorDate,
            ["GIT_COMMITTER_NAME"] = who.CommitterName, ["GIT_COMMITTER_EMAIL"] = who.CommitterEmail, ["GIT_COMMITTER_DATE"] = who.CommitterDate,
        };
        return Run(null, args, Encoding.UTF8.GetBytes(message), env).EnsureOk().StdOut.Trim();
    }

    /// <summary>Whether the store has the commit. A yes is kept; a no is asked again, since a fetch can bring it.</summary>
    public bool HasCommit(string sha)
    {
        if (FullSha(sha) && _commits.ContainsKey("has " + sha)) return true;
        if (ReadOid(sha + "^{commit}", () => Run(null, "cat-file", "-e", sha + "^{commit}").Ok ? sha : null) == null) return false;
        if (FullSha(sha)) _commits["has " + sha] = sha;
        return true;
    }

    /// <summary>The commits of a range oldest first, along the first parent only: a merge counts as one commit whose change is its whole diff.</summary>
    public List<string> RevListFirstParent(string range) =>
        Ok(null, "rev-list", "--reverse", "--first-parent", range).StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();

    public string? MergeBase(string a, string b)
    {
        var r = Run(null, "merge-base", a, b);
        return r.Ok ? r.StdOut.Trim() : null;
    }

    /// <summary>The blob at each of these paths in a tree-ish, with its mode. Paths the tree does not have are left out.</summary>
    public List<TreeEntry> BlobsAt(string treeish, IEnumerable<string> paths)
    {
        var list = paths.Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0) return new List<TreeEntry>();
        // A handful of paths go on the command line. A branch that touched thousands would blow the line
        // on Windows, so past that the whole tree is listed once and filtered here.
        if (list.Count <= 100) return LsTree(treeish, list, recursive: true).Where(e => e.Type == "blob").ToList();
        var want = new HashSet<string>(list, StringComparer.Ordinal);
        return LsTree(treeish, null, recursive: true).Where(e => e.Type == "blob" && want.Contains(e.Path)).ToList();
    }

    /// <summary>Every ref the repository at a URL advertises, name to sha, in one round trip.</summary>
    public Dictionary<string, string> LsRemote(string url) => new(Remembered("remote " + url, () => ReadRemote(url)), StringComparer.Ordinal);

    Dictionary<string, string> ReadRemote(string url)
    {
        var r = Run(null, "ls-remote", "--refs", url);
        if (!r.Ok) throw new SgException($"cannot reach {url}: {FirstLine(r.StdErr)}");
        var res = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in r.StdOut.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var tab = line.IndexOf('\t');
            if (tab > 0) res[line[(tab + 1)..]] = line[..tab];
        }
        return res;
    }

    /// <summary>
    /// Pushes several refs in one connection, each under its own lease: the sha the remote is expected
    /// to hold, or "" for a ref that must not exist there yet. The answer is per ref, read from
    /// --porcelain, so one branch another machine wrote does not stop the rest. A null source deletes.
    /// </summary>
    public Dictionary<string, PushRefResult> PushRefs(string url, IEnumerable<PushRef> refs, bool force)
    {
        var list = refs.ToList();
        var res = new Dictionary<string, PushRefResult>(StringComparer.Ordinal);
        if (list.Count == 0) return res;
        var args = new List<string> { "push", "--porcelain", "--no-verify" };
        if (force) args.Add("--force");
        else foreach (var p in list) args.Add("--force-with-lease=" + p.Dst + ":" + (p.Lease ?? ""));
        args.Add(url);
        foreach (var p in list) args.Add((p.Src ?? "") + ":" + p.Dst);
        var r = Run(null, args);
        foreach (var raw in r.StdOut.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 3 || line[1] != '\t') continue;
            var flag = line[0];
            var rest = line[2..];
            var tab = rest.IndexOf('\t');
            var spec = tab < 0 ? rest : rest[..tab];
            var summary = tab < 0 ? "" : rest[(tab + 1)..];
            var colon = spec.LastIndexOf(':');
            var dst = colon < 0 ? spec : spec[(colon + 1)..];
            res[dst] = new PushRefResult(flag != '!', flag, summary);
        }
        if (!r.Ok && res.Count == 0) throw new SgException($"push to {url} failed: {FirstLine(r.StdErr)}");
        foreach (var p in list) res.TryAdd(p.Dst, new PushRefResult(false, '?', FirstLine(r.StdErr)));
        return res;
    }

    /// <summary>Fetches the given refspecs from a URL. Nothing is written to FETCH_HEAD and no tag follows.</summary>
    public void FetchRefs(string url, IEnumerable<string> refspecs)
    {
        var list = refspecs.ToList();
        if (list.Count == 0) return;
        var args = new List<string> { "fetch", "--quiet", "--no-tags", "--no-write-fetch-head", url };
        args.AddRange(list);
        var r = Run(null, args);
        if (!r.Ok) throw new SgException($"fetch from {url} failed: {FirstLine(r.StdErr)}");
    }

    /// <summary>
    /// A three way merge of trees with no worktree: what "theirs" changed against "base", put onto "ours".
    /// The base may be a tree that holds only some of the paths. A path in ours alone is ours untouched,
    /// one absent from the base is an add, and one absent from theirs is a delete - which is exactly the
    /// shape of a thin history's commits, so this is how a backup comes back.
    /// </summary>
    public MergeTreeResult MergeTree(string baseCommit, string ours, string theirs)
    {
        var r = Run(null, "-c", "core.quotePath=false", "merge-tree", "--write-tree", "--name-only", "--merge-base=" + baseCommit, ours, theirs);
        var lines = r.StdOut.Replace("\r", "").Split('\n');
        if (r.ExitCode > 1 || lines.Length == 0 || lines[0].Trim().Length < 40)
            throw new SgException(GitExecutable.TooOld(_exe) ?? "git merge-tree: " + FirstLine(r.StdErr.Length > 0 ? r.StdErr : r.StdOut));
        var tree = lines[0].Trim();
        var conflicted = new List<string>();
        var messages = new StringBuilder();
        if (r.ExitCode == 1)
        {
            var i = 1;
            for (; i < lines.Length && lines[i].Length > 0; i++) conflicted.Add(lines[i]);
            for (i++; i < lines.Length; i++) if (lines[i].Length > 0) messages.AppendLine(lines[i]);
        }
        return new MergeTreeResult(tree, conflicted, messages.ToString().Trim());
    }

    static string FirstLine(string s)
    {
        var t = s.Trim();
        var nl = t.IndexOf('\n');
        return (nl < 0 ? t : t[..nl]).TrimEnd('\r');
    }
}

public sealed record StatusEntry(string X, string Y, string Path, string? OldPath)
{
    public bool Untracked => X == "?";
    public bool Tracked => !Untracked && X != "!";
    public string Code => Untracked ? "?" : (X.Trim().Length > 0 ? X : Y);

    /// <summary>Something of this file is in the index already, so a commit would take that and not the file on disk.</summary>
    public bool Staged => Tracked && X.Trim().Length > 0;

    /// <summary>The file on disk says something the index does not.</summary>
    public bool HasUnstaged => Untracked || Y.Trim().Length > 0;

    /// <summary>Both columns when both say something, so a list can show "MM" for a file only half staged.</summary>
    public string BothCodes => Staged && Y.Trim().Length > 0 ? X + Y : Code;
}

/// <summary>Who wrote a commit: the name, the address, and the date in the form git reads back.</summary>
public sealed record Author(string Name, string Email, string Date);

/// <summary>The status of a worktree and the branch it is on, read together. Branch is null on a detached HEAD.</summary>
public sealed record StatusSnapshot(string? Branch, List<StatusEntry> Entries);

/// <summary>The current commit's identity, parents and message.</summary>
public sealed record HeadSummary(string Parents, string Message)
{
    public string Sha { get; init; } = "";
    /// <summary>Replacing it would leave a commit behind. The store's root commit would not.</summary>
    public bool HasParent => Parents.Length > 0;
}

public sealed record LogEntry(string Sha, string Author, string Date, string Subject);
public sealed record CommitDetails(string Sha, string Author, string Email, string Date, string Parents, string Body);

/// <summary>Both names, both addresses, both dates, and the message: everything a commit is besides its tree and parents.</summary>
public sealed record CommitIdentity(string AuthorName, string AuthorEmail, string AuthorDate,
    string CommitterName, string CommitterEmail, string CommitterDate, string Body)
{
    public Author Author => new(AuthorName, AuthorEmail, AuthorDate);
}

/// <summary>One ref to push: the sha to send (null deletes), the ref to land on, and the sha the remote must hold now ("" means not exist).</summary>
public sealed record PushRef(string? Src, string Dst, string? Lease);
public sealed record PushRefResult(bool Ok, char Flag, string Summary);

/// <summary>What merge-tree wrote: the tree, and the paths it could not settle, which hold conflict markers in that tree.</summary>
public sealed record MergeTreeResult(string Tree, List<string> Conflicted, string Messages)
{
    public bool Clean => Conflicted.Count == 0;
}
