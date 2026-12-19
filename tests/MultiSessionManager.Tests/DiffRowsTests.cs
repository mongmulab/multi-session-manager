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
}
