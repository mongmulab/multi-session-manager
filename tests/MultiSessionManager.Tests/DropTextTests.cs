using MultiSessionManager.Terminal;

namespace MultiSessionManager.Tests;

public class DropTextTests
{
    [Fact]
    public void Paths_are_joined_and_quoted_only_when_needed()
    {
        Assert.Equal(@"C:\a\b.txt ", DropText.Format([@"C:\a\b.txt"]));
        Assert.Equal(@"""C:\My Docs\b c.png"" D:\x\한글.md ", DropText.Format([@"C:\My Docs\b c.png", @"D:\x\한글.md"]));
        Assert.Equal(@"""C:\a&b\c.txt"" ", DropText.Format([@"C:\a&b\c.txt"]));
    }

    [Fact]
    public void Nothing_dropped_types_nothing() => Assert.Equal("", DropText.Format(["", "  "]));
}
