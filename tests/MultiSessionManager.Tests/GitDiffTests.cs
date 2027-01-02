using MultiSessionManager.Git;
using static MultiSessionManager.Git.GitDiff;

namespace MultiSessionManager.Tests;

public sealed class GitDiffTests : TempDirTest
{
    private string Repo => Path.Combine(Dir, "r");

    private void Git(params string[] args) => Assert.True(GitCli.Run(Repo, args).Ok, string.Join(" ", args));

    private void InitRepo(bool commit = true)
    {
        Directory.CreateDirectory(Repo);
        Git("init", "-q");
        Git("config", "user.name", "t");
        Git("config", "user.email", "t@example.com");
        Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\ntwo\nthree\n");
        File.WriteAllText(Path.Combine(Repo, "old.txt"), "rename me\n");
        File.WriteAllText(Path.Combine(Repo, "gone.txt"), "bye\n");
        Git("add", "-A");
        if (commit) Git("commit", "-q", "-m", "init");
    }

    [Fact]
    public void Session_start_snapshot_shows_only_later_changes_and_leaves_the_repo_alone()
    {
        InitRepo();
        // 세션 전부터 있던 변경: 고친 파일 · 스테이지한 새 파일 · 추적 안 하는 파일 둘
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\ntwo\nthree\nbefore\n");
        File.WriteAllText(Path.Combine(Repo, "staged.txt"), "s\n");
        Git("add", "staged.txt");
        File.WriteAllText(Path.Combine(Repo, "notes.md"), "keep\n");
        File.WriteAllText(Path.Combine(Repo, "scratch.md"), "v1\n");
        var statusBefore = GitCli.Run(Repo, "status", "--porcelain").Output;
        var stashBefore = GitCli.Run(Repo, "stash", "list").Output;

        var baseline = Snapshot(Repo);
        Assert.NotNull(baseline);
        Assert.Equal(statusBefore, GitCli.Run(Repo, "status", "--porcelain").Output);
        Assert.Equal(stashBefore, GitCli.Run(Repo, "stash", "list").Output);
        Assert.Empty(Changes(Repo, baseline).Changes);

        // 세션이 한 일: a.txt 를 더 고치고, old.txt 를 지우고, 새 파일을 만들고, 원래 있던 scratch.md 를 고친다.
        File.AppendAllText(Path.Combine(Repo, "a.txt"), "after\n");
        File.Delete(Path.Combine(Repo, "old.txt"));
        File.WriteAllText(Path.Combine(Repo, "new.cs"), "class N {}\n");
        File.WriteAllText(Path.Combine(Repo, "scratch.md"), "v2 longer\n");

        var (changes, error) = Changes(Repo, baseline);
        Assert.Null(error);
        Assert.Equal(["a.txt", "new.cs", "old.txt", "scratch.md"], changes.Select(c => c.Path).Order());
        Assert.Equal("D", changes.Single(c => c.Path == "old.txt").Letter);
        // 더한 줄: a.txt 1 · new.cs 1 · scratch.md(추적 안 함) 1, 뺀 줄: old.txt 1
        Assert.Equal((4, 3, 1), LineCounts(Repo, baseline));
        // a.txt 의 diff 는 세션 뒤에 붙은 "after" 만 보인다("before" 는 기준에 들어 있다).
        var diff = DiffFor(Repo, changes.Single(c => c.Path == "a.txt"), baseline);
        Assert.Contains(diff, l => l.Kind == LineKind.Added && l.Text == "+after");
        Assert.DoesNotContain(diff, l => l.Kind == LineKind.Added && l.Text == "+before");
        // 마지막 커밋 대비는 그대로 전부 보인다.
        Assert.Contains(Changes(Repo).Changes, c => c.Path == "notes.md");
    }

    [Fact]
    public void Snapshot_without_changes_is_head_and_none_without_commits()
    {
        InitRepo();
        var head = GitCli.Run(Repo, "rev-parse", "HEAD").Output.Trim();
        Assert.Equal(head, Snapshot(Repo)!.Rev);

        var empty = Path.Combine(Dir, "empty");
        Directory.CreateDirectory(empty);
        Assert.True(GitCli.Run(empty, "init", "-q").Ok);
        Assert.Null(Snapshot(empty));
    }

    [Fact]
    public void Branch_base_is_where_the_branch_split_from_main()
    {
        InitRepo();
        Git("branch", "-M", "main");
        Git("checkout", "-q", "-b", "feature");
        File.WriteAllText(Path.Combine(Repo, "f.txt"), "feature\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "feature work");
        File.WriteAllText(Path.Combine(Repo, "wip.txt"), "wip\n");

        var (b, name) = BranchBase(Repo);
        Assert.Equal("main", name);
        Assert.NotNull(b);
        Assert.Equal(["f.txt", "wip.txt"], Changes(Repo, b).Changes.Select(c => c.Path).Order());

        Git("checkout", "-q", "main");
        Assert.Null(BranchBase(Repo).Base);
    }

    [Fact]
    public void Parses_name_status()
    {
        var list = ParseNameStatus("M\0a.txt\0D\0gone.txt\0A\0한글.md\0");
        Assert.Equal(["a.txt", "gone.txt", "한글.md"], list.Select(c => c.Path));
        Assert.Equal(["M", "D", "A"], list.Select(c => c.Letter));
        Assert.Empty(ParseNameStatus(""));
    }

    [Theory]
    [InlineData(@"src\a.cs", true)]
    [InlineData(@".git\index", false)]
    [InlineData(@".git\objects\ab\cd", false)]
    [InlineData(@".git\HEAD", true)]
    [InlineData(@".git\refs\heads\main", true)]
    [InlineData(@".git", false)]
    [InlineData(@".github\workflows\ci.yml", true)]
    public void Watcher_ignores_git_internals_but_not_commits(string relative, bool matters) =>
        Assert.Equal(matters, DiffDialog.WatchMatters(@"C:\r", Path.Combine(@"C:\r", relative)));

    [Fact]
    public void Parses_porcelain_including_renames()
    {
        var list = ParseStatus(" M a.txt\0R  new.txt\0old.txt\0?? 한글 파일.md\0 D gone.txt\0");
        Assert.Equal(["a.txt", "new.txt", "한글 파일.md", "gone.txt"], list.Select(c => c.Path));
        Assert.Equal("old.txt", list[1].OldPath);
        Assert.Equal("old.txt → new.txt", list[1].Display);
        Assert.Equal(["M", "R", "?", "D"], list.Select(c => c.Letter));
        Assert.True(list[2].Untracked);
        Assert.Empty(ParseStatus(""));
    }

    [Fact]
    public void Classifies_diff_lines()
    {
        var lines = Classify("diff --git a/x b/x\nindex 1..2 100644\n--- a/x\n+++ b/x\n@@ -1,2 +1,2 @@\n same\n-old\n+new\n\\ No newline at end of file\n");
        Assert.Equal(
            [LineKind.Header, LineKind.Header, LineKind.Header, LineKind.Header, LineKind.Hunk, LineKind.Context, LineKind.Removed, LineKind.Added, LineKind.Note],
            lines.Select(l => l.Kind));
        // 본문의 "---" · "+++" 로 시작하는 줄은 머리가 아니라 삭제 · 추가다.
        var body = Classify("diff --git a/y b/y\n--- a/y\n+++ b/y\n@@ -1 +1 @@\n---- rule\n++++ plus\n");
        Assert.Equal([LineKind.Removed, LineKind.Added], body.Skip(4).Select(l => l.Kind));
    }

    [Fact]
    public void Long_diffs_are_cut_with_a_note()
    {
        var lines = Classify("@@ -1 +1 @@\n" + string.Concat(Enumerable.Repeat("+xxxxxxxxxxxxxxxxxxx\n", MaxChars / 10)));
        Assert.Equal(LineKind.Note, lines[^1].Kind);
        Assert.Equal("…", lines[^1].Text);
    }

    [Fact]
    public void Reads_changes_and_diffs_from_a_real_repository()
    {
        InitRepo();
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\nTWO\nthree\n");
        Git("mv", "old.txt", "renamed.txt");
        File.Delete(Path.Combine(Repo, "gone.txt"));
        Directory.CreateDirectory(Path.Combine(Repo, "sub"));
        File.WriteAllText(Path.Combine(Repo, "sub", "새파일.md"), "# 제목\n본문\n");
        File.WriteAllBytes(Path.Combine(Repo, "bin.dat"), [1, 0, 2]);

        var (changes, error) = Changes(Repo);
        Assert.Null(error);
        var byPath = changes.ToDictionary(c => c.Path);
        Assert.Equal("M", byPath["a.txt"].Letter);
        Assert.Equal("old.txt", byPath["renamed.txt"].OldPath);
        Assert.Equal("D", byPath["gone.txt"].Letter);
        Assert.True(byPath["sub/새파일.md"].Untracked);

        var a = DiffFor(Repo, byPath["a.txt"]);
        Assert.Contains(a, l => l is { Kind: LineKind.Removed, Text: "-two" });
        Assert.Contains(a, l => l is { Kind: LineKind.Added, Text: "+TWO" });
        Assert.Contains(DiffFor(Repo, byPath["gone.txt"]), l => l is { Kind: LineKind.Removed, Text: "-bye" });

        var fresh = DiffFor(Repo, byPath["sub/새파일.md"]);
        Assert.Equal(["+# 제목", "+본문"], fresh.Where(l => l.Kind == LineKind.Added).Select(l => l.Text));
        Assert.Equal([new Line(LineKind.Note, "binary")], DiffFor(Repo, byPath["bin.dat"]));
        Assert.Contains(Branch(Repo), new[] { "master", "main" });
    }

    [Fact]
    public void Works_before_the_first_commit()
    {
        InitRepo(commit: false);
        var (changes, error) = Changes(Repo);
        Assert.Null(error);
        Assert.Contains(DiffFor(Repo, changes.First(c => c.Path == "a.txt")), l => l is { Kind: LineKind.Added, Text: "+one" });
    }

    [Fact]
    public void Untracked_paths_cannot_escape_the_repository()
    {
        InitRepo();
        File.WriteAllText(Path.Combine(Dir, "secret.txt"), "outside");
        Assert.Equal([new Line(LineKind.Note, "")], DiffFor(Repo, new FileChange("??", "../secret.txt", null)));
        // 이름이 저장소 이름으로 시작하는 옆 폴더도 밖이다.
        Directory.CreateDirectory(Repo + "2");
        File.WriteAllText(Path.Combine(Repo + "2", "x.txt"), "sibling");
        Assert.Equal([new Line(LineKind.Note, "")], DiffFor(Repo, new FileChange("??", "../r2/x.txt", null)));
    }

    [Fact]
    public void Clean_repository_has_no_changes()
    {
        InitRepo();
        Assert.Empty(Changes(Repo).Changes);
    }
}
