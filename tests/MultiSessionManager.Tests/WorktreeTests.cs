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
    public void Suggested_name_is_valid() => Assert.True(GitWorktree.IsValidName(GitWorktree.SuggestName(new DateTime(2026, 12, 19, 3, 5, 0))));
}
