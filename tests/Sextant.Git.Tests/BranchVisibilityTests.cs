using System.Diagnostics;
using System.Text;
using Sextant.Git.Models;
using Sextant.Git.Parsing;
using Sextant.Git.Repo;

namespace Sextant.Git.Tests;

public class BranchVisibilityTests
{
    [Fact]
    public void Log_names_a_few_visible_branches_and_keeps_the_open_walk()
    {
        var open = GitCommands.Log("repo", 0, 10).ToList();
        Assert.Contains("--tags", open);
        Assert.DoesNotContain(open, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.True(open.IndexOf("--branches") < open.IndexOf("--tags"));
        Assert.True(open.IndexOf("--tags") < open.IndexOf("--remotes"));

        var hidden = GitCommands.Log(
            "repo",
            0,
            10,
            hiddenBranches: ["refs/heads/feature/grass", "refs/remotes/origin/side", "refs/tags/v1", "refs/remotes/origin/HEAD"],
            visibleBranches: ["refs/heads/main", "refs/heads/keep", "refs/tags/v1", "refs/remotes/origin/HEAD"]).ToList();
        Assert.Contains("HEAD", hidden);
        Assert.Contains("refs/heads/keep", hidden);
        Assert.Contains("refs/heads/main", hidden);
        Assert.DoesNotContain("refs/tags/v1", hidden);
        Assert.DoesNotContain("refs/remotes/origin/HEAD", hidden);
        Assert.DoesNotContain("--branches", hidden);
        Assert.DoesNotContain("--remotes", hidden);
        Assert.DoesNotContain("--tags", hidden);
        Assert.DoesNotContain("--first-parent", hidden);
        Assert.DoesNotContain(hidden, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.Contains("--first-parent", GitCommands.Log("repo", 0, 10, firstParent: true));

        var headOnly = GitCommands.Log("repo", 0, 10, hiddenBranches: ["refs/heads/feature/grass"]).ToList();
        Assert.Contains("HEAD", headOnly);
        Assert.DoesNotContain("--branches", headOnly);
        Assert.DoesNotContain("--tags", headOnly);
        Assert.DoesNotContain(headOnly, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));

        var withoutHead = GitCommands.Log(
            "repo",
            0,
            10,
            includeHead: false,
            includeStash: true,
            hiddenBranches: ["refs/heads/main"],
            visibleBranches: ["refs/heads/other"]);
        Assert.DoesNotContain(withoutHead, argument => argument == "HEAD");
        Assert.Contains("refs/heads/other", withoutHead);
        Assert.Contains("refs/stash", withoutHead);
        Assert.DoesNotContain("--tags", withoutHead);
        Assert.DoesNotContain("--branches", withoutHead);
        Assert.DoesNotContain(withoutHead, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));

        var oneStash = GitCommands.Log(
            "repo",
            0,
            10,
            includeStash: true,
            hiddenBranches: ["refs/heads/main"],
            visibleBranches: ["refs/heads/other"],
            visibleStashes: ["stash@{1}"]);
        Assert.Contains("stash@{1}", oneStash);
        Assert.Contains("refs/heads/other", oneStash);
        Assert.DoesNotContain("refs/stash", oneStash);
        Assert.DoesNotContain("--tags", oneStash);
        Assert.DoesNotContain(oneStash, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));

        var noStash = GitCommands.Log("repo", 0, 10, includeStash: true, visibleStashes: []);
        Assert.DoesNotContain("refs/stash", noStash);
        Assert.DoesNotContain(noStash, argument => argument.StartsWith("stash@", StringComparison.Ordinal));
        Assert.Contains("--tags", noStash);

        var stashed = GitCommands.Log("repo", 0, 10, includeStash: true);
        Assert.Contains("refs/stash", stashed);

        var pinned = GitCommands.Log("repo", 0, 10, revision: "feature/grass", hiddenBranches: ["refs/heads/feature/grass"]);
        Assert.Contains("feature/grass", pinned);
        Assert.DoesNotContain(pinned, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.DoesNotContain("--branches", pinned);
    }

    [Fact]
    public void Log_names_visible_branches_when_excludes_exceed_the_command_line()
    {
        var hidden = new string[1500];
        for (var i = 0; i < hidden.Length; i++)
            hidden[i] = "refs/heads/b" + i.ToString("0000");
        var kept = GitCommands.LogInvocation(
            "repo",
            0,
            10,
            hiddenBranches: hidden,
            visibleBranches: ["refs/heads/main", "refs/tags/v1"],
            firstParent: true);
        Assert.Null(kept.StandardInput);
        Assert.Contains("refs/heads/main", kept.Arguments);
        Assert.Contains("HEAD", kept.Arguments);
        Assert.Contains("--first-parent", kept.Arguments);
        Assert.DoesNotContain("refs/tags/v1", kept.Arguments);
        Assert.DoesNotContain(kept.Arguments, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.DoesNotContain("--branches", kept.Arguments);
        Assert.DoesNotContain("--remotes", kept.Arguments);
        Assert.DoesNotContain("--stdin", kept.Arguments);

        var stillShort = GitCommands.LogInvocation(
            "repo",
            0,
            10,
            hiddenBranches: ["refs/heads/feature/grass"],
            visibleBranches: ["refs/heads/main"]);
        Assert.Contains("refs/heads/main", stillShort.Arguments);
        Assert.Contains("HEAD", stillShort.Arguments);
        Assert.DoesNotContain("--branches", stillShort.Arguments);
        Assert.DoesNotContain(stillShort.Arguments, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.Null(stillShort.StandardInput);

        var nowhere = GitCommands.LogInvocation(
            "repo",
            0,
            10,
            includeHead: false,
            hiddenBranches: hidden,
            visibleBranches: []);
        Assert.Contains("--glob=refs/../none", nowhere.Arguments);
        Assert.DoesNotContain(nowhere.Arguments, argument => argument == "HEAD");
        Assert.Null(nowhere.StandardInput);
    }

    [Fact]
    public void Log_reads_visible_branches_from_stdin_when_those_names_do_not_fit()
    {
        var hidden = new string[800];
        var visible = new string[800];
        for (var i = 0; i < hidden.Length; i++)
        {
            var name = new string('n', 40) + i.ToString("0000");
            hidden[i] = "refs/heads/h" + name;
            visible[i] = "refs/heads/v" + name;
        }

        var invocation = GitCommands.LogInvocation(
            "repo",
            0,
            10,
            includeHead: false,
            hiddenBranches: hidden,
            visibleBranches: visible,
            namedTips: true);
        Assert.Contains("--stdin", invocation.Arguments);
        Assert.DoesNotContain(invocation.Arguments, argument => argument.StartsWith("refs/", StringComparison.Ordinal));
        Assert.DoesNotContain(invocation.Arguments, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.NotNull(invocation.StandardInput);
        var text = Encoding.UTF8.GetString(invocation.StandardInput);
        Assert.Contains(visible[0], text);
        Assert.Contains(visible[^1], text);
        Assert.EndsWith("\n", text);

        var many = new string[VisibleCommitFilter.NamedTipLimit + 1];
        for (var i = 0; i < many.Length; i++)
            many[i] = "refs/heads/keep" + i.ToString("00");
        var broad = GitCommands.LogInvocation(
            "repo",
            0,
            10,
            hiddenBranches: ["refs/heads/feature/grass"],
            visibleBranches: many);
        Assert.Contains("--branches", broad.Arguments);
        Assert.Contains("--remotes", broad.Arguments);
        Assert.Contains("HEAD", broad.Arguments);
        Assert.DoesNotContain("--tags", broad.Arguments);
        Assert.DoesNotContain("--stdin", broad.Arguments);
        Assert.Null(broad.StandardInput);
        Assert.DoesNotContain(broad.Arguments, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.DoesNotContain(broad.Arguments, argument => argument.StartsWith("refs/heads/keep", StringComparison.Ordinal));
    }

    [Fact]
    public void Caption_names_hidden_branches_unless_a_revision_is_pinned()
    {
        Assert.Equal("", BranchVisibility.Describe([]));
        Assert.Equal("Hiding feature/grass", BranchVisibility.Describe(["refs/heads/feature/grass"]));
        Assert.Equal(
            "Hiding feature/grass and origin/side",
            BranchVisibility.Describe(["refs/remotes/origin/side", "refs/heads/feature/grass"]));
        Assert.Equal(
            "Hiding 3 branches",
            BranchVisibility.Describe(["refs/heads/a", "refs/heads/b", "refs/remotes/origin/c"]));
        Assert.Equal("Hiding 1 stash", BranchVisibility.Describe(["stash:abc"]));
        Assert.Equal(
            "Hiding feature/grass and 1 stash",
            BranchVisibility.Describe(["stash:abc", "refs/heads/feature/grass"]));
        Assert.Equal("Hiding 2 stashes", BranchVisibility.Describe(["stash:aaa", "stash:bbb"]));
        Assert.Null(BranchVisibility.Caption(null, []));
        Assert.Equal("Hiding feature/grass", BranchVisibility.Caption(null, ["refs/heads/feature/grass"]));
        var search = HistoryQueryParser.Parse("feature-only");
        Assert.Equal("\"feature-only\"  ·  hiding feature/grass", BranchVisibility.Caption(search, ["refs/heads/feature/grass"]));
        var pinned = HistoryQueryParser.Parse("branch:feature/grass");
        Assert.Equal("feature/grass", BranchVisibility.Caption(pinned, ["refs/heads/feature/grass"]));
        Assert.False(BranchVisibility.OnlyOneBranch([], new HashSet<string>(StringComparer.Ordinal)));
        Assert.True(BranchVisibility.OnlyOneBranch(
            [new GitRef("aaa", "refs/heads/keep", true, null)],
            new HashSet<string>(StringComparer.Ordinal)));
        Assert.False(BranchVisibility.OnlyOneBranch(
            [
                new GitRef("aaa", "refs/heads/keep", true, null),
                new GitRef("bbb", "refs/heads/other", false, null),
            ],
            new HashSet<string>(StringComparer.Ordinal)));
        Assert.True(BranchVisibility.OnlyOneBranch(
            [
                new GitRef("aaa", "refs/heads/keep", true, null),
                new GitRef("bbb", "refs/heads/other", false, null),
                new GitRef("ccc", "refs/remotes/origin/HEAD", false, null),
            ],
            new HashSet<string>(["refs/heads/other"], StringComparer.Ordinal)));
        Assert.Equal(
            ["refs/heads/other", "refs/remotes/origin/side"],
            BranchVisibility.HiddenExcept(
                [
                    new GitRef("aaa", "refs/heads/keep", false, null),
                    new GitRef("bbb", "refs/heads/other", false, null),
                    new GitRef("ccc", "refs/remotes/origin/side", false, null),
                    new GitRef("ddd", "refs/remotes/origin/HEAD", false, null),
                    new GitRef("eee", "refs/tags/v1", false, null),
                ],
                "refs/heads/keep"));
    }

    [Fact]
    public void New_remote_branches_join_a_single_branch_filter()
    {
        var hidden = new HashSet<string>(["refs/heads/other", "stash:abc"], StringComparer.Ordinal);
        GitRef[] previous =
        [
            new("aaa", "refs/heads/keep", true, null),
            new("bbb", "refs/heads/other", false, null),
            new("ccc", "refs/remotes/origin/HEAD", false, null),
        ];
        GitRef[] next =
        [
            .. previous,
            new("ddd", "refs/remotes/origin/arrived", false, null),
            new("eee", "refs/remotes/origin/extra", false, null),
            new("fff", "refs/heads/local-note", false, null),
        ];
        Assert.Equal(
            ["refs/remotes/origin/arrived", "refs/remotes/origin/extra"],
            BranchVisibility.HiddenNewcomers(previous, hidden, next));

        var none = new HashSet<string>(StringComparer.Ordinal);
        Assert.Empty(BranchVisibility.HiddenNewcomers(
            [new GitRef("aaa", "refs/heads/keep", true, null)],
            none,
            [new GitRef("aaa", "refs/heads/keep", true, null), new GitRef("ddd", "refs/remotes/origin/arrived", false, null)]));
        Assert.Empty(BranchVisibility.HiddenNewcomers(
            [new GitRef("aaa", "refs/heads/keep", true, null), new GitRef("bbb", "refs/heads/other", false, null)],
            none,
            [
                new GitRef("aaa", "refs/heads/keep", true, null),
                new GitRef("bbb", "refs/heads/other", false, null),
                new GitRef("ddd", "refs/remotes/origin/arrived", false, null),
            ]));
        Assert.Empty(BranchVisibility.HiddenNewcomers(
            previous,
            hidden,
            [new GitRef("bbb", "refs/heads/other", false, null), new GitRef("ddd", "refs/remotes/origin/arrived", false, null)]));

        var remoteKept = new HashSet<string>(["refs/heads/main"], StringComparer.Ordinal);
        GitRef[] remotePrevious =
        [
            new("aaa", "refs/heads/main", true, null),
            new("bbb", "refs/remotes/origin/main", false, null),
        ];
        Assert.Equal(
            ["refs/remotes/origin/feature"],
            BranchVisibility.HiddenNewcomers(
                remotePrevious,
                remoteKept,
                [.. remotePrevious, new GitRef("ccc", "refs/remotes/origin/feature", false, null)]));
    }

    [Fact]
    public async Task Hidden_branches_drop_commits_reached_only_from_those_branches()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        repo.WriteFile("a.txt", "trunk\n");
        repo.CommitAll("trunk-only");
        var trunk = repo.CurrentBranch();
        var trunkRef = "refs/heads/" + trunk;
        repo.Run("switch", "-c", "feature/grass", "HEAD~1");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        repo.Run("tag", "v-feature");
        repo.Run("switch", "-c", "side", "HEAD~1");
        repo.WriteFile("s.txt", "side\n");
        repo.CommitAll("side-only");
        var side = repo.RunCapture("rev-parse", "HEAD").Trim();
        repo.Run("update-ref", "refs/remotes/origin/side", side);
        repo.Run("switch", trunk);
        repo.Run("branch", "-D", "side");

        await using var session = await Open(repo);
        Assert.Equal(
            ["feature-only", "root", "side-only", "trunk-only"],
            Subjects(session));
        Assert.Null(session.Snapshot().HistoryLabel);

        await session.SetHiddenBranchesAsync(["refs/remotes/origin/side"], CancellationToken.None);
        Assert.Equal(["feature-only", "root", "trunk-only"], Subjects(session));
        Assert.Equal("Hiding origin/side", session.Snapshot().HistoryLabel);
        Assert.False(session.Snapshot().HasHistoryQuery);

        await session.SetHiddenBranchesAsync(["refs/heads/feature/grass"], CancellationToken.None);
        Assert.Equal(["root", "side-only", "trunk-only"], Subjects(session));
        Assert.DoesNotContain(session.Snapshot().Commits, row => row.Commit.Subject == "feature-only");
        var excluded = LastLog(session);
        Assert.DoesNotContain(excluded, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.DoesNotContain("--tags", excluded);
        Assert.DoesNotContain("--branches", excluded);
        Assert.Contains("HEAD", excluded);
        Assert.Contains(trunkRef, excluded);
        Assert.Contains("refs/remotes/origin/side", excluded);
        Assert.DoesNotContain("--first-parent", excluded);

        await session.SetHistoryAsync(HistoryQueryParser.Parse("feature-only"), CancellationToken.None);
        Assert.Empty(session.Snapshot().Commits);
        Assert.Equal("\"feature-only\"  ·  hiding feature/grass", session.Snapshot().HistoryLabel);
        Assert.True(session.Snapshot().HasHistoryQuery);

        await session.SetHistoryAsync(HistoryQueryParser.Parse("branch:feature/grass"), CancellationToken.None);
        Assert.Contains(session.Snapshot().Commits, row => row.Commit.Subject == "feature-only");
        Assert.Equal("feature/grass", session.Snapshot().HistoryLabel);

        await session.SetHistoryAsync(null, CancellationToken.None);
        Assert.Equal(["root", "side-only", "trunk-only"], Subjects(session));
        Assert.False(session.Snapshot().HasHistoryQuery);
        Assert.Equal("Hiding feature/grass", session.Snapshot().HistoryLabel);

        await session.SetHiddenBranchesAsync(
            BranchVisibility.HiddenExcept(session.Snapshot().Refs, trunkRef),
            CancellationToken.None);
        Assert.Equal(["root", "trunk-only"], Subjects(session));
        Assert.Equal("Hiding feature/grass and origin/side", session.Snapshot().HistoryLabel);
        Assert.Contains("--first-parent", LastLog(session));
        Assert.Contains(trunkRef, LastLog(session));
        Assert.DoesNotContain("--branches", LastLog(session));
        Assert.DoesNotContain(LastLog(session), argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));

        await session.SetHiddenBranchesAsync([trunkRef], CancellationToken.None);
        Assert.Equal(["feature-only", "root", "side-only"], Subjects(session));
        Assert.DoesNotContain(LastLog(session), argument => argument == "HEAD");
        Assert.Contains("refs/heads/feature/grass", LastLog(session));
        Assert.Contains("refs/remotes/origin/side", LastLog(session));
        Assert.DoesNotContain(LastLog(session), argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));

        await session.SetHiddenBranchesAsync([], CancellationToken.None);
        Assert.Equal(["feature-only", "root", "side-only", "trunk-only"], Subjects(session));
        Assert.Null(session.Snapshot().HistoryLabel);
        Assert.Contains("--tags", LastLog(session));
    }

    [Fact]
    public async Task Remote_head_does_not_bring_a_hidden_branch_back()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        repo.Run("switch", "-c", "feature/grass");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        repo.Run("switch", trunk);
        repo.WriteFile("a.txt", "trunk\n");
        repo.CommitAll("trunk-only");
        repo.Run("update-ref", "refs/remotes/origin/master", trunk);
        repo.Run("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/master");

        await using var session = await Open(repo);
        await session.SetHiddenBranchesAsync(
            BranchVisibility.HiddenExcept(session.Snapshot().Refs, "refs/heads/feature/grass"),
            CancellationToken.None);
        Assert.Equal(["feature-only", "root"], Subjects(session));
        Assert.DoesNotContain(Subjects(session), subject => subject == "trunk-only");
        Assert.Contains("refs/heads/feature/grass", LastLog(session));
        Assert.Contains("--first-parent", LastLog(session));
        Assert.DoesNotContain("--branches", LastLog(session));
        Assert.DoesNotContain(LastLog(session), argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_visible_branch_keeps_its_own_commits()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        repo.Run("switch", "-c", "feature/grass");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        repo.Run("switch", trunk);
        repo.WriteFile("a.txt", "trunk\n");
        repo.CommitAll("trunk-only");
        repo.Run("merge", "--no-edit", "feature/grass");
        repo.WriteFile("a.txt", "after\n");
        repo.CommitAll("after-merge");

        await using var session = await Open(repo);
        Assert.Contains(Subjects(session), subject => subject == "feature-only");
        await session.SetHiddenBranchesAsync(
            BranchVisibility.HiddenExcept(session.Snapshot().Refs, "refs/heads/" + trunk),
            CancellationToken.None);
        var subjects = Subjects(session);
        Assert.Contains("root", subjects);
        Assert.Contains("trunk-only", subjects);
        Assert.Contains("after-merge", subjects);
        Assert.Contains(subjects, subject => subject.StartsWith("Merge branch", StringComparison.Ordinal));
        Assert.DoesNotContain("feature-only", subjects);
        Assert.Contains("--first-parent", LastLog(session));
        Assert.Contains("refs/heads/" + trunk, LastLog(session));
        Assert.DoesNotContain("--branches", LastLog(session));
        Assert.DoesNotContain(LastLog(session), argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        var rows = session.Snapshot().Commits;
        Assert.All(rows, row => Assert.Equal(0, row.Lanes.NodeLane));
        Assert.All(rows, row => Assert.True(row.Lanes.LaneCount <= 1));
        Assert.All(rows, row => Assert.True(row.Commit.Parents.Count <= 1));
    }

    [Fact]
    public async Task Hidden_stash_drops_that_stash_and_a_hidden_branch_keeps_a_visible_one()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        repo.Run("switch", "-c", "feature/grass");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        repo.Run("switch", trunk);
        repo.WriteFile("a.txt", "wip\n");
        repo.Run("stash", "push", "-m", "kept-stash");
        repo.WriteFile("a.txt", "other\n");
        repo.Run("stash", "push", "-m", "dropped-stash");

        await using var session = await Open(repo);
        Assert.Contains(Subjects(session), subject => subject.Contains("kept-stash", StringComparison.Ordinal));
        Assert.Contains(Subjects(session), subject => subject.Contains("dropped-stash", StringComparison.Ordinal));
        var dropped = session.Snapshot().Stashes.Single(stash => stash.Subject.Contains("dropped-stash", StringComparison.Ordinal));
        var kept = session.Snapshot().Stashes.Single(stash => stash.Subject.Contains("kept-stash", StringComparison.Ordinal));

        await session.SetHiddenBranchesAsync([BranchVisibility.StashToken(dropped.Sha)], CancellationToken.None);
        Assert.DoesNotContain(Subjects(session), subject => subject.Contains("dropped-stash", StringComparison.Ordinal));
        Assert.Contains(Subjects(session), subject => subject.Contains("kept-stash", StringComparison.Ordinal));
        Assert.Contains("feature-only", Subjects(session));
        Assert.Equal("Hiding 1 stash", session.Snapshot().HistoryLabel);
        Assert.Contains(kept.Ref, LastLog(session));
        Assert.DoesNotContain("refs/stash", LastLog(session));
        Assert.DoesNotContain(dropped.Ref, LastLog(session));

        await session.SetHiddenBranchesAsync(
            [BranchVisibility.StashToken(dropped.Sha), "refs/heads/feature/grass"],
            CancellationToken.None);
        Assert.DoesNotContain(Subjects(session), subject => subject == "feature-only");
        Assert.Contains(Subjects(session), subject => subject.Contains("kept-stash", StringComparison.Ordinal));
        Assert.DoesNotContain("--tags", LastLog(session));
        Assert.DoesNotContain("--branches", LastLog(session));
        Assert.DoesNotContain(LastLog(session), argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.Contains("refs/heads/" + trunk, LastLog(session));
        Assert.Contains(kept.Ref, LastLog(session));
    }

    [Fact]
    public async Task Opening_with_hidden_branches_skips_their_commits()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        repo.Run("switch", "-c", "feature/grass");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        repo.Run("switch", trunk);

        await using var session = await RepositorySession.OpenAsync(
            new GitProcessRunner(),
            repo.Git,
            repo.Directory,
            CancellationToken.None,
            ["refs/heads/feature/grass"]);
        Assert.Equal(["root"], Subjects(session));
        Assert.Equal("Hiding feature/grass", session.Snapshot().HistoryLabel);
        Assert.Equal(1, session.Snapshot().Commands.Count(command => command.Arguments.Contains("log")));
        Assert.Contains("refs/heads/" + trunk, LastLog(session));
        Assert.Contains("--first-parent", LastLog(session));
        Assert.DoesNotContain("--branches", LastLog(session));
        Assert.DoesNotContain(LastLog(session), argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hiding_every_branch_but_one_keeps_the_git_command_short()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        var trunkRef = "refs/heads/" + trunk;
        repo.Run("switch", "-c", "feature/grass");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        var feature = repo.RunCapture("rev-parse", "HEAD").Trim();
        repo.Run("switch", trunk);
        repo.WriteFile("a.txt", "trunk\n");
        repo.CommitAll("trunk-only");

        var script = new StringBuilder();
        for (var i = 0; i < 1500; i++)
            script.Append("update refs/heads/b").Append(i.ToString("0000")).Append(' ').Append(feature).Append('\n');
        UpdateRefs(repo, script.ToString());

        await using var session = await Open(repo);
        await session.SetHiddenBranchesAsync(
            BranchVisibility.HiddenExcept(session.Snapshot().Refs, trunkRef),
            CancellationToken.None);
        Assert.Equal(["root", "trunk-only"], Subjects(session));
        Assert.DoesNotContain(Subjects(session), subject => subject == "feature-only");
        var log = LastLog(session);
        Assert.Contains(trunkRef, log);
        Assert.Contains("--first-parent", log);
        Assert.DoesNotContain(log, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.DoesNotContain("--stdin", log);
        var length = 0;
        foreach (var argument in log)
            length += argument.Length + 1;
        Assert.True(length < GitCommands.MaxCommandLine, $"log command length {length}");
    }

    [Fact]
    public async Task Fetch_hides_new_remote_branches_while_one_branch_is_shown()
    {
        using var origin = new TempRepo();
        origin.WriteFile("a.txt", "root\n");
        origin.CommitAll("root");
        var main = origin.CurrentBranch();
        origin.Run("switch", "-c", "side");
        origin.WriteFile("s.txt", "side\n");
        origin.CommitAll("side-only");
        origin.Run("switch", main);
        var clone = Path.Combine(Path.GetTempPath(), "sextant-hide-fetch-" + Guid.NewGuid().ToString("N"));
        try
        {
            origin.Run("clone", origin.Directory, clone);
            origin.SetIdentity(clone);
            await using var session = await RepositorySession.OpenAsync(
                new GitProcessRunner(),
                origin.Git,
                clone,
                CancellationToken.None);
            Assert.Contains(session.Snapshot().Refs, reference => reference.Name == "refs/remotes/origin/side");
            var keep = "refs/heads/" + main;
            await session.SetHiddenBranchesAsync(
                BranchVisibility.HiddenExcept(session.Snapshot().Refs, keep),
                CancellationToken.None);
            Assert.DoesNotContain(Subjects(session), subject => subject == "side-only");

            origin.Run("switch", "-c", "arrived");
            origin.WriteFile("n.txt", "arrived\n");
            origin.CommitAll("arrived-only");
            origin.Run("switch", main);
            await session.FetchAsync(null, CancellationToken.None);
            var hidden = session.Snapshot().HiddenBranches;
            Assert.Contains("refs/remotes/origin/arrived", hidden);
            Assert.Contains("refs/remotes/origin/side", hidden);
            Assert.DoesNotContain(hidden, name => name == keep);
            Assert.DoesNotContain(Subjects(session), subject => subject == "arrived-only");
            Assert.Contains(Subjects(session), subject => subject == "root");

            GitIn(origin, clone, "switch", "-c", "local-note");
            File.WriteAllText(Path.Combine(clone, "local.txt"), "local\n");
            GitIn(origin, clone, "add", "-A");
            GitIn(origin, clone, "commit", "-m", "local-only");
            GitIn(origin, clone, "switch", main);
            await session.RefreshRefsAndStatusAsync(CancellationToken.None);
            Assert.DoesNotContain(session.Snapshot().HiddenBranches, name => name == "refs/heads/local-note");
            Assert.Contains(Subjects(session), subject => subject == "local-only");
            Assert.Contains(session.Snapshot().HiddenBranches, name => name == "refs/remotes/origin/arrived");
            Assert.DoesNotContain(Subjects(session), subject => subject == "arrived-only");

            await session.SetHiddenBranchesAsync([], CancellationToken.None);
            origin.Run("switch", "-c", "later");
            origin.WriteFile("later.txt", "later\n");
            origin.CommitAll("later-only");
            origin.Run("switch", main);
            await session.FetchAsync(null, CancellationToken.None);
            Assert.DoesNotContain(session.Snapshot().HiddenBranches, name => name == "refs/remotes/origin/later");
            Assert.Contains(Subjects(session), subject => subject == "later-only");
            Assert.Contains(Subjects(session), subject => subject == "arrived-only");
        }
        finally
        {
            TryDeleteDirectory(clone);
        }
    }

    [Fact]
    public async Task A_new_remote_stays_visible_until_one_branch_is_the_whole_filter()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var sha = repo.RunCapture("rev-parse", "HEAD").Trim();
        var main = "refs/heads/" + repo.CurrentBranch();
        await using var session = await Open(repo);
        repo.Run("update-ref", "refs/remotes/origin/extra", sha);
        await session.RefreshRefsAndStatusAsync(CancellationToken.None);
        Assert.DoesNotContain(session.Snapshot().HiddenBranches, name => name == "refs/remotes/origin/extra");

        repo.Run("branch", "side");
        await session.RefreshRefsAndStatusAsync(CancellationToken.None);
        await session.SetHiddenBranchesAsync(["refs/heads/side"], CancellationToken.None);
        repo.Run("update-ref", "refs/remotes/origin/other", sha);
        await session.RefreshRefsAndStatusAsync(CancellationToken.None);
        Assert.DoesNotContain(session.Snapshot().HiddenBranches, name => name == "refs/remotes/origin/other");
        Assert.Contains(session.Snapshot().HiddenBranches, name => name == "refs/heads/side");

        repo.Run("update-ref", "refs/remotes/origin/keep", sha);
        await session.RefreshRefsAndStatusAsync(CancellationToken.None);
        await session.SetHiddenBranchesAsync(
            BranchVisibility.HiddenExcept(session.Snapshot().Refs, "refs/remotes/origin/keep"),
            CancellationToken.None);
        Assert.True(BranchVisibility.OnlyOneBranch(session.Snapshot().Refs, session.Snapshot().HiddenBranches));
        repo.Run("update-ref", "-d", "refs/remotes/origin/keep");
        repo.Run("update-ref", "refs/remotes/origin/replacement", sha);
        await session.RefreshRefsAndStatusAsync(CancellationToken.None);
        var hidden = session.Snapshot().HiddenBranches;
        Assert.DoesNotContain(hidden, name => name == "refs/remotes/origin/replacement");
        Assert.Contains(main, hidden);
        Assert.Contains("refs/heads/side", hidden);
    }

    [Fact]
    public async Task Many_visible_branches_drop_a_newer_hidden_commit_while_parsing()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        repo.WriteFile("a.txt", "trunk\n");
        repo.CommitAll("trunk-only");
        var tip = repo.RunCapture("rev-parse", "HEAD").Trim();
        repo.Run("switch", "-c", "feature/grass");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        repo.Run("switch", trunk);

        var script = new StringBuilder();
        for (var i = 0; i < VisibleCommitFilter.NamedTipLimit + 6; i++)
            script.Append("update refs/heads/keep").Append(i.ToString("00")).Append(' ').Append(tip).Append('\n');
        UpdateRefs(repo, script.ToString());

        await using var session = await Open(repo);
        await session.SetHiddenBranchesAsync(["refs/heads/feature/grass"], CancellationToken.None);
        Assert.Equal(["root", "trunk-only"], Subjects(session));
        var log = LastLog(session);
        Assert.Contains("--branches", log);
        Assert.Contains("--remotes", log);
        Assert.DoesNotContain("--tags", log);
        Assert.DoesNotContain("--stdin", log);
        Assert.DoesNotContain(log, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.DoesNotContain(log, argument => argument.StartsWith("refs/heads/keep", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_newer_hidden_branch_is_named_away_instead_of_walked()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        var trunkRef = "refs/heads/" + trunk;
        var tree = repo.RunCapture("rev-parse", "HEAD^{tree}").Trim();
        var parent = repo.RunCapture("rev-parse", "HEAD").Trim();
        for (var i = 0; i < 40; i++)
            parent = repo.RunCapture("commit-tree", tree, "-p", parent, "-m", "hidden-" + i.ToString("00")).Trim();
        repo.Run("update-ref", "refs/heads/feature/grass", parent);

        await using var session = await Open(repo);
        await session.SetHiddenBranchesAsync(["refs/heads/feature/grass"], CancellationToken.None);
        Assert.Equal(["root"], Subjects(session));
        var log = LastLog(session);
        Assert.Contains(trunkRef, log);
        Assert.Contains("--first-parent", log);
        Assert.DoesNotContain("--branches", log);
        Assert.DoesNotContain("--stdin", log);
        Assert.DoesNotContain(log, argument => argument.StartsWith("--exclude=", StringComparison.Ordinal));
        Assert.DoesNotContain(Subjects(session), subject => subject.StartsWith("hidden-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_skips_history_when_only_a_hidden_branch_moves()
    {
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "root\n");
        repo.CommitAll("root");
        var trunk = repo.CurrentBranch();
        repo.Run("switch", "-c", "feature/grass");
        repo.WriteFile("c.txt", "feature\n");
        repo.CommitAll("feature-only");
        repo.Run("switch", trunk);

        await using var session = await Open(repo);
        await session.SetHiddenBranchesAsync(["refs/heads/feature/grass"], CancellationToken.None);
        Assert.Equal(["root"], Subjects(session));
        var logs = LogCount(session);

        var feature = repo.RunCapture("rev-parse", "feature/grass").Trim();
        var tree = repo.RunCapture("rev-parse", "feature/grass^{tree}").Trim();
        var next = repo.RunCapture("commit-tree", tree, "-p", feature, "-m", "hidden-later").Trim();
        repo.Run("update-ref", "refs/heads/feature/grass", next);
        await session.RefreshRefsAndStatusAsync(CancellationToken.None);
        Assert.Equal(logs, LogCount(session));
        Assert.DoesNotContain(Subjects(session), subject => subject == "hidden-later");

        repo.WriteFile("a.txt", "trunk\n");
        repo.CommitAll("trunk-only");
        await session.RefreshRefsAndStatusAsync(CancellationToken.None);
        Assert.True(LogCount(session) > logs);
        Assert.Contains("trunk-only", Subjects(session));
        Assert.DoesNotContain(Subjects(session), subject => subject == "hidden-later");
        Assert.DoesNotContain(Subjects(session), subject => subject == "feature-only");
    }

    private static void GitIn(TempRepo origin, string directory, params string[] args)
    {
        var command = new List<string> { "-C", directory };
        command.AddRange(args);
        origin.Run(command.ToArray());
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void UpdateRefs(TempRepo repo, string script)
    {
        var info = new ProcessStartInfo
        {
            FileName = repo.Git,
            WorkingDirectory = repo.Directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(repo.Directory);
        info.ArgumentList.Add("update-ref");
        info.ArgumentList.Add("--stdin");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("git did not start.");
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(error);
    }

    private static string[] Subjects(RepositorySession session) =>
        session.Snapshot().Commits.Select(row => row.Commit.Subject).OrderBy(subject => subject, StringComparer.Ordinal).ToArray();

    private static int LogCount(RepositorySession session) =>
        session.Snapshot().Commands.Count(command => command.Arguments.Contains("log"));

    private static IReadOnlyList<string> LastLog(RepositorySession session) =>
        session.Snapshot().Commands.Last(command => command.Arguments.Contains("log")).Arguments;

    private static Task<RepositorySession> Open(TempRepo repo) =>
        RepositorySession.OpenAsync(new GitProcessRunner(), repo.Git, repo.Directory, CancellationToken.None);
}
