using MultiSessionManager.Git;
using static MultiSessionManager.Git.GitDiff;

namespace MultiSessionManager.Tests;

/// <summary>변경 보기 창의 줄 번호와 머리 줄 빼기.</summary>
public sealed class DiffRowsTests
{
    [Fact]
    public void Numbers_follow_the_hunk_header_and_file_headers_are_dropped()
    {
        var rows = DiffDialog.ToRows(new List<Line>
        {
            new(LineKind.Header, "diff --git a/x.cs b/x.cs"),
            new(LineKind.Header, "index 1..2 100644"),
            new(LineKind.Header, "--- a/x.cs"),
            new(LineKind.Header, "+++ b/x.cs"),
            new(LineKind.Hunk, "@@ -10,3 +12,3 @@ class X"),
            new(LineKind.Context, " a"),
            new(LineKind.Removed, "-b"),
            new(LineKind.Added, "+c"),
            new(LineKind.Context, " d"),
        });

        Assert.Equal(new[] { "@@ -10,3 +12,3 @@ class X", " a", "-b", "+c", " d" }, rows.Select(r => r.Text));
        Assert.Equal(new[] { "", "10", "11", "", "12" }, rows.Select(r => r.OldNo));
        Assert.Equal(new[] { "", "12", "", "13", "14" }, rows.Select(r => r.NewNo));
    }

    [Fact]
    public void New_file_has_only_new_numbers_and_other_headers_stay()
    {
        var rows = DiffDialog.ToRows(new List<Line>
        {
            new(LineKind.Header, "new file mode 100644"),
            new(LineKind.Hunk, "@@ -0,0 +1,2 @@"),
            new(LineKind.Added, "+x"),
            new(LineKind.Added, "+y"),
        });

        Assert.Equal("new file mode 100644", rows[0].Text);
        Assert.Equal(new[] { "1", "2" }, rows.Skip(2).Select(r => r.NewNo));
        Assert.All(rows, r => Assert.Equal("", r.OldNo));
    }

    [Fact]
    public void Untracked_file_without_a_hunk_line_starts_at_one()
    {
        var rows = DiffDialog.ToRows(new List<Line> { new(LineKind.Header, "+++ a.md"), new(LineKind.Added, "+x"), new(LineKind.Added, "+y") });
        Assert.Equal(new[] { "1", "2" }, rows.Select(r => r.NewNo));
    }

    [Fact]
    public void Note_points_at_the_current_lines_and_falls_back_to_removed_ones()
    {
        Assert.Null(DiffNote.At("a.cs", [("", "", "@@ -1 +1 @@")]));

        var mixed = DiffNote.At("a.cs", [("11", "", "-b"), ("", "13", "+c"), ("12", "14", " d")])!;
        Assert.Equal((13, 14, false), (mixed.Line, mixed.EndLine, mixed.Removed));
        Assert.Equal("a.cs:13-14", mixed.Where);
        Assert.Equal(["-b", "+c", " d"], mixed.Code);
        Assert.True(mixed.Covers("", "13"));
        Assert.False(mixed.Covers("13", ""));

        var removed = DiffNote.At("a.cs", [("11", "", "-b")])!;
        Assert.True(removed.Removed);
        Assert.StartsWith("a.cs:11 ", removed.Where);
        Assert.True(removed.Covers("11", ""));
        Assert.False(removed.Covers("11", "11"));
    }

    [Fact]
    public void Composed_notes_quote_the_code_and_cut_long_quotes()
    {
        var notes = new[]
        {
            new DiffNote("src/a.cs", 3, 3, false, ["+var x = 1;"], " 이름을 바꿔 주세요 "),
            new DiffNote("b.md", 1, 9, false, Enumerable.Range(1, 9).Select(i => "+" + new string('x', 300) + i).ToList(), "줄여 주세요"),
        };
        var text = DiffNote.Compose(notes);
        Assert.Contains("\n\n1. src/a.cs:3\n> +var x = 1;\n", text);
        Assert.Contains("이름을 바꿔 주세요\n\n2. b.md:1-9\n> +xxx", text);
        Assert.Equal(1 + 6 + 1, text.Split('\n').Count(l => l.StartsWith("> ")));
        Assert.All(text.Split('\n').Where(l => l.StartsWith("> ")), l => Assert.True(l.Length <= 203));
    }
}
