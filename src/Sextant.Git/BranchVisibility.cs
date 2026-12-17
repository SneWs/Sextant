using System.Globalization;
using Sextant.Git.Models;
using Sextant.Git.Parsing;

namespace Sextant.Git;

/// <summary>
/// Which branch and stash tips the commit graph walks. A hidden row stays in the locations list.
/// Commits that no visible branch or stash reaches are left out of the graph.
/// One visible branch is that branch's first-parent history, so merged commits from other branches stay out.
/// </summary>
public static class BranchVisibility
{
    public const string StashPrefix = "stash:";

    public static bool IsGraphBranch(string name)
    {
        if (name.StartsWith("refs/heads/", StringComparison.Ordinal))
            return name.Length > "refs/heads/".Length;
        if (name.StartsWith("refs/remotes/", StringComparison.Ordinal))
            return name.Length > "refs/remotes/".Length
                && !name.EndsWith("/HEAD", StringComparison.Ordinal);
        return false;
    }

    /// <summary>A hidden stash, stored as <c>stash:</c> plus the stash commit sha.</summary>
    public static bool IsStashToken(string name) =>
        name.StartsWith(StashPrefix, StringComparison.Ordinal) && name.Length > StashPrefix.Length;

    public static string StashToken(string sha) => StashPrefix + sha;

    public static bool IsRemembered(string name) => IsGraphBranch(name) || IsStashToken(name);

    /// <summary>
    /// Short branch name used in the locations caption. Local branches drop <c>refs/heads/</c>.
    /// Remote-tracking branches drop <c>refs/remotes/</c>.
    /// </summary>
    public static string? ExcludePattern(string refName)
    {
        if (!IsGraphBranch(refName))
            return null;
        if (refName.StartsWith("refs/heads/", StringComparison.Ordinal))
            return refName["refs/heads/".Length..];
        return refName["refs/remotes/".Length..];
    }

    /// <summary>True when exactly one local or remote-tracking branch is still visible.</summary>
    public static bool OnlyOneBranch(IEnumerable<GitRef> refs, IReadOnlySet<string> hidden)
    {
        var seen = false;
        foreach (var reference in refs)
        {
            if (!IsGraphBranch(reference.Name) || hidden.Contains(reference.Name))
                continue;
            if (seen)
                return false;
            seen = true;
        }

        return seen;
    }

    /// <summary>
    /// Remote-tracking branches that appeared while one graph branch is the only one shown
    /// and at least one graph branch is already hidden. A new local branch stays visible.
    /// When the branch that was shown is gone, nothing new is hidden.
    /// </summary>
    public static IReadOnlyList<string> HiddenNewcomers(
        IEnumerable<GitRef> previous,
        IReadOnlySet<string> hidden,
        IEnumerable<GitRef> next)
    {
        string? kept = null;
        foreach (var reference in previous)
        {
            if (!IsGraphBranch(reference.Name) || hidden.Contains(reference.Name))
                continue;
            if (kept is not null)
                return [];
            kept = reference.Name;
        }

        if (kept is null || !HidesABranch(hidden))
            return [];

        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in previous)
            known.Add(reference.Name);

        List<string>? added = null;
        var keptRemains = false;
        foreach (var reference in next)
        {
            if (string.Equals(reference.Name, kept, StringComparison.Ordinal))
                keptRemains = true;
            if (!reference.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)
                || !IsGraphBranch(reference.Name)
                || known.Contains(reference.Name)
                || hidden.Contains(reference.Name))
                continue;
            added ??= [];
            added.Add(reference.Name);
        }

        if (!keptRemains || added is null)
            return [];
        return added;
    }

    public static bool HidesGraphBranch(IEnumerable<string>? hidden)
    {
        if (hidden is null)
            return false;
        foreach (var name in hidden)
        {
            if (IsGraphBranch(name))
                return true;
        }

        return false;
    }

    private static bool HidesABranch(IReadOnlySet<string> hidden) => HidesGraphBranch(hidden);

    /// <summary>Every graph branch except <paramref name="keep"/>.</summary>
    public static List<string> HiddenExcept(IEnumerable<GitRef> refs, string keep)
    {
        var hidden = new List<string>();
        foreach (var reference in refs)
        {
            if (!IsGraphBranch(reference.Name) || string.Equals(reference.Name, keep, StringComparison.Ordinal))
                continue;
            hidden.Add(reference.Name);
        }

        return hidden;
    }

    public static string Describe(IReadOnlyCollection<string> hidden)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var stashes = 0;
        foreach (var name in hidden)
        {
            if (IsStashToken(name))
            {
                stashes++;
                continue;
            }

            var pattern = ExcludePattern(name);
            if (!string.IsNullOrEmpty(pattern))
                names.Add(pattern);
        }

        var parts = new List<string>();
        if (names.Count == 1)
            parts.Add(names.First());
        else if (names.Count == 2)
            parts.Add(names.First() + " and " + names.Last());
        else if (names.Count > 2)
            parts.Add(names.Count.ToString(CultureInfo.InvariantCulture) + " branches");
        if (stashes == 1)
            parts.Add("1 stash");
        else if (stashes > 1)
            parts.Add(stashes.ToString(CultureInfo.InvariantCulture) + " stashes");
        if (parts.Count == 0)
            return "";
        return "Hiding " + string.Join(" and ", parts);
    }

    /// <summary>
    /// Caption shown in the Locations pane. A search that names a revision ignores the hidden set,
    /// because that revision is the whole walk.
    /// </summary>
    public static string? Caption(HistoryQuery? query, IReadOnlyCollection<string> hidden)
    {
        var pinned = query?.Revision is not null || query?.ShaLookup == true;
        var phrase = pinned ? "" : Describe(hidden);
        var queryText = query is { IsEmpty: false } active ? active.Describe() : null;
        if (phrase.Length == 0)
            return queryText;
        if (string.IsNullOrEmpty(queryText))
            return phrase;
        return queryText + "  ·  " + char.ToLowerInvariant(phrase[0]) + phrase[1..];
    }
}
