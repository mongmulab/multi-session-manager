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
