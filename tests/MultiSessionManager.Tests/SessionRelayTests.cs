using System.Text.Json.Nodes;
using MultiSessionManager.Delegation;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>세션끼리 일 넘기기: MCP 도구 → SessionRelay → 받는 세션 입력칸.</summary>
public sealed class SessionRelayTests
{
    private sealed class Rig
    {
        public readonly AppSettings Settings = new();
        public readonly List<Session> Sessions = [];
        public readonly HashSet<string> Busy = [];
        public readonly List<(string To, string Text)> Delivered = [];
        public bool ConfirmAnswer = true;
        public int Confirms;
        public DateTimeOffset Clock = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        public readonly SessionRelay Relay;
        public readonly Session A;
        public readonly Session B;

        public Rig()
        {
            Settings.Delegate.SessionTool = true;
            Settings.Delegate.SessionToolConfirm = false;
            A = Add("api", "claude");
            B = Add("tests", "codex");
            Relay = new SessionRelay(() => Settings, () => Sessions, s => !Busy.Contains(s.Id),
                (s, text) =>
                {
                    Delivered.Add((s.Id, text));
                    Busy.Add(s.Id); // 넣으면 받는 쪽은 작업 중이 된다.
                    return Task.FromResult(true);
                },
                isRunning: _ => true) { Now = () => Clock };
        }

        public Session Add(string title, string agent)
        {
            var s = new Session(new SessionRecord { Title = title, Agent = agent, WorkingDirectory = @"D:\w\" + title });
            Sessions.Add(s);
            return s;
        }

        public Task<(string Text, bool IsError)> Call(Session from, string tool, JsonObject? args = null) =>
            Relay.HandleAsync(from, tool, args ?? [], (_, _, _) =>
            {
                Confirms++;
                return Task.FromResult(ConfirmAnswer);
            });

        public async Task<string> Ask(Session from, Session to, string message = "write tests for Parse()")
        {
            var (text, error) = await Call(from, SessionRelay.AskTool, new JsonObject { ["session"] = to.Id, ["message"] = message });
            Assert.False(error, text);
            return System.Text.RegularExpressions.Regex.Match(text, @"r-[0-9a-f]{8}").Value;
        }
    }

    [Fact]
    public async Task Off_by_default()
    {
        var rig = new Rig();
        rig.Settings.Delegate.SessionTool = false;
        var (_, error) = await rig.Call(rig.A, SessionRelay.ListTool);
        Assert.True(error);
        Assert.False(new DelegateOptions().SessionTool);
        Assert.True(new DelegateOptions().SessionToolConfirm);
    }

    [Fact]
    public async Task List_marks_self_and_busy_sessions()
    {
        var rig = new Rig();
        var c = rig.Add("docs", "agy");
        rig.Busy.Add(c.Id);
        var (text, error) = await rig.Call(rig.A, SessionRelay.ListTool);
        Assert.False(error);
        Assert.Contains($"{rig.A.Id} · api · Claude · {Localization.Loc.T("relay.state.self")}", text);
        Assert.Contains($"{rig.B.Id} · tests · Codex · {Localization.Loc.T("relay.state.ready")}", text);
        Assert.Contains($"{c.Id} · docs · agy · {Localization.Loc.T("relay.state.busy")}", text);
    }

    [Fact]
    public async Task Ask_types_an_envelope_with_the_request_id_into_the_other_session_and_the_answer_comes_back()
    {
        var rig = new Rig();
        var id = await rig.Ask(rig.A, rig.B);
        var (to, typed) = Assert.Single(rig.Delivered);
        Assert.Equal(rig.B.Id, to);
        Assert.Contains("write tests for Parse()", typed);
        Assert.Contains(id, typed);
        Assert.Contains("answer_request", typed);

        // 아직 답이 없으면 기다리는 중이라고 말한다.
        var (pending, _) = await rig.Call(rig.A, SessionRelay.GetTool, new JsonObject { ["request_id"] = id });
        Assert.Contains("tests", pending);
        Assert.DoesNotContain("12 tests", pending);

        // 기다리는 사이 B 가 답한다.
        var wait = rig.Call(rig.A, SessionRelay.GetTool, new JsonObject { ["request_id"] = id, ["wait_seconds"] = 30 });
        Assert.False(wait.IsCompleted);
        var (ack, ackError) = await rig.Call(rig.B, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = id, ["answer"] = "added 12 tests, all pass" });
        Assert.False(ackError, ack);
        var (answer, error) = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(error);
        Assert.Contains("added 12 tests, all pass", answer);

        var (again, againError) = await rig.Call(rig.B, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = id, ["answer"] = "x" });
        Assert.True(againError, again);
    }

    [Fact]
    public async Task Only_the_receiver_may_answer_and_only_the_sender_may_read()
    {
        var rig = new Rig();
        var c = rig.Add("docs", "agy");
        var id = await rig.Ask(rig.A, rig.B);
        Assert.True((await rig.Call(c, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = id, ["answer"] = "fake" })).IsError);
        Assert.True((await rig.Call(rig.A, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = id, ["answer"] = "fake" })).IsError);
        Assert.True((await rig.Call(c, SessionRelay.GetTool, new JsonObject { ["request_id"] = id })).IsError);
    }

    [Fact]
    public async Task Refuses_self_busy_unknown_and_a_second_open_request()
    {
        var rig = new Rig();
        Assert.True((await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = rig.A.Id, ["message"] = "x" })).IsError);
        Assert.True((await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = "nope", ["message"] = "x" })).IsError);
        Assert.True((await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = rig.B.Id, ["message"] = "  " })).IsError);
        Assert.True((await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = rig.B.Id, ["message"] = new string('x', SessionRelay.MaxMessageChars + 1) })).IsError);

        rig.Busy.Add(rig.B.Id);
        var (busy, error) = await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = rig.B.Id, ["message"] = "x" });
        Assert.True(error, busy);
        Assert.Empty(rig.Delivered);

        rig.Busy.Clear();
        await rig.Ask(rig.A, rig.B);
        rig.Busy.Clear(); // B 가 입력을 기다리는 것처럼 보여도 앞 요청이 열려 있으면 받지 않는다.
        var c = rig.Add("docs", "agy");
        var (second, secondError) = await rig.Call(c, SessionRelay.AskTool, new JsonObject { ["session"] = rig.B.Id, ["message"] = "y" });
        Assert.True(secondError, second);
        Assert.Single(rig.Delivered);
    }

    [Fact]
    public async Task Finds_a_session_by_its_unique_title()
    {
        var rig = new Rig();
        var (text, error) = await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = "TESTS", ["message"] = "x" });
        Assert.False(error, text);
        rig.Add("tests", "agy");
        Assert.Null(rig.Relay.Find("tests"));
    }

    [Fact]
    public async Task Turn_end_without_answer_is_reported_and_closing_the_session_too()
    {
        var rig = new Rig();
        var id = await rig.Ask(rig.A, rig.B);
        var wait = rig.Call(rig.A, SessionRelay.GetTool, new JsonObject { ["request_id"] = id, ["wait_seconds"] = 30 });
        await rig.Relay.OnTurnEndedAsync(rig.B, TimeSpan.Zero);
        var (text, error) = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(error);
        Assert.Equal(Localization.Loc.F("relay.noAnswer", "tests"), text);

        var c = rig.Add("docs", "agy");
        var id2 = await rig.Ask(rig.A, c);
        rig.Relay.Forget(c);
        var (gone, goneError) = await rig.Call(rig.A, SessionRelay.GetTool, new JsonObject { ["request_id"] = id2 });
        Assert.True(goneError, gone);
    }

    [Fact]
    public async Task Answer_sent_just_before_the_turn_end_still_counts()
    {
        var rig = new Rig();
        var id = await rig.Ask(rig.A, rig.B);
        var ended = rig.Relay.OnTurnEndedAsync(rig.B, TimeSpan.FromMilliseconds(200));
        await rig.Call(rig.B, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = id, ["answer"] = "done" });
        await ended;
        var (text, _) = await rig.Call(rig.A, SessionRelay.GetTool, new JsonObject { ["request_id"] = id });
        Assert.Contains("done", text);
    }

    [Fact]
    public async Task Confirmation_and_hourly_quota()
    {
        var rig = new Rig();
        rig.Settings.Delegate.SessionToolConfirm = true;
        rig.ConfirmAnswer = false;
        var (declined, error) = await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = rig.B.Id, ["message"] = "x" });
        Assert.True(error, declined);
        Assert.Equal(1, rig.Confirms);
        Assert.Empty(rig.Delivered);

        rig.ConfirmAnswer = true;
        rig.Settings.Delegate.SessionMaxPerHour = 2;
        for (var i = 0; i < 2; i++)
        {
            await rig.Ask(rig.A, rig.B);
            await rig.Relay.OnTurnEndedAsync(rig.B, TimeSpan.Zero);
            rig.Busy.Clear();
        }
        var (limited, limitedError) = await rig.Call(rig.A, SessionRelay.AskTool, new JsonObject { ["session"] = rig.B.Id, ["message"] = "x" });
        Assert.True(limitedError, limited);
        rig.Clock += TimeSpan.FromMinutes(61);
        await rig.Ask(rig.A, rig.B);
    }

    [Fact]
    public void Control_characters_cannot_break_out_of_the_paste()
    {
        var cleaned = SessionRelay.Clean("line1\r\nline2\u001b[201~\rrm -rf /\u0003\tend\u0007");
        Assert.DoesNotContain('\u001b', cleaned);
        Assert.DoesNotContain('\u0003', cleaned);
        Assert.DoesNotContain('\r', cleaned);
        Assert.Equal("line1\nline2[201~rm -rf /\tend", cleaned);
    }

    // ── MCP 서버의 도구 묶음 ──

    private static async Task<IEnumerable<string>> ToolNames(DelegateMcpServer server)
    {
        var reply = await server.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }.ToJsonString());
        return reply!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
    }

    [Fact]
    public async Task Server_offers_only_the_groups_in_the_address()
    {
        Task<(string, bool)> Forward(string tool, JsonObject args) => Task.FromResult((tool, false));
        Assert.Equal(["request_review", "review_status", "review_result"], await ToolNames(new DelegateMcpServer(Forward)));
        Assert.Equal(SessionRelay.Tools.Concat(TaskBoard.Tools), await ToolNames(new DelegateMcpServer(Forward, "sessions")));
        Assert.Equal(11, (await ToolNames(new DelegateMcpServer(Forward, "review,sessions"))).Count());

        var reviewOnly = new DelegateMcpServer(Forward, "review");
        var reply = await reviewOnly.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "ask_session", ["arguments"] = new JsonObject() },
        }.ToJsonString());
        Assert.True(reply!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public void Address_carries_the_groups_and_the_server_posts_without_them()
    {
        var o = new DelegateOptions { AgentTool = true, Mode = "manual", SessionTool = true };
        Assert.Equal("http://127.0.0.1:1/delegate/t/s?tools=review,sessions", ReviewLaunch.UrlFor("http://127.0.0.1:1/delegate/t/s", o));
        o.AgentTool = false;
        Assert.Equal("http://127.0.0.1:1/delegate/t/s?tools=sessions", ReviewLaunch.UrlFor("http://127.0.0.1:1/delegate/t/s", o));
        o.SessionTool = false;
        Assert.Null(ReviewLaunch.UrlFor("http://127.0.0.1:1/delegate/t/s", o));

        var (url, groups) = DelegateMcpServer.SplitUrl("http://127.0.0.1:1/delegate/t/s?tools=review,sessions");
        Assert.Equal("http://127.0.0.1:1/delegate/t/s", url);
        Assert.Equal("review,sessions", groups);
        Assert.True(DelegateMcpServer.IsLocalUrl(url));
        Assert.Null(DelegateMcpServer.SplitUrl("http://127.0.0.1:1/delegate/t/s").Groups);
    }

    [Fact]
    public void Reading_and_answering_are_auto_approved_but_sending_is_not()
    {
        var claude = ReviewLaunch.ClaudeAllowedTools[1];
        Assert.Contains("mcp__msm_review__get_answer", claude);
        Assert.Contains("mcp__msm_review__answer_request", claude);
        Assert.DoesNotContain("ask_session", claude);
        Assert.DoesNotContain("request_review", claude);
        var codex = ReviewLaunch.CodexArguments(@"C:\app\msm.exe", "http://127.0.0.1:1/delegate/t/s");
        Assert.Contains("mcp_servers.msm_review.tools.list_sessions.approval_mode='approve'", codex);
        Assert.DoesNotContain(codex, a => a.Contains("ask_session"));
    }
}
