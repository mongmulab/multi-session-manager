using MultiSessionManager.Agents;

namespace MultiSessionManager.Tests;

public sealed class AppSettingsTests
{
    private static string TempFile() => Path.Combine(Path.GetTempPath(), "msm-settings-" + Guid.NewGuid().ToString("N"), "settings.json");

    [Fact]
    public void Missing_file_gives_defaults()
    {
        var s = AppSettings.Load(TempFile());
        Assert.Equal("auto", s.Language);
        Assert.Null(s.ClaudePath);
        Assert.False(s.WelcomeShown);
    }

    [Fact]
    public void Round_trip()
    {
        var file = TempFile();
        new AppSettings { Language = "en", ClaudePath = @"C:\tools\claude.exe", WelcomeShown = true }.Save(file);
        var s = AppSettings.Load(file);
        Assert.Equal("en", s.Language);
        Assert.Equal(@"C:\tools\claude.exe", s.ClaudePath);
        Assert.True(s.WelcomeShown);
        Assert.False(File.Exists(file + ".tmp"));
    }

    [Fact]
    public void Broken_file_gives_defaults_instead_of_crashing()
    {
        var file = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{ not json");
        Assert.Equal("auto", AppSettings.Load(file).Language);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("\"C:\\a b\\claude.exe\"", "C:\\a b\\claude.exe")]
    [InlineData("  C:\\x\\claude.cmd ", "C:\\x\\claude.cmd")]
    public void Normalize_path(string? input, string? expected) => Assert.Equal(expected, AppSettings.NormalizePath(input));
}

public sealed class CliProbeTests
{
    [Theory]
    [InlineData("2.1.0 (Claude Code)\n", "2.1.0 (Claude Code)")]
    [InlineData("\n\n  codex-cli 0.40.0  \r\n", "codex-cli 0.40.0")]
    [InlineData("\u001b[32m0.9.1\u001b[0m\n", "0.9.1")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void First_line(string? output, string? expected) => Assert.Equal(expected, CliProbe.FirstLine(output));

    [Fact]
    public void Long_line_is_cut() => Assert.Equal(80, CliProbe.FirstLine(new string('x', 200))!.Length);

    // npm 으로 깐 CLI 는 .cmd 다. 공백 있는 폴더에서도 cmd.exe 를 거쳐 버전을 읽어야 한다.
    [Fact]
    public void Reads_version_from_cmd_in_folder_with_spaces()
    {
        var dir = Path.Combine(Path.GetTempPath(), "msm probe " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cmd = Path.Combine(dir, "fakecli.cmd");
        File.WriteAllText(cmd, "@echo off\r\nif \"%1\"==\"--version\" echo fakecli 1.2.3\r\n");
        Assert.Equal("fakecli 1.2.3", CliProbe.ReadVersion(cmd, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Hanging_cli_times_out()
    {
        var dir = Path.Combine(Path.GetTempPath(), "msm-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cmd = Path.Combine(dir, "slow.cmd");
        File.WriteAllText(cmd, "@echo off\r\nping -n 30 127.0.0.1 >nul\r\n");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(CliProbe.ReadVersion(cmd, TimeSpan.FromSeconds(1)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Missing_file_gives_null() =>
        Assert.Null(CliProbe.ReadVersion(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N") + ".exe"), TimeSpan.FromSeconds(2)));
}

public sealed class FeedbackReportTests
{
    [Fact]
    public void Redacts_profile_user_machine_and_secrets()
    {
        var text = @"C:\Users\Alice\proj open · alice@ALICE-PC · key sk-ant-abcdefghijklmnop · http://127.0.0.1:5000/hook/0123456789abcdef0123/s1 · D:\work";
        var r = FeedbackReport.Redact(text, @"C:\Users\Alice", "alice", "ALICE-PC");
        Assert.DoesNotContain("Alice", r, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"%USERPROFILE%\proj", r);
        Assert.Contains("<user>@<pc>", r);
        Assert.Contains("<secret>", r);
        Assert.Contains("/hook/<token>/", r);
        Assert.Contains(@"D:\work", r);
    }

    [Fact]
    public void Short_user_name_is_left_alone()
    {
        // "jo" 같은 짧은 이름을 가리면 "job", "major" 의 일부까지 망가진다.
        var r = FeedbackReport.Redact("job major jo", "", "jo", "pc");
        Assert.Equal("job major jo", r);
    }

    [Fact]
    public void Body_has_only_chosen_sections()
    {
        var body = FeedbackReport.Body(new FeedbackReport.Input(true, "t", "what happened", null, null));
        Assert.Contains("what happened", body);
        Assert.Single(body.Split('\n'), l => l.StartsWith("### "));

        var full = FeedbackReport.Body(new FeedbackReport.Input(true, "t", "d", "- App: v1", "line1\nline2"));
        Assert.Equal(3, full.Split('\n').Count(l => l.StartsWith("### ")));
        Assert.Contains("```\nline1\nline2", full.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Title_has_kind_prefix()
    {
        Assert.Equal("[bug] x", FeedbackReport.Title(new FeedbackReport.Input(true, " x ", "", null, null)));
        Assert.Equal("[idea] y", FeedbackReport.Title(new FeedbackReport.Input(false, "y", "", null, null)));
    }

    [Fact]
    public void Short_report_goes_into_url_whole()
    {
        var (url, truncated) = FeedbackReport.IssueUrl("[bug] 한글 제목", "본문 & 기호 #1");
        Assert.False(truncated);
        Assert.StartsWith(FeedbackReport.RepoUrl + "/issues/new?title=", url.AbsoluteUri);
        Assert.Contains(Uri.EscapeDataString("본문 & 기호 #1"), url.AbsoluteUri);
    }

    [Fact]
    public void Long_report_is_cut_to_fit()
    {
        var body = string.Concat(Enumerable.Repeat("가나다라 log line\n", 2000));
        var (url, truncated) = FeedbackReport.IssueUrl("t", body);
        Assert.True(truncated);
        Assert.True(url.AbsoluteUri.Length <= FeedbackReport.MaxUrlLength, $"{url.AbsoluteUri.Length}");
    }

    [Fact]
    public void Tail_log_reads_last_lines_while_file_is_open()
    {
        var file = Path.Combine(Path.GetTempPath(), "msm-log-" + Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(file, string.Join("\r\n", Enumerable.Range(1, 100).Select(i => $"line {i}")) + "\r\n");
        using var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        var tail = FeedbackReport.TailLog(file, 3);
        Assert.Equal("line 98\nline 99\nline 100", tail);
        Assert.Null(FeedbackReport.TailLog(file + ".none", 3));
    }

    [Fact]
    public void Environment_lists_every_cli()
    {
        var env = FeedbackReport.Environment("v9.9.9", [
            new CliInfo("claude", "Claude Code", @"C:\c.exe", "2.1.0", true, ""),
            new CliInfo("codex", "Codex CLI", null, null, false, ""),
        ]);
        Assert.Contains("v9.9.9", env);
        Assert.Contains("Claude Code: 2.1.0", env);
        Assert.Contains("Codex CLI: -", env);
    }
}
