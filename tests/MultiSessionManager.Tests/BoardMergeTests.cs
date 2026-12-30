using MultiSessionManager.Delegation;
using MultiSessionManager.Git;

namespace MultiSessionManager.Tests;

public sealed class BoardMergeTests : TempDirTest
{
    private string Repo => Path.Combine(Dir, "app");

    private void InitRepo()
    {
        Directory.CreateDirectory(Repo);
        Assert.True(GitCli.Run(Repo, "init", "-q", "-b", "main").Ok);
        GitCli.Run(Repo, "config", "user.name", "t");
        GitCli.Run(Repo, "config", "user.email", "t@example.com");
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\n");
        GitCli.Run(Repo, "add", "-A");
        Assert.True(GitCli.Run(Repo, "commit", "-q", "-m", "init").Ok);
    }

    private static void Commit(string folder, string file, string text)
    {
        File.WriteAllText(Path.Combine(folder, file), text);
        Assert.True(GitCli.Run(folder, "add", "-A").Ok);
        Assert.True(GitCli.Run(folder, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", file).Ok);
    }

    private BoardTask Worktree(string id, string start = "HEAD", params string[] after)
    {
        var (wt, error) = GitWorktree.Add(Repo, "board-" + id, start);
        Assert.Null(error);
        return new BoardTask
        {
            Id = "t-" + id, Title = "task " + id, Status = BoardStatus.Done, Root = Path.GetFullPath(Repo), Folder = wt!.Path, Branch = wt.Branch,
            After = after.ToList(), CreatedAt = DateTimeOffset.Now,
        };
    }

    private string Head() => GitCli.Run(Repo, "rev-parse", "HEAD").Output.Trim();

    [Fact]
    public void Candidates_are_confirmed_unmerged_worktree_tasks_in_after_order()
    {
        var now = DateTimeOffset.Now;
        BoardTask T(string id, int minute, params string[] after) => new()
        {
            Id = id, Status = BoardStatus.Done, Root = @"C:\r", Folder = @"C:\w\" + id, Branch = "msm/" + id, CreatedAt = now.AddMinutes(minute), After = after.ToList(),
        };
        // b 가 먼저 만들어졌지만 a 뒤에 와야 한다.
        var b = T("b", 0, "a");
        var a = T("a", 1);
        var c = T("c", 2);
        var unconfirmed = T("u", 3); unconfirmed.Unconfirmed = true;
        var merged = T("m", 4); merged.MergedAt = now;
        var removed = T("r", 5); removed.WorktreeRemoved = true;
        var doing = T("d", 6); doing.Status = BoardStatus.Doing;
        var plain = new BoardTask { Id = "p", Status = BoardStatus.Done };
        var other = T("o", 7); other.Root = @"C:\other";

        var groups = BoardMerge.Candidates([b, a, c, unconfirmed, merged, removed, doing, plain, other]);

        Assert.Equal(2, groups.Count);
        Assert.Equal(["a", "b", "c"], groups[0].Tasks.Select(t => t.Id));
        Assert.Equal(["o"], groups[1].Tasks.Select(t => t.Id));
    }

    [Fact]
    public void Check_refuses_a_dirty_detached_or_merging_repository()
    {
        InitRepo();
        var (error, @base, head) = BoardMerge.Check(Repo);
        Assert.Null(error);
        Assert.Equal("main", @base);
        Assert.Equal(Head(), head);

        File.WriteAllText(Path.Combine(Repo, "a.txt"), "changed\n");
        Assert.Equal("dirty", BoardMerge.Check(Repo).Error);
        GitCli.Run(Repo, "checkout", "--", "a.txt");
        // 추적하지 않는 파일은 막지 않는다.
        File.WriteAllText(Path.Combine(Repo, "new.txt"), "x");
        Assert.Null(BoardMerge.Check(Repo).Error);

        GitCli.Run(Repo, "checkout", "-q", "--detach");
        Assert.Equal("detached", BoardMerge.Check(Repo).Error);
    }

    [Fact]
    public void Merges_in_order_skips_missing_and_notes_what_is_already_in()
    {
        InitRepo();
        var first = Worktree("1");
        Commit(first.Folder!, "one.txt", "1");
        // 두 번째 일은 첫 일의 브랜치에서 시작했다.
        var second = Worktree("2", first.Branch!, first.Id);
        Commit(second.Folder!, "two.txt", "2");
        var empty = Worktree("3");
        var gone = new BoardTask { Id = "t-4", Title = "gone", Status = BoardStatus.Done, Root = Repo, Branch = "msm/none" };
        var (_, @base, before) = BoardMerge.Check(Repo);

        var outcome = BoardMerge.Run(Repo, @base, before, [first, second, empty, gone], t => "board " + t.Id);

        Assert.Equal([BoardMerge.StepKind.Merged, BoardMerge.StepKind.Merged, BoardMerge.StepKind.AlreadyIn, BoardMerge.StepKind.Missing], outcome.Steps.Select(s => s.Kind));
        Assert.Null(outcome.Stopped);
        Assert.Equal(["t-1", "t-2"], outcome.Merged.Select(t => t.Id));
        Assert.Equal(["t-1", "t-2", "t-3"], outcome.In.Select(t => t.Id));
        Assert.True(File.Exists(Path.Combine(Repo, "one.txt")));
        Assert.True(File.Exists(Path.Combine(Repo, "two.txt")));
        Assert.Contains("board t-2", GitCli.Run(Repo, "log", "-1", "--format=%s").Output);
        Assert.Equal("main", GitCli.Run(Repo, "symbolic-ref", "--short", "HEAD").Output.Trim());
    }

    [Fact]
    public void A_conflict_aborts_that_merge_and_stops()
    {
        InitRepo();
        var ok = Worktree("1");
        Commit(ok.Folder!, "one.txt", "1");
        var clash = Worktree("2");
        Commit(clash.Folder!, "a.txt", "theirs\n");
        var after = Worktree("3");
        Commit(after.Folder!, "three.txt", "3");
        Commit(Repo, "a.txt", "ours\n");
        var (_, @base, before) = BoardMerge.Check(Repo);

        var outcome = BoardMerge.Run(Repo, @base, before, [ok, clash, after], t => t.Id);

        Assert.Equal([BoardMerge.StepKind.Merged, BoardMerge.StepKind.Conflict], outcome.Steps.Select(s => s.Kind));
        Assert.Equal("t-2", outcome.Stopped!.Task.Id);
        Assert.Equal(["a.txt"], outcome.Stopped.Conflicts);
        // 거두었으니 저장소는 깨끗하고, 앞의 합치기만 남았다.
        Assert.Null(BoardMerge.Check(Repo).Error);
        Assert.Equal("ours\n", File.ReadAllText(Path.Combine(Repo, "a.txt")).Replace("\r", ""));
        Assert.True(File.Exists(Path.Combine(Repo, "one.txt")));
        Assert.False(File.Exists(Path.Combine(Repo, "three.txt")));
    }

    [Fact]
    public void Undo_goes_back_to_before_only_on_the_same_branch()
    {
        InitRepo();
        var t = Worktree("1");
        Commit(t.Folder!, "one.txt", "1");
        var (_, @base, before) = BoardMerge.Check(Repo);
        BoardMerge.Run(Repo, @base, before, [t], x => x.Id);
        Assert.NotEqual(before, Head());

        GitCli.Run(Repo, "checkout", "-q", "-b", "other");
        Assert.Equal("branch-changed", BoardMerge.Undo(Repo, @base, before));
        GitCli.Run(Repo, "checkout", "-q", "main");

        Assert.Null(BoardMerge.Undo(Repo, @base, before));
        Assert.Equal(before, Head());
        Assert.False(File.Exists(Path.Combine(Repo, "one.txt")));
        // 일의 브랜치는 남는다.
        Assert.True(GitCli.Run(Repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + t.Branch).Ok);
    }

    [Fact]
    public void Uncommitted_counts_tracked_changes_in_the_worktree()
    {
        InitRepo();
        var t = Worktree("1");
        Assert.Equal(0, BoardMerge.Uncommitted(t.Folder));
        File.WriteAllText(Path.Combine(t.Folder!, "a.txt"), "edited\n");
        File.WriteAllText(Path.Combine(t.Folder!, "untracked.txt"), "x");
        Assert.Equal(1, BoardMerge.Uncommitted(t.Folder));
        Assert.Equal(0, BoardMerge.Uncommitted(Path.Combine(Dir, "missing")));
    }

    [Fact]
    public void The_board_remembers_merges_and_stops_offering_them()
    {
        var relay = new SessionRelay(() => new AppSettings(), () => [], _ => true, (_, _) => Task.FromResult(true), _ => true);
        var file = Path.Combine(Dir, "board.json");
        var board = new TaskBoard(relay, file);
        board.Add("p", "x", "");
        var t = board.Tasks[0];
        t.Status = BoardStatus.Done;
        t.Root = @"C:\r"; t.Folder = @"C:\w"; t.Branch = "msm/x";
        Assert.True(BoardMerge.Mergeable(t));

        board.SetMergeNote(t.Id, "conflicts with main: a.txt");
        Assert.Contains("a.txt", TaskBoard.MergeText(t));
        board.MarkMerged([t.Id], "main");
        Assert.False(BoardMerge.Mergeable(t));
        Assert.Null(t.MergeNote);
        Assert.Contains("main", TaskBoard.MergeText(t));
        Assert.Contains("main", board.Describe());

        var again = new TaskBoard(relay, file);
        Assert.Equal("main", again.Tasks[0].MergedInto);

        board.UnmarkMerged([t.Id]);
        Assert.True(BoardMerge.Mergeable(t));
        Assert.Null(TaskBoard.MergeText(t));
    }

    [Fact]
    public void An_untracked_file_in_the_way_is_named()
    {
        InitRepo();
        var t = Worktree("1");
        Commit(t.Folder!, "delta.txt", "delta\n");
        File.WriteAllText(Path.Combine(Repo, "delta.txt"), "old\n");
        var (error, @base, before) = BoardMerge.Check(Repo);
        Assert.Null(error);

        var outcome = BoardMerge.Run(Repo, @base, before, [t], x => x.Id);

        Assert.Equal(BoardMerge.StepKind.Failed, outcome.Stopped!.Kind);
        Assert.Contains("delta.txt", outcome.Stopped.Error);
        Assert.Contains("추적하지 않는", outcome.Stopped.Error);
        Assert.Equal(before, Head());
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(Repo, "delta.txt")));
    }
}
