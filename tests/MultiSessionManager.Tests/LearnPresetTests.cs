using MultiSessionManager.Learn;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

public sealed class LearnPresetTests : TempDirTest
{
    [Theory]
    [InlineData("https://example.com/", "a", "https://example.com/?utm_source=msm&utm_medium=app&utm_campaign=learn&utm_content=a")]
    [InlineData("https://example.com/p?x=1", "a", "https://example.com/p?x=1&utm_source=msm&utm_medium=app&utm_campaign=learn&utm_content=a")]
    [InlineData("https://example.com/p#top", "a b", "https://example.com/p?utm_source=msm&utm_medium=app&utm_campaign=learn&utm_content=a%20b#top")]
    public void Tag_appends_utm_before_the_fragment(string url, string content, string expected) =>
        Assert.Equal(expected, LearnLinks.Tag(url, content));

    [Fact]
    public void Only_author_links_are_tagged_and_all_are_https()
    {
        Assert.All(LearnLinks.Docs, l =>
        {
            Assert.False(l.Tracked);
            Assert.Equal(l.Url, LearnLinks.Resolve(l));
            Assert.StartsWith(FeedbackReport.RepoUrl, l.Url);
        });
        Assert.All(LearnLinks.Author, l =>
        {
            Assert.True(l.Tracked);
            Assert.Contains("utm_source=msm", LearnLinks.Resolve(l));
        });
        Assert.All(LearnLinks.Docs.Concat(LearnLinks.Author), l => Assert.StartsWith("https://", l.Url));
        // 링크 ID 는 utm_content 로 나가므로 겹치면 통계가 섞인다.
        var ids = LearnLinks.Docs.Concat(LearnLinks.Author).Select(l => l.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Upsert_replaces_the_same_folder_and_cli()
    {
        var list = new List<SessionPreset>();
        SessionPreset.Upsert(list, new SessionPreset { Name = "결제", Folder = @"D:\lab\pay", Agent = "claude" });
        SessionPreset.Upsert(list, new SessionPreset { Name = "결제 codex", Folder = @"D:\lab\pay", Agent = "codex" });
        SessionPreset.Upsert(list, new SessionPreset { Name = "결제 서버", Folder = @"d:\LAB\pay\", Agent = "CLAUDE" });
        Assert.Equal(["결제 서버", "결제 codex"], list.Select(p => p.Name));
    }

    [Fact]
    public void Presets_survive_a_settings_round_trip()
    {
        var file = Path.Combine(Dir, "settings.json");
        var s = new AppSettings();
        s.Presets.Add(new SessionPreset { Name = "노트", Folder = @"D:\notes", Agent = "codex" });
        s.Save(file);
        var loaded = AppSettings.Load(file);
        var p = Assert.Single(loaded.Presets);
        Assert.Equal(("노트", @"D:\notes", "codex"), (p.Name, p.Folder, p.Agent));
        Assert.Empty(AppSettings.Load(Path.Combine(Dir, "none.json")).Presets);
    }
}
