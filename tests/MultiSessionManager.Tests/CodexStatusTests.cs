using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

public sealed class CodexStatusTests
{
    private const string Esc = "\u001b";

    [Fact]
    public void Scanner_finds_osc9_with_either_terminator()
    {
        var s = new OscNotificationScanner();
        Assert.Equal(["Agent turn complete"], s.Feed($"hello{Esc}]9;Agent turn complete\u0007 world"));
        Assert.Equal(["Approval requested: rm x", "two"], s.Feed($"{Esc}]9;Approval requested: rm x{Esc}\\{Esc}]9;two\u0007"));
        Assert.Empty(s.Feed("plain text \u0007 bell"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void Scanner_joins_notifications_split_across_chunks(int size)
    {
        var whole = $"before{Esc}[1m bold {Esc}]9;Question: 계속할까요?\u0007after{Esc}]9;done\u0007";
        var s = new OscNotificationScanner();
        var found = new List<string>();
        for (var i = 0; i < whole.Length; i += size)
            found.AddRange(s.Feed(whole.Substring(i, Math.Min(size, whole.Length - i))));
        Assert.Equal(["Question: 계속할까요?", "done"], found);
    }

    [Fact]
    public void Scanner_skips_numeric_subcommands_and_other_osc()
    {
        var s = new OscNotificationScanner();
        Assert.Empty(s.Feed($"{Esc}]9;4;1;50\u0007{Esc}]0;window title\u0007{Esc}]133;A\u0007"));
        Assert.Equal(["2026 plans"], s.Feed($"{Esc}]9;2026 plans\u0007"));
    }

    [Fact]
    public void Scanner_drops_an_unterminated_runaway()
    {
        var s = new OscNotificationScanner();
        Assert.Empty(s.Feed($"{Esc}]9;" + new string('x', 9000)));
        Assert.Equal(["ok"], s.Feed($"{Esc}]9;ok\u0007"));
    }

    [Theory]
    [InlineData("Agent turn complete", AgentActivity.Waiting)]
    [InlineData("Codex: 24321", AgentActivity.Waiting)]
    [InlineData("Approval requested: echo hi > x.txt", AgentActivity.NeedsInput)]
    [InlineData("Question: Which file?", AgentActivity.NeedsInput)]
    [InlineData("Plan mode prompt: Implement this plan?", AgentActivity.NeedsInput)]
    public void Classify(string message, AgentActivity expected) => Assert.Equal(expected, CodexNotifications.Classify(message));

    [Fact]
    public void Enter_after_typing_means_working_but_empty_enter_does_not()
    {
        var typed = false;
        var a = AgentActivity.Waiting;
        a = Session.AfterInputWithoutHooks(a, "\r", ref typed);
        Assert.Equal(AgentActivity.Waiting, a);
        a = Session.AfterInputWithoutHooks(a, "h", ref typed);
        a = Session.AfterInputWithoutHooks(a, "i", ref typed);
        Assert.Equal(AgentActivity.Waiting, a);
        a = Session.AfterInputWithoutHooks(a, "\r", ref typed);
        Assert.Equal(AgentActivity.Working, a);
        Assert.False(typed);
        // 붙여넣기는 한 번에 온다.
        a = Session.AfterInputWithoutHooks(AgentActivity.Unknown, "explain this\r", ref typed);
        Assert.Equal(AgentActivity.Working, a);
        // 포커스 보고 같은 제어 순서는 친 글이 아니다.
        a = Session.AfterInputWithoutHooks(AgentActivity.Waiting, "\u001b[I", ref typed);
        a = Session.AfterInputWithoutHooks(a, "\r", ref typed);
        Assert.Equal(AgentActivity.Waiting, a);
    }

    [Fact]
    public void Escape_stops_and_answering_approval_resumes_work()
    {
        var typed = true;
        Assert.Equal(AgentActivity.Waiting, Session.AfterInputWithoutHooks(AgentActivity.Working, "\u001b", ref typed));
        Assert.False(typed);
        Assert.Equal(AgentActivity.Working, Session.AfterInputWithoutHooks(AgentActivity.NeedsInput, "y", ref typed));
        Assert.Equal(AgentActivity.Waiting, Session.AfterInputWithoutHooks(AgentActivity.NeedsInput, "\u0003", ref typed));
    }

    [Fact]
    public void Codex_is_started_with_terminal_notifications_before_the_subcommand()
    {
        var dir = Path.Combine(Path.GetTempPath(), "msm-codex-args-" + Guid.NewGuid().ToString("N"));
        var codex = new CodexAdapter(@"C:\tools\codex.exe", dir, () => new Dictionary<string, string>());
        var claude = new ClaudeAdapter(@"C:\tools\claude.exe", dir, () => new Dictionary<string, string>());
        var codexRecord = new SessionRecord { Agent = "codex", WorkingDirectory = dir };
        var claudeRecord = new SessionRecord { Agent = "claude", WorkingDirectory = dir };
        Assert.True(((IAgentAdapter)codex).ReportsByTerminalNotifications(codexRecord));
        Assert.False(((IAgentAdapter)claude).ReportsByTerminalNotifications(claudeRecord));
        // 앱은 라우터를 거쳐 묻는다. 라우터가 넘기지 않으면 Codex 알림을 읽지 않는다(0.14.1 까지의 버그).
        IAgentAdapter router = new AgentRouter([claude, codex]);
        Assert.True(router.ReportsByTerminalNotifications(codexRecord));
        Assert.False(router.ReportsByTerminalNotifications(claudeRecord));
        var args = codex.Prepare(new SessionRecord { Agent = "codex", WorkingDirectory = dir, AgentSessionId = "" }, 80, 24).StartInfo.Arguments;
        Assert.Equal(CodexNotifications.Arguments, args.Take(CodexNotifications.Arguments.Count));
    }
}
