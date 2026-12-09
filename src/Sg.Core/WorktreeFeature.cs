namespace Sg.Core;

/// <summary>
/// The feature a worktree's branch is for, in the words of whoever works on it: one line of free text the
/// cards show beside the branch name. It lives on the branch in the store's git config,
/// branch.&lt;name&gt;.sgFeature, so it comes with every other sg key in the one config read, git branch -m
/// carries it through a rename, and it stays on this machine: the backup does not send it.
/// </summary>
public static class WorktreeFeature
{
    public const string Key = "sgFeature";

    /// <summary>The longest name kept. A card shows one line, and a paragraph pasted in is not a name.</summary>
    public const int MaxLength = 120;

    /// <summary>Branch name to feature name, for every branch that has one.</summary>
    public static Dictionary<string, string> All(SgRoot root) => root.Git.BranchConfig(Key);

    /// <summary>
    /// Names the feature of a branch sg made, or takes the name off when text is empty. Returns what was
    /// kept: one line, trimmed, at most MaxLength characters; null when the branch has no name now.
    /// </summary>
    public static string? Set(SgRoot root, string branch, string? text)
    {
        var name = branch.Trim();
        if (name.Length == 0) throw new SgException("name the branch of the worktree, for example: sg feature l-squad \"Squad AI rework\"");
        Ops.BaseCheckout(root, name);
        var clean = Clean(text);
        var key = $"branch.{name}.{Key}";
        if (clean == null) root.Git.ConfigUnset(key);
        else root.Git.Config(key, clean);
        return clean;
    }

    /// <summary>
    /// The text as it is kept: every run of white space, line breaks too, one space, and trimmed. Null for
    /// nothing left. Too long is refused rather than cut, so the name kept is the name typed.
    /// </summary>
    public static string? Clean(string? text)
    {
        if (text == null) return null;
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length == 0) return null;
        if (line.Length > MaxLength)
            throw new SgException($"a feature name is one line of at most {MaxLength} characters; this one has {line.Length}.");
        return line;
    }
}
