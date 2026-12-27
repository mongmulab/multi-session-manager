using MultiSessionManager.Git;

namespace MultiSessionManager.Tests;

public sealed class WorktreeTests : TempDirTest
{
    private string Repo => Path.Combine(Dir, "app");

    private void InitRepo()
    {
        Directory.CreateDirectory(Path.Combine(Repo, "src"));
        Assert.True(GitCli.Run(Repo, "init", "-q").Ok);
        GitCli.Run(Repo, "config", "user.name", "t");
        GitCli.Run(Repo, "config", "user.email", "t@example.com");
        File.WriteAllText(Path.Combine(Repo, "src", "a.txt"), "a");
        GitCli.Run(Repo, "add", "-A");
        Assert.True(GitCli.Run(Repo, "commit", "-q", "-m", "init").Ok);
    }

    [Fact]
    public void Finds_the_repository_root_from_a_subfolder()
    {
        InitRepo();
        Assert.Equal(Path.GetFullPath(Repo), GitWorktree.RepositoryRoot(Path.Combine(Repo, "src")), StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.Combine(Dir, "plain"));
        Assert.Null(GitWorktree.RepositoryRoot(Path.Combine(Dir, "plain")));
        Assert.Null(GitWorktree.RepositoryRoot(Path.Combine(Dir, "missing")));
    }

    [Theory]
    [InlineData("task-1219", true)]
    [InlineData("fix_login.v2", true)]
    [InlineData("-x", false)]
    [InlineData(".hidden", false)]
    [InlineData("a..b", false)]
    [InlineData("a/b", false)]
    [InlineData("name.lock", false)]
    [InlineData("한글", false)]
    [InlineData("with space", false)]
    [InlineData("end.", false)]
    public void Names(string name, bool ok) => Assert.Equal(ok, GitWorktree.IsValidName(name));

    [Fact]
    public void Creates_a_sibling_worktree_on_a_new_branch()
    {
        InitRepo();
        var (wt, error) = GitWorktree.Add(Repo, "task-a");
        Assert.Null(error);
        Assert.Equal(Path.Combine(Dir, "app-worktrees", "task-a"), wt!.Path);
        Assert.Equal("msm/task-a", wt.Branch);
        Assert.True(File.Exists(Path.Combine(wt.Path, "src", "a.txt")));
        Assert.Equal("msm/task-a", GitCli.Run(wt.Path, "rev-parse", "--abbrev-ref", "HEAD").Output.Trim());
        // 원래 저장소의 브랜치는 그대로다.
        Assert.NotEqual("msm/task-a", GitCli.Run(Repo, "rev-parse", "--abbrev-ref", "HEAD").Output.Trim());

        Assert.Equal("exists", GitWorktree.Add(Repo, "task-a").Error);
        Assert.Equal("invalid-name", GitWorktree.Add(Repo, "../escape").Error);
    }

    [Fact]
    public void Git_errors_come_back_as_text()
    {
        InitRepo();
        GitCli.Run(Repo, "branch", "msm/taken");
        var (wt, error) = GitWorktree.Add(Repo, "taken");
        Assert.Null(wt);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(Directory.Exists(Path.Combine(Dir, "app-worktrees", "taken")));
    }

    [Fact]
    public void Removes_its_own_worktree_and_branch_even_with_uncommitted_changes()
    {
        InitRepo();
        var (wt, _) = GitWorktree.Add(Repo, "race-a");
        File.WriteAllText(Path.Combine(wt!.Path, "src", "new.txt"), "draft");
        File.WriteAllText(Path.Combine(wt.Path, "src", "a.txt"), "changed");
        Assert.Null(GitWorktree.Remove(Repo, wt.Path, wt.Branch));
        Assert.False(Directory.Exists(wt.Path));
        Assert.False(GitCli.Run(Repo, "rev-parse", "--verify", "--quiet", "refs/heads/msm/race-a").Ok);
        // 원래 저장소의 파일은 그대로다.
        Assert.Equal("a", File.ReadAllText(Path.Combine(Repo, "src", "a.txt")));
    }

    [Fact]
    public void Removes_the_branch_when_the_folder_is_already_gone()
    {
        InitRepo();
        var (wt, _) = GitWorktree.Add(Repo, "race-b");
        GitCli.Run(wt!.Path, "commit", "--allow-empty", "-q", "-m", "work");
        Directory.Delete(wt.Path, recursive: true);
        Assert.Null(GitWorktree.Remove(Repo, wt.Path, wt.Branch));
        Assert.False(GitCli.Run(Repo, "rev-parse", "--verify", "--quiet", "refs/heads/msm/race-b").Ok);
    }

    [Fact]
    public void Refuses_anything_it_did_not_make()
    {
        InitRepo();
        var (wt, _) = GitWorktree.Add(Repo, "race-c");
        // 저장소 자신, 다른 브랜치 이름, 작업 트리 폴더 밖, git 이 모르는 폴더.
        Assert.Equal("not-ours", GitWorktree.Remove(Repo, Repo, "msm/app"));
        Assert.Equal("not-ours", GitWorktree.Remove(Repo, wt!.Path, "main"));
        Assert.Equal("not-ours", GitWorktree.Remove(Repo, Path.Combine(Dir, "race-c"), "msm/race-c"));
        var stray = Path.Combine(Dir, "app-worktrees", "stray");
        Directory.CreateDirectory(stray);
        File.WriteAllText(Path.Combine(stray, "keep.txt"), "x");
        Assert.Equal("not-a-worktree", GitWorktree.Remove(Repo, stray, "msm/stray"));
        Assert.True(File.Exists(Path.Combine(stray, "keep.txt")));
        Assert.True(Directory.Exists(wt.Path));
        Assert.True(Directory.Exists(Repo));
    }

    [Fact]
    public void Suggested_name_is_valid() => Assert.True(GitWorktree.IsValidName(GitWorktree.SuggestName(new DateTime(2026, 12, 19, 3, 5, 0))));
}
