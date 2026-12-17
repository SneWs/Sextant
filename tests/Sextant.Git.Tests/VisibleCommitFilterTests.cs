using Sextant.Git.Models;

namespace Sextant.Git.Tests;

public class VisibleCommitFilterTests
{
    [Fact]
    public void A_kept_child_marks_its_parents_and_a_hidden_tip_does_not()
    {
        var filter = new VisibleCommitFilter(["vis"], firstParent: false);
        Assert.False(filter.Keep(Commit("hid", "root")));
        Assert.False(filter.Keep(Commit("root")));
        Assert.True(filter.Keep(Commit("vis", "root")));
        Assert.True(filter.Keep(Commit("root")));
    }

    [Fact]
    public void First_parent_does_not_mark_the_second_parent()
    {
        var filter = new VisibleCommitFilter(["merge"], firstParent: true);
        Assert.True(filter.Keep(Commit("merge", "first", "second")));
        Assert.True(filter.Keep(Commit("first")));
        Assert.False(filter.Keep(Commit("second")));
    }

    [Fact]
    public void A_clone_keeps_its_own_reachable_set()
    {
        var filter = new VisibleCommitFilter(["vis"], firstParent: false);
        var copy = filter.Clone();
        Assert.True(copy.Keep(Commit("vis", "root")));
        Assert.False(filter.Keep(Commit("root")));
        Assert.True(copy.Keep(Commit("root")));
    }

    [Fact]
    public void UseNamedTips_is_true_until_the_visible_set_grows_past_the_limit()
    {
        Assert.True(VisibleCommitFilter.UseNamedTips(null));
        Assert.True(VisibleCommitFilter.UseNamedTips([]));
        var names = new string[VisibleCommitFilter.NamedTipLimit];
        for (var i = 0; i < names.Length; i++)
            names[i] = "refs/heads/b" + i.ToString();
        Assert.True(VisibleCommitFilter.UseNamedTips(names));

        var over = new string[names.Length + 1];
        names.CopyTo(over, 0);
        over[^1] = "refs/heads/extra";
        Assert.False(VisibleCommitFilter.UseNamedTips(over));

        var withDecorations = new string[names.Length + 2];
        names.CopyTo(withDecorations, 0);
        withDecorations[^2] = "refs/tags/v1";
        withDecorations[^1] = "refs/remotes/origin/HEAD";
        Assert.True(VisibleCommitFilter.UseNamedTips(withDecorations));
    }

    [Fact]
    public void RestartNamed_when_a_page_reads_only_hidden_commits()
    {
        Assert.True(VisibleCommitFilter.RestartNamed(0, gitHasMore: true, consumed: 800, wanted: 100));
        Assert.False(VisibleCommitFilter.RestartNamed(1, gitHasMore: true, consumed: 800, wanted: 100));
        Assert.False(VisibleCommitFilter.RestartNamed(0, gitHasMore: false, consumed: 800, wanted: 100));
        Assert.False(VisibleCommitFilter.RestartNamed(0, gitHasMore: true, consumed: 799, wanted: 100));
    }

    private static CommitRecord Commit(string sha, params string[] parents) =>
        new(sha, parents, 0, "", "", "");
}
