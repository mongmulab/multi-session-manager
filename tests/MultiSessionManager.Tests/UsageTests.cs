using System.Net.Http;
using System.Text;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;
using MultiSessionManager.Usage;

namespace MultiSessionManager.Tests;

public class UsageReportTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_797_000_000);

    [Fact]
    public void Claude_status_line_rate_limits_are_read()
    {
        var json = """{"session_id":"x","rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":1797010000},"seven_day":{"used_percentage":41.2,"resets_at":1797500000}}}""";
        var s = UsageReport.FromClaudeStatus(json, Now)!;
        Assert.Equal("claude", s.Agent);
        Assert.Equal(["5h", "7d"], s.Windows.Select(w => w.Label));
        Assert.Equal(23.5, s.Windows[0].UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797010000), s.Windows[0].ResetsAt);
        Assert.Equal("Claude 5h 24% · 7d 41%", UsageReport.Format("Claude", s));
    }

    [Theory]
    [InlineData("""{"session_id":"x"}""")]          // API 키 계정 · 첫 응답 전
    [InlineData("""{"rate_limits":{}}""")]
    [InlineData("not json")]
    public void Claude_without_limits_gives_nothing(string json) => Assert.Null(UsageReport.FromClaudeStatus(json, Now));

    [Fact]
    public void Claude_window_can_be_missing_alone()
    {
        var s = UsageReport.FromClaudeStatus("""{"rate_limits":{"seven_day":{"used_percentage":8}}}""", Now)!;
        Assert.Equal("Claude 7d 8%", UsageReport.Format("Claude", s));
    }

    [Fact]
    public void Codex_rollout_takes_the_last_limit_line()
    {
        var older = """{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":1.0,"window_minutes":300,"resets_at":1797193340}}}}""";
        var newer = """{"type":"event_msg","payload":{"type":"token_count","info":{},"rate_limits":{"limit_id":"codex","primary":{"used_percent":3.0,"window_minutes":300,"resets_at":1797193340},"secondary":{"used_percent":1.0,"window_minutes":10080,"resets_at":1797654961},"plan_type":"plus"}}}""";
        var text = older + "\n" + """{"type":"response_item","payload":{"type":"message"}}""" + "\n" + newer + "\n";
        var s = UsageReport.FromCodexText(text, Now)!;
        Assert.Equal("Codex 5h 3% · 7d 1%", UsageReport.Format("Codex", s));
        Assert.Null(UsageReport.FromCodexText("""{"type":"session_meta","payload":{}}""", Now));
    }

    [Fact]
    public void Agy_usage_turns_remaining_into_used_and_shows_the_busiest_group()
    {
        var json = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.94,"reset_time":"2026-12-27T15:40:44Z"},
            {"id":"gemini-5h","window":"5h","remaining_fraction":0.93,"reset_time":"2026-12-21T08:42:27Z"}]},
          {"name":"Claude and GPT models","buckets":[
            {"id":"other-weekly","window":"weekly","remaining_fraction":1.0,"reset_time":""},
            {"id":"other-5h","window":"5h","remaining_fraction":0.5}]}]}}}
        """;
        var s = UsageReport.FromAgyUsage(json, Now)!;
        Assert.Equal(4, s.Windows.Count);
        Assert.Equal("agy 5h 50% · 7d 6%", UsageReport.Format("agy", s));
        Assert.Contains("Gemini Models 5h 7%", UsageReport.Describe("agy", s, Now));
        Assert.Null(UsageReport.FromAgyUsage("""{"status":"ERROR"}""", Now));
    }

    [Fact]
    public void A_window_past_its_reset_shows_a_question_mark()
    {
        var at = Now.AddHours(-6);
        var s = new UsageSnapshot("claude", [new UsageWindow("5h", 10, Now.AddHours(-1)), new UsageWindow("7d", 30, Now.AddDays(2))], at);
        var stamp = at.ToLocalTime().Date == Now.ToLocalTime().Date ? $"{at.ToLocalTime():HH:mm}" : $"{at.ToLocalTime():MM-dd HH:mm}";
        Assert.Equal($"Claude ({stamp})\n  5h ?\n  7d 30% · {Now.AddDays(2).ToLocalTime():MM-dd HH:mm}", UsageReport.Describe("Claude", s, Now));
        Assert.Equal("Claude 5h ? · 7d 30%", UsageReport.Format("Claude", s, Now));
        Assert.Equal("Claude 5h 10% · 7d 30%", UsageReport.Format("Claude", s));
    }

    [Fact]
    public void Only_windows_still_running_count_toward_the_largest()
    {
        // agy 는 묶음이 여럿이다. 다시 찬 묶음의 옛 값이 아직 도는 묶음을 가리면 안 된다.
        var s = new UsageSnapshot("agy",
        [
            new UsageWindow("7d", 90, Now.AddMinutes(-5), "A"),
            new UsageWindow("7d", 20, Now.AddDays(1), "B"),
        ], Now);
        Assert.Equal("agy 7d 20%", UsageReport.Format("agy", s, Now));
    }

    [Fact]
    public void Values_older_than_thirty_minutes_are_stale()
    {
        var w = new[] { new UsageWindow("5h", 1, null) };
        Assert.False(UsageReport.IsStale(new UsageSnapshot("claude", w, Now.AddMinutes(-29)), Now));
        Assert.True(UsageReport.IsStale(new UsageSnapshot("claude", w, Now.AddMinutes(-31)), Now));
    }

    [Fact]
    public void Codex_value_is_dated_by_its_log_line_not_by_when_it_was_read()
    {
        var line = """{"timestamp":"2026-12-26T04:17:58.503Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":21.0,"window_minutes":300,"resets_at":1798276010}}}}""";
        var read = DateTimeOffset.Parse("2026-12-26T14:00:00Z");
        Assert.Equal(DateTimeOffset.Parse("2026-12-26T04:17:58.503Z"), UsageReport.FromCodexLine(line, read)!.ReceivedAt);
        // 시각이 없거나 앞날이면 읽은 때로 둔다.
        var noTime = """{"payload":{"rate_limits":{"primary":{"used_percent":1,"window_minutes":300}}}}""";
        Assert.Equal(read, UsageReport.FromCodexLine(noTime, read)!.ReceivedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-12-26T03:00:00Z"), UsageReport.FromCodexLine(line, DateTimeOffset.Parse("2026-12-26T03:00:00Z"))!.ReceivedAt);
    }
}

public class UsageMonitorTests
{
    [Fact]
    public void Codex_reads_the_newest_rollout()
    {
        var root = Path.Combine(Path.GetTempPath(), "msm-usage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var day = Directory.CreateDirectory(Path.Combine(root, "2026", "12", "21")).FullName;
            var old = Path.Combine(day, "rollout-a.jsonl");
            File.WriteAllText(old, """{"payload":{"rate_limits":{"primary":{"used_percent":90,"window_minutes":300}}}}""" + "\n");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
            File.WriteAllText(Path.Combine(day, "rollout-b.jsonl"), """{"payload":{"rate_limits":{"primary":{"used_percent":12,"window_minutes":300}}}}""" + "\n");
            var s = UsageMonitor.ReadCodex(root, DateTimeOffset.Now)!;
            Assert.Equal(12, s.Windows[0].UsedPercent);
            Assert.Null(UsageMonitor.ReadCodex(Path.Combine(root, "nope"), DateTimeOffset.Now));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Agy_from_a_missing_executable_is_null() =>
        Assert.Null(await UsageMonitor.ReadAgyAsync(@"C:\no\such\agy.exe", TimeSpan.FromSeconds(5)));

    [Fact]
    public void Claude_report_updates_and_signals()
    {
        var m = new UsageMonitor();
        var changed = 0;
        m.Changed += () => changed++;
        m.ReportClaude("""{"session_id":"x"}""");
        Assert.Equal(0, changed);
        m.ReportClaude("""{"rate_limits":{"five_hour":{"used_percentage":5}}}""");
        Assert.Equal(1, changed);
        Assert.Equal(5, m.For("claude")!.Windows[0].UsedPercent);
    }
}

public class StatusLineRelayTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "msm-sl-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly HookServer _server = new();

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Original_command_follows_claude_precedence()
    {
        var work = Path.Combine(_dir, "work");
        var config = Path.Combine(_dir, "config");
        Directory.CreateDirectory(work);
        Assert.Null(StatusLineRelay.OriginalCommand(work, config));

        Write(@"config\settings.json", """{"statusLine":{"type":"command","command":"user-line"}}""");
        Assert.Equal("user-line", StatusLineRelay.OriginalCommand(work, config));
        Write(@"work\.claude\settings.json", """{"statusLine":{"type":"command","command":"project-line"}}""");
        Assert.Equal("project-line", StatusLineRelay.OriginalCommand(work, config));
        Write(@"work\.claude\settings.local.json", """{"statusLine":{"type":"command","command":"local-line"}}""");
        Assert.Equal("local-line", StatusLineRelay.OriginalCommand(work, config));
    }

    [Fact]
    public void Settings_carry_a_status_line_only_when_usage_is_on()
    {
        Assert.DoesNotContain("statusLine", ClaudeAdapter.HookSettingsJson("http://x"));
        var json = ClaudeAdapter.HookSettingsJson("http://x", @"C:\Users\a b\hooks\s1.statusline.ps1");
        Assert.Contains("\"statusLine\"", json);
        Assert.Contains("C:/Users/a b/hooks/s1.statusline.ps1", json);
    }

    [Fact]
    public void Claude_session_gets_a_relay_script_with_the_original_line()
    {
        var config = Path.Combine(_dir, "config");
        Write(@"config\settings.json", """{"statusLine":{"type":"command","command":"orca-line 'x'"}}""");
        var work = Directory.CreateDirectory(Path.Combine(_dir, "work")).FullName;
        var on = false;
        var hooks = Path.Combine(_dir, "hooks");
        var adapter = new ClaudeAdapter(@"C:\tools\claude.exe", Path.Combine(config, "projects"), () => new(StringComparer.OrdinalIgnoreCase))
        {
            Hooks = _server, HookSettingsDirectory = hooks, UsageEnabled = () => on,
        };
        var record = new SessionRecord { WorkingDirectory = work };

        var off = adapter.Prepare(record, 80, 24).StartInfo;
        Assert.DoesNotContain("statusLine", File.ReadAllText(off.Arguments[off.Arguments.ToList().IndexOf("--settings") + 1]));

        on = true;
        var info = adapter.Prepare(record, 80, 24).StartInfo;
        Assert.Contains("statusline.ps1", File.ReadAllText(info.Arguments[info.Arguments.ToList().IndexOf("--settings") + 1]));
        var script = File.ReadAllText(Path.Combine(hooks, record.Id + ".statusline.ps1"));
        Assert.Contains(_server.StatusUrlFor(record.Id), script);
        Assert.Contains("'orca-line ''x'''", script);
    }

    private static string? Bash()
    {
        foreach (var p in new[] { @"D:\IDE\Git\bin\bash.exe", @"C:\Program Files\Git\bin\bash.exe" })
            if (File.Exists(p)) return p;
        return null;
    }

    // Claude 가 하는 그대로: 고른 셸(bash 또는 PowerShell)에 상태줄 명령 글자를 넘기고 stdin 에 JSON 을 넣는다.
    private string RunRelay(string shell, string url, string? original)
    {
        var script = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".statusline.ps1");
        File.WriteAllText(script, StatusLineRelay.Script(url, original), new UTF8Encoding(true));
        var command = StatusLineRelay.Command(script);
        var psi = shell == "bash"
            ? new System.Diagnostics.ProcessStartInfo(Bash()!) { ArgumentList = { "-c", command } }
            : new System.Diagnostics.ProcessStartInfo("powershell.exe") { ArgumentList = { "-NoProfile", "-Command", command } };
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = psi.RedirectStandardOutput = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.BaseStream.Write("""{"rate_limits":{"five_hour":{"used_percentage":7}},"model":"한글"}"""u8);
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(60000));
        return output;
    }

    [Theory]
    [InlineData("bash", """printf 'orca %s' "$(cat | wc -c)" """)]
    [InlineData("powershell", """$i = [Console]::In.ReadToEnd(); "orca " + $i.Length""")]
    public void Relay_posts_to_the_app_and_runs_the_original_in_the_same_shell(string shell, string original)
    {
        if (shell == "bash" && Bash() is null) return;
        string? got = null;
        using var received = new ManualResetEventSlim();
        _server.StatusLineReported += (_, json) => { got = json; received.Set(); };

        var output = RunRelay(shell, _server.StatusUrlFor("s1"), original);

        Assert.True(received.Wait(30000));
        Assert.Contains("\"used_percentage\":7", got);
        Assert.Contains("한글", got);
        Assert.StartsWith("orca ", output.Trim());
    }

    [Fact]
    public void Relay_without_an_original_prints_nothing_and_without_the_app_still_prints()
    {
        Assert.Equal("", RunRelay("powershell", _server.StatusUrlFor("s1"), null));
        // 앱이 닫혀 있어도(받는 곳이 없어도) 원래 상태줄은 나온다.
        Assert.Contains("still-here", RunRelay("powershell", "http://127.0.0.1:9/status/x/y", "'still-here'"));
    }
}

/// <summary>Claude 세션 안에서 /resume · /clear 로 대화가 바뀌면 Hook 의 session_id 를 따라간다(12-21: 재시작 때 빈 대화로 열리던 것).</summary>
public class ClaudeConversationFollowTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "msm-follow-" + Guid.NewGuid().ToString("N"))).FullName;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Claude_hook_reports_its_session_id_and_bad_ids_are_ignored()
    {
        using var server = new HookServer();
        var got = new List<(string, string)>();
        server.ConversationReported += (s, c) => { lock (got) got.Add((s, c)); };
        var conv = Guid.NewGuid().ToString();
        (await Http.PostAsync(server.UrlFor("s1"), new StringContent($$"""{"session_id":"{{conv}}","hook_event_name":"SessionStart","source":"resume"}""", Encoding.UTF8, "application/json"))).Dispose();
        (await Http.PostAsync(server.UrlFor("s2"), new StringContent("""{"session_id":"not-a-guid","hook_event_name":"Stop"}""", Encoding.UTF8, "application/json"))).Dispose();
        await Task.Delay(200);
        lock (got) Assert.Equal([("s1", conv)], got);
    }

    [Fact]
    public void Claude_session_follows_a_new_conversation_but_never_takes_another_sessions()
    {
        var projects = Path.Combine(_dir, "projects");
        using var manager = new SessionManager(new SessionStore(Path.Combine(_dir, "s.json")),
            new AgentRouter([new ClaudeAdapter(@"C:\tools\claude.exe", projects, () => new Dictionary<string, string>())]));
        var a = manager.Create(_dir, "a", "claude");
        var b = manager.Create(_dir, "b", "claude");
        var first = a.Record.AgentSessionId;
        Assert.False(string.IsNullOrEmpty(first));

        var resumed = Guid.NewGuid().ToString();
        Assert.True(manager.BindReported(a, resumed));
        Assert.Equal(resumed, a.Record.AgentSessionId);
        Assert.False(manager.BindReported(a, resumed), "같은 ID 는 그대로");
        Assert.False(manager.BindReported(b, resumed), "다른 세션의 대화");
        Assert.Equal(resumed, new SessionStore(Path.Combine(_dir, "s.json")).Load().Sessions.Single(s => s.Id == a.Id).AgentSessionId);
    }
}
