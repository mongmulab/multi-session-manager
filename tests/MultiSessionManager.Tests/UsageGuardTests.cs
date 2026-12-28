using System.Text.Json.Nodes;
using MultiSessionManager.Delegation;
using MultiSessionManager.Sessions;
using MultiSessionManager.Usage;

namespace MultiSessionManager.Tests;

/// <summary>한도에 가까운 CLI 에 일을 넘기지 않기.</summary>
public sealed class UsageGuardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 3, 0, 0, TimeSpan.Zero);

    private static UsageSnapshot Snap(string agent, params (string Label, double Used, int ResetMinutes)[] windows) =>
        new(agent, windows.Select(w => new UsageWindow(w.Label, w.Used, Now.AddMinutes(w.ResetMinutes))).ToList(), Now);

    [Fact]
    public void Over_picks_the_most_used_window_at_or_above_the_line()
    {
        var s = Snap("codex", ("5h", 91, 60), ("7d", 97, 600));
        Assert.Equal("7d", UsageGuard.Over(s, 90, Now)!.Window.Label);
        Assert.Equal("5h", UsageGuard.Over(Snap("codex", ("5h", 90, 60), ("7d", 40, 600)), 90, Now)!.Window.Label);
        Assert.Null(UsageGuard.Over(Snap("codex", ("5h", 89.9, 60)), 90, Now));
    }

    [Fact]
    public void Off_missing_and_reset_windows_do_not_block()
    {
        Assert.Null(UsageGuard.Over(Snap("codex", ("5h", 99, 60)), 0, Now));
        Assert.Null(UsageGuard.Over(null, 90, Now));
        // 다시 차는 시각이 지났으면 그 값은 지난 창의 것이다.
        Assert.Null(UsageGuard.Over(Snap("codex", ("5h", 99, -5)), 90, Now));
    }

    [Fact]
    public void Note_names_cli_window_percent_and_reset()
    {
        var note = UsageGuard.Note(UsageGuard.Over(Snap("codex", ("5h", 93.4, 60)), 90, Now)!, Now);
        Assert.Contains("Codex", note);
        Assert.Contains("5h", note);
        Assert.Contains("93%", note);
        Assert.Contains(Now.AddMinutes(60).ToLocalTime().ToString("HH:mm"), note);
    }

    [Theory]
    [InlineData("both", "codex", "agy")]       // codex 를 빼면 agy 만
    [InlineData("all", "codex", "agy+claude")]
    [InlineData("codex", "codex", "codex")]    // 다 빠지면 그대로
    [InlineData("both", "", "both")]
    public void Reviewers_near_the_limit_are_left_out(string name, string over, string expected) =>
        Assert.Equal(expected, UsageGuard.FilterReviewers(name, k => over.Split(',').Contains(k)));

    [Fact]
    public async Task Relay_refuses_a_session_near_its_limit_and_marks_it_in_the_list()
    {
        var settings = new AppSettings();
        settings.Delegate.SessionTool = true;
        settings.Delegate.SessionToolConfirm = false;
        var a = new Session(new SessionRecord { Title = "api", Agent = "claude", WorkingDirectory = @"D:\w\a" });
        var b = new Session(new SessionRecord { Title = "tests", Agent = "codex", WorkingDirectory = @"D:\w\b" });
        var delivered = 0;
        var relay = new SessionRelay(() => settings, () => [a, b], _ => true, (_, _) => { delivered++; return Task.FromResult(true); }, _ => true)
        {
            LimitNote = s => s.Record.Agent == "codex" ? "Codex 5h 한도 95% 사용" : null,
        };
        Task<bool> Yes(Session x, Session y, string z) => Task.FromResult(true);
        var (list, _) = await relay.HandleAsync(a, SessionRelay.ListTool, [], Yes);
        Assert.Contains("Codex 5h 한도 95% 사용", list);
        var (text, error) = await relay.HandleAsync(a, SessionRelay.AskTool, new JsonObject { ["session"] = b.Id, ["message"] = "write tests" }, Yes);
        Assert.True(error);
        Assert.Contains("95%", text);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public async Task Chain_stops_before_a_step_whose_cli_is_near_its_limit()
    {
        var settings = new AppSettings();
        var s = new Session(new SessionRecord { Title = "impl", Agent = "codex", WorkingDirectory = @"D:\w" });
        var delivered = 0;
        var relay = new SessionRelay(() => settings, () => [s], _ => true, (_, _) => { delivered++; return Task.FromResult(true); }, _ => true);
        var runner = new ChainRunner(relay, id => id == s.Id ? s : null) { PollInterval = TimeSpan.FromMilliseconds(20), LimitNote = _ => "Codex 5h 한도 92% 사용" };
        var done = new TaskCompletionSource<ChainRun>();
        runner.Finished += r => done.TrySetResult(r);
        runner.Start(new ChainPreset { Name = "c", Steps = [new ChainStep { SessionId = s.Id, Instruction = "go" }] });
        var run = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ChainEnd.UsageLimit, run.End);
        Assert.Equal(0, delivered);
        Assert.Contains("92%", ChainRunner.EndText(run));
    }
}
