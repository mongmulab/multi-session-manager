using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using MultiSessionManager.Delegation;
using MultiSessionManager.Messaging;

namespace MultiSessionManager.Tests;

/// <summary>Slack 연결 1단계: 명령 해석 · 받아들일 메시지 · 글 만들기 · 봉투 해석.</summary>
public sealed class SlackTests
{
    private static IEnumerable<string> BlockTexts(System.Text.Json.Nodes.JsonArray blocks) =>
        blocks.Select(b => b!["text"]?["text"]?.GetValue<string>()
            ?? string.Join(" ", b["elements"]?.AsArray().Select(e => e!["text"]!.GetValue<string>()) ?? []));

    [Fact]
    public void Notice_blocks_show_icon_title_screen_and_hint()
    {
        var v = new SlackSessionView(2, "s", "game <dev>", "입력 대기", "Claude", "proj", false, MultiSessionManager.Agents.AgentActivity.Waiting);
        var blocks = SlackBlocks.Notice(v, MultiSessionManager.Agents.AgentActivity.Waiting, "작업을 마쳤습니다.", "● done\n❯", 10, false);
        var types = blocks.Select(b => b!["type"]!.GetValue<string>()).ToList();
        Assert.Equal(["section", "context", "section", "context"], types);
        var texts = BlockTexts(blocks).ToList();
        Assert.StartsWith(":white_check_mark: *game &lt;dev&gt;*", texts[0]);
        Assert.StartsWith("```", texts[2]);
        Assert.Contains("보기 2", texts[3]);
    }

    [Fact]
    public void Long_screens_fit_in_a_section()
    {
        var screen = string.Join("\n", Enumerable.Range(0, 40).Select(i => new string('&', 200)));
        var code = SlackBlocks.Code(screen, 40)!["text"]!["text"]!.GetValue<string>();
        Assert.True(code.Length <= 3000, code.Length.ToString());
        Assert.StartsWith("```\n…", code);
        Assert.EndsWith("\n```", code);
    }

    [Fact]
    public void List_blocks_split_and_mark_state()
    {
        var views = Enumerable.Range(1, 40).Select(i => new SlackSessionView(i, "s" + i, new string('n', 60), "확인 필요", "Codex", "f", true,
            MultiSessionManager.Agents.AgentActivity.NeedsInput)).ToList();
        var blocks = SlackBlocks.List(views);
        Assert.Equal("header", blocks[0]!["type"]!.GetValue<string>());
        Assert.True(blocks.Count > 3);
        Assert.All(BlockTexts(blocks), t => Assert.True(t.Length <= 3000));
        Assert.Contains(":large_orange_circle:", BlockTexts(blocks).ElementAt(1));
        var off = new SlackSessionView(1, "s", "t", "끝남", "Claude", "f", Running: false);
        Assert.Equal(":white_circle:", SlackBlocks.Dot(off));
    }

    [Theory]
    [InlineData("보내기 2 테스트 돌려줘", SlackCommandKind.Send, "2", "테스트 돌려줘")]
    [InlineData("send planner fix the bug\nthen commit", SlackCommandKind.Send, "planner", "fix the bug\nthen commit")]
    [InlineData("보내기 2", SlackCommandKind.Send, "2", "")]
    [InlineData("승인", SlackCommandKind.Approve, "", "")]
    [InlineData("승인 3", SlackCommandKind.Approve, "3", "")]
    [InlineData("yes", SlackCommandKind.Approve, "", "")]
    [InlineData("거절 2", SlackCommandKind.Deny, "2", "")]
    [InlineData("선택 1", SlackCommandKind.Pick, "", "1")]
    [InlineData("선택 2 3", SlackCommandKind.Pick, "2", "3")]
    [InlineData("중지 2", SlackCommandKind.Stop, "2", "")]
    public void Parses_input_commands(string text, SlackCommandKind kind, string argument, string body)
    {
        var c = SlackCommand.Parse(text);
        Assert.Equal(kind, c.Kind);
        Assert.Equal(argument, c.Argument);
        Assert.Equal(body, c.Text);
        Assert.True(c.IsInput);
    }

    [Fact]
    public void Queries_are_not_input() =>
        Assert.DoesNotContain(new[] { "목록", "보기 1", "도움", "게임 상황" }, t => SlackCommand.Parse(t).IsInput);

    [Theory]
    [InlineData("a &lt;b&gt; &amp;&amp; c", "a <b> && c")]
    [InlineData("열어 <https://example.com>", "열어 https://example.com")]
    [InlineData("<http://a.com|a.com> 확인", "a.com 확인")]
    [InlineData("<@U123ABC> 봐", "@U123ABC 봐")]
    [InlineData("<#C1|일반>", "#일반")]
    [InlineData("<!here>", "@here")]
    public void Plain_undoes_slack_formatting(string slack, string plain) => Assert.Equal(plain, SlackText.Plain(slack));

    [Fact]
    public void Input_text_drops_control_characters()
    {
        // 붙여넣기 끝 표시로 빠져나와 키를 치게 하는 것을 막는다.
        var text = SlackText.ForInput("ok\u001b[201~\r\nrm\u0003 -rf\u0007\tdone\u009b");
        Assert.Equal("ok[201~\nrm -rf\tdone", text);
        Assert.Null(SlackText.ForInput(" \u001b \r\n"));
    }

    [Fact]
    public void Answer_target_is_the_only_waiting_session()
    {
        SlackSessionView V(int n, bool waiting) => new(n, "s" + n, "t" + n, "", "Claude", "f", waiting);
        Assert.Equal(2, SlackReplies.FindForAnswer([V(1, false), V(2, true)], "")?.Number);
        Assert.Null(SlackReplies.FindForAnswer([V(1, true), V(2, true)], ""));
        Assert.Null(SlackReplies.FindForAnswer([V(1, false)], ""));
        Assert.Equal(1, SlackReplies.FindForAnswer([V(1, false), V(2, true)], "1")?.Number);
    }

    private static readonly SlackSessionView[] Natural =
    [
        new(1, "s1", "게임개발", "작업 중", "Claude", "game-dev"),
        new(2, "s2", "planner", "입력 대기", "Codex", "plan"),
        new(3, "s3", "블로그", "확인 필요", "Claude", "blog", true),
    ];

    [Theory]
    [InlineData("게임개발의 작업 상황을 알려줘", SlackCommandKind.Show, "1")]
    [InlineData("planner 어때?", SlackCommandKind.Show, "2")]
    [InlineData("3번 화면 보여줘", SlackCommandKind.Show, "3")]
    [InlineData("game-dev", SlackCommandKind.Show, "1")]
    [InlineData("다들 뭐 해?", SlackCommandKind.List, "")]
    [InlineData("세션 목록 보여줘", SlackCommandKind.List, "")]
    [InlineData("승인해줘", SlackCommandKind.Approve, "")]
    [InlineData("블로그 승인해 줘", SlackCommandKind.Approve, "3")]
    [InlineData("3번 거절", SlackCommandKind.Deny, "3")]
    [InlineData("planner 멈춰", SlackCommandKind.Stop, "2")]
    [InlineData("how is planner doing", SlackCommandKind.Show, "2")]
    [InlineData("사용법 알려줘", SlackCommandKind.Help, "")]
    [InlineData("what's everyone doing?", SlackCommandKind.List, "")]
    [InlineData("#3 deny", SlackCommandKind.Deny, "3")]
    [InlineData("stop planner", SlackCommandKind.Stop, "2")]
    public void Understands_plain_words(string text, SlackCommandKind kind, string target)
    {
        var g = SlackIntent.Guess(text, Natural);
        Assert.NotNull(g);
        Assert.Equal(kind, g!.Command.Kind);
        Assert.Equal(target, g.Command.Argument);
        Assert.False(g.Propose);
    }

    [Theory]
    [InlineData("게임개발에 테스트 돌리고 결과 정리해 줘", "1", "테스트 돌리고 결과 정리해 줘")]
    [InlineData("3번에 README 오타 고쳐 줘", "3", "README 오타 고쳐 줘")]
    [InlineData("planner 이거 마무리해 줘", "2", "이거 마무리해 줘")]
    [InlineData("planner 에 Reply with PAPAYA", "2", "Reply with PAPAYA")]
    [InlineData("session 2: run the tests", "2", "run the tests")]
    [InlineData("오늘 일정을 planner 에 정리해 달라고 해", "2", "오늘 일정을 planner 에 정리해 달라고 해")]
    public void Instructions_are_proposed_not_sent(string text, string target, string body)
    {
        var g = SlackIntent.Guess(text, Natural);
        Assert.NotNull(g);
        Assert.Equal(SlackCommandKind.Send, g!.Command.Kind);
        Assert.True(g.Propose);
        Assert.Equal(target, g.Command.Argument);
        Assert.Equal(body, g.Command.Text);
    }

    [Theory]
    [InlineData("안녕")]
    [InlineData("오늘 날씨 좋다")]
    [InlineData("install all the things")]
    public void Unrelated_words_are_not_guessed(string text) => Assert.Null(SlackIntent.Guess(text, Natural));

    [Fact]
    public void Long_text_with_approve_word_is_an_instruction()
    {
        var g = SlackIntent.Guess("planner 에 승인 절차 문서를 새로 쓰고 표로 정리해 달라고 전해 줘", Natural);
        Assert.Equal(SlackCommandKind.Send, g!.Command.Kind);
    }

    [Fact]
    public void Same_length_names_are_ambiguous()
    {
        SlackSessionView[] two = [new(1, "a", "alpha", "", "Claude", "x1"), new(2, "b", "alpha", "", "Codex", "x2")];
        Assert.Null(SlackIntent.Guess("alpha 테스트 돌려 줘", two));
    }

    [Theory]
    [InlineData("네", true)]
    [InlineData("응!", true)]
    [InlineData("yes", true)]
    [InlineData("ㅇㅇ", true)]
    [InlineData("네 근데 잠깐", false)]
    [InlineData("아니", false)]
    public void Confirm_words(string text, bool confirm) => Assert.Equal(confirm, SlackIntent.IsConfirm(text));

    [Fact]
    public void Proposal_text_formats()
    {
        var v = Natural[1];
        var text = SlackReplies.Propose(v, "a > b");
        Assert.Contains("planner", text);
        Assert.Contains("&gt; a &gt; b", text);
        Assert.Equal(3, SlackBlocks.Propose(v, "x").Count);
    }

    [Fact]
    public void Guess_is_echoed_as_a_command()
    {
        Assert.Equal("보기 3", SlackReplies.Echo(new SlackCommand(SlackCommandKind.Show, "3")));
        var post = SlackReplies.WithGuess(new SlackPost("x", new System.Text.Json.Nodes.JsonArray()), "보기 3");
        Assert.Contains("`보기 3`", post.Text);
        Assert.Single(post.Blocks!);
    }

    [Fact]
    public void Message_age_from_ts()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var fresh = MainWindow.SlackAge(now.ToString("F6", System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotNull(fresh);
        Assert.True(fresh < TimeSpan.FromSeconds(5));
        Assert.True(MainWindow.SlackAge((now - 600).ToString(System.Globalization.CultureInfo.InvariantCulture)) > SlackOptions.InputMaxAge);
        Assert.Null(MainWindow.SlackAge(null));
        Assert.Null(MainWindow.SlackAge("x"));
    }

    [Fact]
    public void Envelope_keeps_ts()
    {
        var json = """{"type":"events_api","envelope_id":"e","payload":{"event_id":"Ev","event":{"type":"message","user":"U1","channel":"D1","channel_type":"im","text":"hi","ts":"1700000000.000100"}}}""";
        Assert.Equal("1700000000.000100", SlackEnvelope.Parse(json)?.Message?.Ts);
    }

    private const string ButtonJson = """
        {"type":"interactive","envelope_id":"e2","payload":{"type":"block_actions","user":{"id":"U1"},
         "channel":{"id":"D1"},"container":{"type":"message","message_ts":"1700000000.000200","channel_id":"D1"},
         "message":{"ts":"1700000000.000200","blocks":[{"type":"section","text":{"type":"mrkdwn","text":"x"}},{"type":"actions","elements":[]}]},
         "actions":[{"action_id":"msm_approve","value":"승인 id:s3","text":{"type":"plain_text","text":"승인"},"action_ts":"1700000001.5"}]}}
        """;

    [Fact]
    public void Button_press_becomes_a_message()
    {
        var m = SlackEnvelope.Parse(ButtonJson)!.Message!;
        Assert.Equal("U1", m.User);
        Assert.Equal("im", m.ChannelType);
        Assert.Equal("승인 id:s3", m.Text);
        Assert.Equal("1700000001.5", m.Ts);
        Assert.Equal("승인", m.Button!.Label);
        Assert.Equal("1700000000.000200", m.Button.MessageTs);
        Assert.Equal(2, m.Button.Blocks!.Count);
        Assert.True(SlackReplies.Accept(m, "U1"));
    }

    [Fact]
    public void Button_outside_a_dm_is_not_accepted()
    {
        var m = SlackEnvelope.Parse(ButtonJson.Replace("\"D1\"", "\"C1\""))!.Message!;
        Assert.False(SlackReplies.Accept(m, "U1"));
    }

    [Fact]
    public void Button_values_find_the_session_by_id()
    {
        var c = SlackCommand.Parse("선택 id:s3 2");
        Assert.Equal(SlackCommandKind.Pick, c.Kind);
        Assert.Equal(3, SlackReplies.FindForAnswer(Natural, c.Argument)?.Number);
        Assert.Equal("2", c.Text);
        Assert.Null(SlackReplies.Find(Natural, "id:nope"));
    }

    [Fact]
    public void Approval_notice_has_buttons_only_when_asked()
    {
        var v = Natural[2];
        var with = SlackBlocks.Notice(v, MultiSessionManager.Agents.AgentActivity.NeedsInput, "확인", "screen", 5, answerHint: true, buttons: true);
        var actions = with.OfType<JsonObject>().Single(b => (string?)b["type"] == "actions");
        var values = actions["elements"]!.AsArray().Select(e => (string?)e!["value"]).ToList();
        Assert.Equal(["승인 id:s3", "선택 id:s3 2", "거절 id:s3"], values);
        Assert.DoesNotContain(SlackBlocks.Notice(v, MultiSessionManager.Agents.AgentActivity.NeedsInput, "확인", "screen", 5, true, buttons: false),
            b => (string?)b!["type"] == "actions");
        Assert.DoesNotContain(SlackBlocks.Notice(v, MultiSessionManager.Agents.AgentActivity.Waiting, "끝", "screen", 5, false, buttons: true),
            b => (string?)b!["type"] == "actions");
    }

    [Fact]
    public void Pressed_message_drops_buttons_and_says_what_was_pressed()
    {
        var m = SlackEnvelope.Parse(ButtonJson)!.Message!;
        var blocks = SlackBlocks.Pressed(m.Button!.Blocks, "승인");
        Assert.DoesNotContain(blocks, b => (string?)b!["type"] == "actions");
        Assert.Equal("context", (string?)blocks[^1]!["type"]);
    }

    [Fact]
    public void Proposal_buttons_carry_the_nonce()
    {
        var blocks = SlackBlocks.Propose(Natural[1], "x", "ABC123");
        var values = blocks.OfType<JsonObject>().Single(b => (string?)b["type"] == "actions")["elements"]!.AsArray()
            .Select(e => (string?)e!["value"]).ToList();
        Assert.Equal(["confirm:ABC123", "cancel:ABC123"], values);
        Assert.DoesNotContain(SlackBlocks.Propose(Natural[1], "x"), b => (string?)b!["type"] == "actions");
    }

    [Fact]
    public void Manifest_turns_on_interactivity()
    {
        var m = JsonNode.Parse(SlackOptions.Manifest)!;
        Assert.True((bool)m["settings"]!["interactivity"]!["is_enabled"]!);
    }

    private static readonly SlackSessionView[] Views =
    [
        new(1, "a", "planner", "입력 대기", "Claude", "orch-plan"),
        new(2, "b", "worker", "작업 중", "Codex", "orch-work"),
        new(3, "c", "worker-2", "확인 필요", "agy", "x"),
    ];

    [Theory]
    [InlineData("목록", SlackCommandKind.List, "")]
    [InlineData("  LIST ", SlackCommandKind.List, "")]
    [InlineData("보기 2", SlackCommandKind.Show, "2")]
    [InlineData("show  planner", SlackCommandKind.Show, "planner")]
    [InlineData("도움", SlackCommandKind.Help, "")]
    [InlineData("?", SlackCommandKind.Help, "")]
    [InlineData("rm -rf /", SlackCommandKind.Unknown, "rm -rf /")]
    public void Parses_commands(string text, SlackCommandKind kind, string argument)
    {
        var c = SlackCommand.Parse(text);
        Assert.Equal(kind, c.Kind);
        Assert.Equal(argument, c.Argument);
    }

    [Fact]
    public void Accepts_only_the_configured_person_in_a_direct_message()
    {
        Assert.True(SlackReplies.Accept(new SlackMessage("U123ABC", "D1", "im", "목록", null), "U123ABC"));
        Assert.False(SlackReplies.Accept(new SlackMessage("U999XYZ", "D1", "im", "목록", null), "U123ABC"));
        // 같은 사람이라도 채널 · 그룹에서 보낸 것은 받지 않는다.
        Assert.False(SlackReplies.Accept(new SlackMessage("U123ABC", "C1", "channel", "목록", null), "U123ABC"));
        Assert.False(SlackReplies.Accept(new SlackMessage("U123ABC", "G1", "mpim", "목록", null), "U123ABC"));
        // 멤버 ID 를 안 정했으면 아무것도 받지 않는다.
        Assert.False(SlackReplies.Accept(new SlackMessage("U123ABC", "D1", "im", "목록", null), null));
    }

    [Theory]
    [InlineData("2", "worker")]
    [InlineData("planner", "planner")]
    [InlineData("PLAN", "planner")]
    [InlineData("worker", "worker")]   // 정확히 맞는 이름이 앞부분 맞는 것보다 먼저
    [InlineData("work", null)]         // worker · worker-2 둘 다 맞는다
    [InlineData("9", null)]
    [InlineData("", null)]
    public void Finds_a_session_by_number_or_name(string argument, string? title) =>
        Assert.Equal(title, SlackReplies.Find(Views, argument)?.Title);

    [Fact]
    public void Screen_hides_secrets_escapes_and_keeps_the_last_lines()
    {
        var screen = "line1\nline2\n<b>tag</b> & x\npassword = hunter2secret\ntoken ghp_abcdefghijklmnopqrstuvwxyz0123456789\nsafe = ${ENV_VAR}\n```\n\n\n";
        var text = SlackReplies.Screen(screen, 6);
        Assert.DoesNotContain("line1", text);
        Assert.Contains("line2", text);
        Assert.Contains("&lt;b&gt;tag&lt;/b&gt; &amp; x", text);
        Assert.DoesNotContain("hunter2secret", text);
        Assert.DoesNotContain("ghp_", text);
        Assert.Contains("password = ", text);
        Assert.Contains("${ENV_VAR}", text);
        // 화면의 ``` 가 코드 블록을 닫지 않는다: 여는 것 · 닫는 것 둘뿐.
        Assert.Equal(2, text.Split("```").Length - 1);
        Assert.Equal("", SlackReplies.Screen("\n\n", 5));
        Assert.Equal("", SlackReplies.Screen("x", 0));
    }

    [Fact]
    public void Blank_runs_shrink_so_the_answer_fits()
    {
        var screen = "● PINEAPPLE-42\n" + string.Join("\n", Enumerable.Repeat("", 30)) + "\n✶ Mustering…\n\n\n─────\n❯\n─────\n  status";
        var text = SlackReplies.Screen(screen, 8);
        Assert.Contains("PINEAPPLE-42", text);
        Assert.DoesNotContain("\n\n\n", text);
    }

    [Fact]
    public void Long_screens_are_cut_from_the_front()
    {
        var screen = string.Join("\n", Enumerable.Range(0, 200).Select(i => new string('x', 50) + i));
        var text = SlackReplies.Screen(screen, 200);
        Assert.True(text.Length < SlackReplies.MaxScreenChars + 50);
        Assert.Contains("x199", text);
    }

    [Fact]
    public void List_numbers_sessions_and_escapes_names()
    {
        var text = SlackReplies.List([new SlackSessionView(1, "a", "a<b>", "대기", "Claude", "f&g")]);
        Assert.Contains("1. *a&lt;b&gt;*", text);
        Assert.Contains("`f&amp;g`", text);
    }

    [Fact]
    public void Mask_keeps_text_without_secrets() =>
        Assert.Equal("dotnet test · 469 passed", DelegatePolicy.MaskSecrets("dotnet test · 469 passed"));

    [Theory]
    [InlineData("U01ABCDEF", true)]
    [InlineData("W12345678", true)]
    [InlineData("u01abcdef", false)]
    [InlineData("U01", false)]
    [InlineData("@me", false)]
    public void Member_ids(string id, bool ok) => Assert.Equal(ok, SlackOptions.IsUserId(id));

    [Fact]
    public void Manifest_is_valid_json_with_only_the_needed_scopes()
    {
        var m = JsonNode.Parse(SlackOptions.Manifest)!;
        Assert.True(m["settings"]!["socket_mode_enabled"]!.GetValue<bool>());
        Assert.Equal(["chat:write", "im:history", "im:write"], m["oauth_config"]!["scopes"]!["bot"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["message.im"], m["settings"]!["event_subscriptions"]!["bot_events"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public void Envelopes_keep_only_messages_people_wrote()
    {
        static string Event(string ev) => $$$"""{"envelope_id":"e1","type":"events_api","payload":{"event_id":"Ev1","event":{{{ev}}}}}""";
        var person = SlackEnvelope.Parse(Event("""{"type":"message","user":"U1","channel":"D1","channel_type":"im","text":"목록"}"""))!;
        Assert.Equal("e1", person.EnvelopeId);
        Assert.Equal(new SlackMessage("U1", "D1", "im", "목록", "Ev1"), person.Message);
        Assert.Null(SlackEnvelope.Parse(Event("""{"type":"message","bot_id":"B1","user":"U1","channel":"D1","text":"x"}"""))!.Message);
        Assert.Null(SlackEnvelope.Parse(Event("""{"type":"message","subtype":"message_changed","channel":"D1"}"""))!.Message);
        Assert.Equal("hello", SlackEnvelope.Parse("""{"type":"hello"}""")!.Type);
        Assert.Equal("refresh_requested", SlackEnvelope.Parse("""{"type":"disconnect","reason":"refresh_requested"}""")!.Reason);
        Assert.Null(SlackEnvelope.Parse("not json"));
    }
}

/// <summary>Socket Mode 를 이 PC 안의 가짜 Slack 으로 돌려 본다: 연결 주소 받기 · hello · ack · 중복 거르기 · 다시 붙기 · 토큰 오류.</summary>
public sealed class SlackSocketTests : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _base;
    private readonly List<string> _acks = [];
    private int _opens;
    private string _openError = "";
    private readonly List<string> _posts = [];
    private Func<WebSocket, int, Task>? _script;

    public SlackSocketTests()
    {
        var port = FreePort();
        _base = $"http://localhost:{port}/";
        _listener.Prefixes.Add(_base);
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var path = ctx.Request.Url!.AbsolutePath;
        if (ctx.Request.IsWebSocketRequest)
        {
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            var n = Interlocked.CompareExchange(ref _opens, 0, 0);
            _ = Task.Run(async () =>
            {
                var buf = new byte[4096];
                try
                {
                    while (ws.State == WebSocketState.Open)
                    {
                        var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        lock (_acks) _acks.Add(Encoding.UTF8.GetString(buf, 0, r.Count));
                    }
                }
                catch (WebSocketException) { }
            });
            if (_script is not null) await _script(ws, n);
            return;
        }
        var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
        string reply;
        if (path.EndsWith("apps.connections.open"))
        {
            Interlocked.Increment(ref _opens);
            reply = _openError.Length > 0 ? $$"""{"ok":false,"error":"{{_openError}}"}""" : $$"""{"ok":true,"url":"{{_base.Replace("http", "ws")}}ws"}""";
        }
        else if (path.EndsWith("chat.postMessage"))
        {
            lock (_posts) _posts.Add(ctx.Request.Headers["Authorization"] + " " + body);
            reply = """{"ok":true}""";
        }
        else reply = """{"ok":false,"error":"unknown_method"}""";
        var bytes = Encoding.UTF8.GetBytes(reply);
        ctx.Response.ContentType = "application/json";
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private static Task Send(WebSocket ws, string json) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static bool WaitFor(Func<bool> condition, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }

    private SlackSocket NewSocket() =>
        new(new SlackApi(new HttpClient(), _base + "api/"), "xapp-test-token-0000000000") { BackoffScale = TimeSpan.FromMilliseconds(50) };

    private static string Message(string envelope, string eventId, string text) =>
        new JsonObject
        {
            ["envelope_id"] = envelope, ["type"] = "events_api",
            ["payload"] = new JsonObject
            {
                ["event_id"] = eventId,
                ["event"] = new JsonObject { ["type"] = "message", ["user"] = "U1", ["channel"] = "D1", ["channel_type"] = "im", ["text"] = text },
            },
        }.ToJsonString();

    [Fact]
    public void Connects_acks_drops_repeats_and_reconnects_when_asked()
    {
        _script = async (ws, n) =>
        {
            await Send(ws, """{"type":"hello"}""");
            if (n == 1)
            {
                await Send(ws, Message("env-1", "Ev1", "목록"));
                // ack 가 늦었다고 보고 Slack 이 같은 이벤트를 다시 보낸다.
                await Send(ws, Message("env-2", "Ev1", "목록"));
                await Send(ws, Message("env-3", "Ev2", "보기 1"));
                await Task.Delay(300);
                await Send(ws, """{"type":"disconnect","reason":"refresh_requested"}""");
            }
            else
            {
                await Send(ws, Message("env-4", "Ev3", "도움"));
            }
            try { await Task.Delay(5000); } catch { }
        };
        var got = new List<string>();
        var states = new List<SlackState>();
        using var socket = NewSocket();
        socket.Received += m => { lock (got) got.Add(m.Text); };
        socket.StateChanged += (s, _) => { lock (states) states.Add(s); };
        socket.Start();
        Assert.True(WaitFor(() => { lock (got) return got.Count >= 3; }), "메시지 셋: " + string.Join(",", got));
        lock (got) Assert.Equal(["목록", "보기 1", "도움"], got);
        Assert.True(_opens >= 2, "연결 주소를 다시 받아야 한다: " + _opens);
        // 메시지를 넘긴 뒤 ack 가 가짜 Slack 에 닿기까지 틈이 있다(시험을 한꺼번에 돌리면 길어진다).
        var ids = new[] { "env-1", "env-2", "env-3", "env-4" };
        Assert.True(WaitFor(() => { lock (_acks) return ids.All(id => _acks.Any(a => a.Contains(id))); }), "ack: " + string.Join(",", _acks));
        Assert.True(WaitFor(() => { lock (states) return states.Count(s => s == SlackState.Connected) >= 2; }), string.Join(",", states));
    }

    [Fact]
    public void Stops_on_a_wrong_token()
    {
        _openError = "invalid_auth";
        using var socket = NewSocket();
        socket.Start();
        Assert.True(WaitFor(() => socket.State == SlackState.Failed));
        Assert.Equal("invalid_auth", socket.LastError);
        Thread.Sleep(300);
        Assert.Equal(1, _opens);
    }

    [Fact]
    public void Retries_when_slack_is_unreachable_for_a_while()
    {
        _openError = "ratelimited";
        using var socket = NewSocket();
        socket.Start();
        Assert.True(WaitFor(() => _opens >= 2));
        Assert.Equal(SlackState.Retrying, socket.State);
        _openError = "";
        _script = async (ws, _) => { await Send(ws, """{"type":"hello"}"""); await Task.Delay(3000); };
        Assert.True(WaitFor(() => socket.State == SlackState.Connected, 15));
    }

    [Fact]
    public async Task Posts_with_the_bot_token_and_no_link_previews()
    {
        var api = new SlackApi(new HttpClient(), _base + "api/");
        var r = await api.PostAsync("xoxb-bot", "D1", "hi", CancellationToken.None);
        Assert.True(r.Ok);
        lock (_posts)
        {
            Assert.Contains("Bearer xoxb-bot", _posts[0]);
            Assert.Contains("\"unfurl_links\":false", _posts[0]);
        }
        var bad = await api.AuthTestAsync("xoxb-bot", CancellationToken.None);
        Assert.False(bad.Ok);
        Assert.Equal("unknown_method", bad.Error);
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
    }
}

/// <summary>토큰을 Windows 자격 증명 관리자에 넣고 읽고 지운다(시험용 이름으로).</summary>
[Collection("TestControlEnvironment")]
public sealed class CredentialStoreTests
{
    [Fact]
    public void Round_trips_and_deletes()
    {
        var prefix = "MSMTest-" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable("MSM_CRED_PREFIX", prefix);
        try
        {
            Assert.Null(CredentialStore.Read("k"));
            CredentialStore.Write("k", "xoxb-한글-값");
            Assert.Equal("xoxb-한글-값", CredentialStore.Read("k"));
            CredentialStore.Write("k", "");
            Assert.Null(CredentialStore.Read("k"));
            CredentialStore.Delete("k");
        }
        finally
        {
            CredentialStore.Delete("k");
            Environment.SetEnvironmentVariable("MSM_CRED_PREFIX", null);
        }
    }
}
