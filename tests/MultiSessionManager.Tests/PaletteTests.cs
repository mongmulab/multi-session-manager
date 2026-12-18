using MultiSessionManager.Palette;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

public sealed class PaletteFilterTests
{
    [Theory]
    [InlineData("", "anything", 0)]
    [InlineData("api", "api-server", 1)]          // 앞에서 맞음
    [InlineData("SERVER", "api-server", 1)]       // 대소문자 무시, 낱말 머리
    [InlineData("rver", "api-server", 1)]         // 가운데
    [InlineData("asr", "api-server", 1)]          // 띄엄띄엄
    [InlineData("xyz", "api-server", -1)]
    [InlineData("ㅅㅅ", "새 세션: Codex", 1)]        // 초성
    [InlineData("ㅅㅈ", "다시 시작: api", 1)]
    [InlineData("ㅋㄷ", "다시 시작: api", -1)]
    [InlineData("open api", "폴더 열기: api open", 1)] // 낱말 순서 무관
    public void Matches(string query, string text, int expectedSign) =>
        Assert.Equal(expectedSign, Math.Sign(PaletteFilter.Score(query, text)));

    [Fact]
    public void Better_matches_rank_higher()
    {
        var prefix = PaletteFilter.Score("api", "api");
        var wordStart = PaletteFilter.Score("api", "my api");
        var middle = PaletteFilter.Score("api", "rapid");
        var scattered = PaletteFilter.Score("api", "a-p-i");
        Assert.True(prefix > wordStart, $"{prefix} {wordStart}");
        Assert.True(wordStart > middle, $"{wordStart} {middle}");
        Assert.True(middle > scattered, $"{middle} {scattered}");
    }

    [Fact]
    public void Initials_keep_non_hangul()
    {
        Assert.Equal("ㅅㅅ 1 api", PaletteFilter.Initials("세션 1 api"));
        Assert.Equal("ㄲㅉ", PaletteFilter.Initials("꽉짠"));
    }

    [Fact]
    public void Best_field_wins_and_nulls_are_skipped()
    {
        Assert.True(PaletteFilter.Score("work", "title", null, @"D:\work\api") >= 0);
        Assert.Equal(-1, PaletteFilter.Score("zzz", "title", null));
        Assert.Equal(-1, PaletteFilter.Score("zzz", Array.Empty<string?>()));
    }

    [Fact]
    public void Palette_orders_by_score_and_keeps_insert_order_on_ties()
    {
        static PaletteItem Item(string title, string keywords = "") => new("", title, "", "", keywords, () => { });
        var items = new[] { Item("restart api"), Item("api"), Item("settings", "options"), Item("rapid") };

        Assert.Equal(["restart api", "api", "settings", "rapid"], CommandPalette.Filter(items, "").Select(i => i.Title));
        Assert.Equal(["api", "restart api", "rapid"], CommandPalette.Filter(items, "api").Select(i => i.Title));
        // 제목에 없어도 키워드로 찾는다(한국어 화면에서 영어로 찾기).
        Assert.Equal(["settings"], CommandPalette.Filter(items, "option").Select(i => i.Title));
        Assert.Empty(CommandPalette.Filter(items, "nothing-here"));
    }

    [Fact]
    public void Session_search_looks_at_name_folder_cli_and_status()
    {
        var session = new Session(new SessionRecord { Title = "결제 서버", WorkingDirectory = @"D:\work\pay", Agent = "codex" });
        Assert.True(MainWindow.MatchesSearch(session, "ㄱㅈ"));
        Assert.True(MainWindow.MatchesSearch(session, "pay"));
        Assert.True(MainWindow.MatchesSearch(session, "codex"));
        Assert.True(MainWindow.MatchesSearch(session, session.StatusText));
        Assert.False(MainWindow.MatchesSearch(session, "claude"));
    }

    [Fact]
    public void Session_reads_as_its_name_for_screen_readers()
    {
        var session = new Session(new SessionRecord { Title = "api", Agent = "codex" });
        Assert.Equal($"api · Codex · {session.StatusText}", session.ToString());
    }
}
