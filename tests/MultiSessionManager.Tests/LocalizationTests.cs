using System.Globalization;
using System.Text.RegularExpressions;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void Both_languages_have_the_same_keys()
    {
        Assert.Empty(Strings.Ko.Keys.Except(Strings.En.Keys));
        Assert.Empty(Strings.En.Keys.Except(Strings.Ko.Keys));
    }

    [Fact]
    public void Placeholders_match_between_languages()
    {
        static string Holes(string s) => string.Join(",", Regex.Matches(s, @"\{\d+\}").Select(m => m.Value).Order());
        var mismatched = Strings.Ko.Where(kv => Holes(kv.Value) != Holes(Strings.En[kv.Key])).Select(kv => kv.Key).ToList();
        Assert.Empty(mismatched);
    }

    [Fact]
    public void No_empty_text() =>
        Assert.Empty(Strings.Ko.Concat(Strings.En).Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key));

    // 소스에서 쓰는 열쇠가 표에 다 있는지. 없으면 화면에 열쇠 글자가 그대로 나온다.
    [Fact]
    public void Every_key_used_in_source_exists()
    {
        var src = Path.Combine(RepoRoot(), "src", "MultiSessionManager");
        var used = new HashSet<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.xaml", SearchOption.AllDirectories).Where(NotBuildOutput))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"\{l:T ([\w.]+)\}"))
                used.Add(m.Groups[1].Value);
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories).Where(NotBuildOutput))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"Loc\.[TF]\(""([\w.]+)"""))
                used.Add(m.Groups[1].Value);

        Assert.True(used.Count > 50, $"열쇠를 {used.Count}개만 찾았습니다. 찾는 식이 틀렸을 수 있습니다.");
        var missing = used.Where(k => !Strings.Ko.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    // 손으로 쓴 한국어 글자가 화면 코드에 남아 있으면 영어 화면에 섞여 나온다. 주석과 실행 기록(AppLog)은 빼고 본다.
    [Fact]
    public void Xaml_has_no_hard_coded_korean()
    {
        var src = Path.Combine(RepoRoot(), "src", "MultiSessionManager");
        var offenders = Directory.EnumerateFiles(src, "*.xaml", SearchOption.AllDirectories).Where(NotBuildOutput)
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, i, line)))
            .Where(x => !x.line.TrimStart().StartsWith("<!--") && Regex.IsMatch(x.line, "[가-힣]"))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}")
            .ToList();
        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("ko", "en-US", "ko")]
    [InlineData("en", "ko-KR", "en")]
    [InlineData("EN", "ko-KR", "en")]
    [InlineData("auto", "ko-KR", "ko")]
    [InlineData("auto", "en-US", "en")]
    [InlineData("auto", "ja-JP", "en")]
    [InlineData(null, "ko-KR", "ko")]
    [InlineData("fr", "ko-KR", "ko")]
    public void Resolve_language(string? setting, string culture, string expected) =>
        Assert.Equal(expected, Loc.Resolve(setting, new CultureInfo(culture)));

    [Fact]
    public void Unknown_key_shows_the_key() => Assert.Equal("no.such.key", Loc.T("no.such.key"));

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MultiSessionManager.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("저장소 루트를 찾지 못했습니다");
    }

    private static bool NotBuildOutput(string path) =>
        !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
        !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}");
}
