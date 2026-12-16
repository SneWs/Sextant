using Sextant.Git.Models;

namespace Sextant.Git;

/// <summary>
/// Which commits from a date-ordered log belong on the graph.
/// Date order shows every child before its parents, so a commit stays when a visible tip
/// or a kept descendant already marked its id. A commit that only a hidden branch can reach
/// is dropped and does not mark its parents.
/// </summary>
internal sealed class VisibleCommitFilter
{
    /// <summary>
    /// At this many visible branches, naming each tip is cheaper than walking every branch.
    /// Above it, <c>git log --branches</c> stays one short command and this filter drops the rest.
    /// </summary>
    public const int NamedTipLimit = 64;

    /// <summary>How many raw commits a filtered page may read before the hidden run is treated as the whole walk.</summary>
    public const int ScanFactor = 8;

    private readonly HashSet<string> _reachable;
    private readonly bool _firstParent;

    public VisibleCommitFilter(IEnumerable<string> tipShas, bool firstParent)
    {
        _reachable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sha in tipShas)
        {
            if (sha.Length > 0)
                _reachable.Add(sha);
        }

        _firstParent = firstParent;
    }

    private VisibleCommitFilter(HashSet<string> reachable, bool firstParent)
    {
        _reachable = reachable;
        _firstParent = firstParent;
    }

    public VisibleCommitFilter Clone() =>
        new(new HashSet<string>(_reachable, StringComparer.Ordinal), _firstParent);

    public bool Keep(CommitRecord commit)
    {
        if (!_reachable.Contains(commit.Sha))
            return false;
        if (_firstParent)
        {
            if (commit.Parents.Count > 0)
                _reachable.Add(commit.Parents[0]);
        }
        else
        {
            foreach (var parent in commit.Parents)
                _reachable.Add(parent);
        }

        return true;
    }

    public static bool UseNamedTips(IReadOnlyCollection<string>? visibleBranches)
    {
        if (visibleBranches is null)
            return true;
        var count = 0;
        foreach (var name in visibleBranches)
        {
            if (!BranchVisibility.IsGraphBranch(name))
                continue;
            if (++count > NamedTipLimit)
                return false;
        }

        return true;
    }

    /// <summary>
    /// This page read only hidden commits and git still has more. Naming the visible tips
    /// then stops after one page instead of reading the rest of that hidden history.
    /// </summary>
    public static bool RestartNamed(int kept, bool gitHasMore, int consumed, int wanted) =>
        kept == 0 && gitHasMore && consumed >= wanted * ScanFactor;
}
