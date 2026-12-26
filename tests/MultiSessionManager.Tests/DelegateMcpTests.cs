using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Git;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>세션 안의 에이전트가 MCP 도구로 리뷰를 맡기는 길: MCP 서버 → 앱 수신기 → Delegator.</summary>
public sealed class DelegateMcpTests : TempDirTest
{
    // ── MCP 서버 ──

    private static async Task<JsonObject> Call(DelegateMcpServer server, string method, JsonObject? parameters = null)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method };
        if (parameters is not null) request["params"] = parameters;
        return (await server.HandleAsync(request.ToJsonString()))!;
    }

    [Fact]
    public async Task Server_lists_three_tools_and_forwards_calls()
    {
        string? seenTool = null;
        JsonObject? seenArgs = null;
        var server = new DelegateMcpServer((tool, args) =>
        {
            seenTool = tool;
            seenArgs = args;
            return Task.FromResult(("started", false));
        });
        var init = await Call(server, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26" });
        Assert.Equal("2025-03-26", init["result"]!["protocolVersion"]!.GetValue<string>());
        var tools = (await Call(server, "tools/list"))["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>());
        Assert.Equal(["request_review", "review_status", "review_result"], tools);

        var reply = await Call(server, "tools/call", new JsonObject { ["name"] = "request_review", ["arguments"] = new JsonObject { ["focus"] = "parser" } });
        Assert.Equal("request_review", seenTool);
        Assert.Equal("parser", seenArgs!["focus"]!.GetValue<string>());
        Assert.Equal("started", reply["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.False(reply["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Server_without_an_app_offers_no_tools()
    {
        // 앱 밖에서 띄운 agy: 플러그인의 서버는 뜨지만 도구가 없다.
        var server = new DelegateMcpServer(null);
        Assert.Empty((await Call(server, "tools/list"))["result"]!["tools"]!.AsArray());
        var reply = await Call(server, "tools/call", new JsonObject { ["name"] = "request_review" });
        Assert.True(reply["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Server_reports_a_closed_app_as_a_tool_error()
    {
        var server = new DelegateMcpServer((_, _) => throw new HttpRequestException("refused"));
        var reply = await Call(server, "tools/call", new JsonObject { ["name"] = "review_status" });
        Assert.True(reply["result"]!["isError"]!.GetValue<bool>());
        Assert.Null(await server.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Equal(-32601, (await Call(server, "resources/list"))["error"]!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("http://127.0.0.1:5000/delegate/abc/s1", true)]
    [InlineData("http://127.0.0.1:5000/hook/abc/s1", false)]
    [InlineData("http://example.com/delegate/abc/s1", false)]
    [InlineData("https://127.0.0.1:5000/delegate/abc/s1", false)]
    [InlineData(null, false)]
    public void Server_only_talks_to_the_local_app(string? url, bool ok) => Assert.Equal(ok, DelegateMcpServer.IsLocalUrl(url));

    // ── 세션에 붙이기 ──

    [Fact]
    public void Claude_config_holds_the_review_server_with_or_without_vault()
    {
        var json = JsonNode.Parse(ReviewLaunch.ClaudeConfigJson(@"C:\app\msm.exe", null, "http://127.0.0.1:1/delegate/t/s"))!;
        var server = json["mcpServers"]!["msm_review"]!;
        Assert.Equal(@"C:\app\msm.exe", server["command"]!.GetValue<string>());
        Assert.Equal(["--review-mcp", "http://127.0.0.1:1/delegate/t/s"], server["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Null(json["mcpServers"]!["vault"]);
        Assert.Equal("--allowedTools", ReviewLaunch.ClaudeAllowedTools[0]);
        Assert.DoesNotContain("request_review", ReviewLaunch.ClaudeAllowedTools[1]);
    }

    [Fact]
    public void Codex_gets_the_server_and_a_long_tool_timeout()
    {
        var args = ReviewLaunch.CodexArguments(@"C:\app\msm.exe", "http://127.0.0.1:1/delegate/t/s");
        Assert.Contains("mcp_servers.msm_review.command='C:\\app\\msm.exe'", args);
        Assert.Contains("mcp_servers.msm_review.args=['--review-mcp', 'http://127.0.0.1:1/delegate/t/s']", args);
        Assert.Contains("mcp_servers.msm_review.tool_timeout_sec=900", args);
    }

    [Fact]
    public void Agy_plugin_carries_the_review_server_reading_its_address_from_the_environment()
    {
        var json = JsonNode.Parse(AgyPlugin.McpJson(@"C:\app\msm.exe"))!;
        Assert.Equal(["--review-mcp-env"], json["mcpServers"]!["msm_review"]!["args"]!.AsArray().Select(a => a!.GetValue<string>()));
    }

    [Fact]
    public void Sessions_get_the_tool_only_when_the_app_gives_an_address()
    {
        var env = () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var record = new SessionRecord { Title = "api", WorkingDirectory = Dir };
        var claude = new ClaudeAdapter(@"C:\tools\claude.exe", Path.Combine(Dir, "claude"), env) { HookSettingsDirectory = Dir, VaultExecutable = @"C:\app\msm.exe" };
        Assert.DoesNotContain("--mcp-config", claude.Prepare(record, 80, 24).StartInfo.Arguments);
        claude.ReviewUrl = s => "http://127.0.0.1:1/delegate/t/" + s.Id;
        var args = claude.Prepare(record, 80, 24).StartInfo.Arguments.ToList();
        var config = File.ReadAllText(args[args.IndexOf("--mcp-config") + 1]);
        Assert.Contains("/delegate/t/" + record.Id, config);
        // --allowedTools 는 값을 여러 개 받으므로 맨 뒤에 둔다.
        Assert.Equal("--allowedTools", args[^2]);

        var codex = new CodexAdapter(@"C:\tools\codex.exe", Path.Combine(Dir, "codex"), env) { VaultExecutable = @"C:\app\msm.exe" };
        Assert.DoesNotContain(codex.Prepare(record, 80, 24).StartInfo.Arguments, a => a.Contains("msm_review"));
        codex.ReviewUrl = _ => "http://127.0.0.1:1/delegate/t/x";
        Assert.Contains(codex.Prepare(record, 80, 24).StartInfo.Arguments, a => a.StartsWith("mcp_servers.msm_review.args="));

        var agy = new AgyAdapter(@"C:\tools\agy.exe", Path.Combine(Dir, "agy"), env) { ReviewUrl = _ => "http://127.0.0.1:1/delegate/t/y" };
        Assert.Equal("http://127.0.0.1:1/delegate/t/y", agy.Prepare(record, 80, 24).StartInfo.Environment[DelegateMcpServer.UrlVariable]);
    }

    [Theory]
    [InlineData(true, "manual", true)]
    [InlineData(true, "off", false)]
    [InlineData(false, "semi", false)]
    public void Tool_is_attached_only_when_turned_on(bool agentTool, string mode, bool expected) =>
        Assert.Equal(expected, ReviewLaunch.Enabled(new DelegateOptions { AgentTool = agentTool, Mode = mode }));

    [Fact]
    public void Reviewers_do_not_inherit_the_review_address()
    {
        // 맡은 쪽이 다시 맡기지 못하게.
        Assert.Contains(DelegateMcpServer.UrlVariable, ReviewProcess.RelayVariables);
        Assert.Contains(AgyPlugin.HookUrlVariable, ReviewProcess.RelayVariables);
    }

    // ── 앱 수신기 ──

    [Fact]
    public async Task Hook_server_answers_delegate_requests_with_the_handler_reply()
    {
        using var hooks = new HookServer();
        hooks.DelegateHandler = (session, body) => Task.FromResult(Delegator.AgentAnswer($"{session}:{Delegator.ParseAgentRequest(body)!.Value.Tool}", false));
        using var http = new HttpClient();
        var url = hooks.DelegateUrlFor("s1");
        using var response = await http.PostAsync(url, new StringContent(DelegateMcpServer.RequestBody("review_status", []), Encoding.UTF8, "application/json"));
        Assert.Equal(("s1:review_status", false), DelegateMcpServer.ParseAnswer(await response.Content.ReadAsStringAsync()));

        var forged = url.Replace("/delegate/", "/delegate/x");
        using var denied = await http.PostAsync(forged, new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Mcp_server_reaches_the_app_through_the_hook_server()
    {
        using var hooks = new HookServer();
        hooks.DelegateHandler = (_, body) => Task.FromResult(Delegator.AgentAnswer("ok " + Delegator.ParseAgentRequest(body)!.Value.Arguments["wait_seconds"], false));
        using var http = new HttpClient();
        var url = hooks.DelegateUrlFor("s1");
        var server = new DelegateMcpServer(async (tool, args) =>
        {
            using var r = await http.PostAsync(url, new StringContent(DelegateMcpServer.RequestBody(tool, args), Encoding.UTF8, "application/json"));
            return DelegateMcpServer.ParseAnswer(await r.Content.ReadAsStringAsync());
        });
        var reply = await Call(server, "tools/call", new JsonObject { ["name"] = "review_result", ["arguments"] = new JsonObject { ["wait_seconds"] = 5 } });
        Assert.Equal("ok 5", reply["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    // ── 요청 처리(Delegator) ──

    private string Repo => Path.Combine(Dir, "app");

    private (Session Session, AppSettings Settings) ChangedSession(bool allowed = true)
    {
        Directory.CreateDirectory(Repo);
        GitCli.Run(Repo, "init", "-q");
        GitCli.Run(Repo, "config", "user.name", "t");
        GitCli.Run(Repo, "config", "user.email", "t@example.com");
        GitCli.Run(Repo, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\n");
        GitCli.Run(Repo, "add", "-A");
        GitCli.Run(Repo, "commit", "-q", "-m", "init");
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "two\n");
        var settings = new AppSettings();
        settings.Delegate.AgentTool = true;
        settings.Delegate.AgentToolConfirm = false;
        if (allowed) settings.Delegate.Repos.Add(new DelegateRepo { Path = Repo });
        return (new Session(new SessionRecord { WorkingDirectory = Repo }) { RepoRoot = Repo }, settings);
    }

    private sealed class GateRunner(ReviewResult? result) : IReviewRunner
    {
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public string? Prompt;
        public string Kind => "codex";
        public string DisplayName => "Codex";
        public bool Available => true;
        public async Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
        {
            Calls++;
            Prompt = request.Prompt;
            await Gate.Task;
            return new ReviewOutcome(result, result is null ? "boom" : null, 0, "");
        }
    }

    private static Delegator.AgentConfirm Never => (_, _, _) => throw new InvalidOperationException("must not ask");

    private static ReviewResult Found() => new("요약", DelegatePolicy.Tag(
        [new Finding(Severity.High, "a.txt", 1, "big", "d"), new Finding(Severity.Low, "a.txt", 1, "tiny", "d")], "Codex"));

    [Fact]
    public async Task Agent_request_runs_and_the_agent_takes_the_result()
    {
        var (session, settings) = ChangedSession();
        var runner = new GateRunner(Found());
        var d = new Delegator(() => settings, runner);

        var (text, error) = await d.HandleAgentAsync(session, "request_review", new JsonObject { ["focus"] = "error handling" }, Never);
        Assert.False(error, text);
        Assert.True(d.IsRunning(session));
        Assert.True(d.Latest(session) is null);
        Assert.Contains("error handling", runner.Prompt);

        // 끝나기 전에 기다리면 끝날 때 답한다.
        var waiting = d.HandleAgentAsync(session, "review_result", new JsonObject { ["wait_seconds"] = 30 }, Never);
        Assert.False(waiting.IsCompleted);
        runner.Gate.SetResult();
        var (result, resultError) = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(resultError);
        Assert.Contains("big", result);
        Assert.DoesNotContain("tiny", result); // 최소 심각도(보통) 아래는 뺀다.
        Assert.Equal(JobState.Returned, d.Latest(session)!.State);
        Assert.True(d.Latest(session)!.ByAgent);
    }

    [Fact]
    public async Task Agent_cannot_send_an_unallowed_repository_without_the_user()
    {
        var (session, settings) = ChangedSession(allowed: false);
        var runner = new GateRunner(Found());
        var d = new Delegator(() => settings, runner);
        var asked = 0;
        var (_, error) = await d.HandleAgentAsync(session, "request_review", [], (_, _, _) =>
        {
            asked++;
            return Task.FromResult<string?>(null);
        });
        Assert.True(error);
        Assert.Equal(1, asked);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Agent_requests_are_limited_per_hour()
    {
        var (session, settings) = ChangedSession();
        settings.Delegate.AgentMaxPerHour = 1;
        var runner = new GateRunner(Found());
        runner.Gate.SetResult();
        var now = DateTimeOffset.Now;
        var d = new Delegator(() => settings, runner) { Now = () => now };
        Assert.False((await d.HandleAgentAsync(session, "request_review", [], Never)).IsError);
        Assert.True((await d.HandleAgentAsync(session, "request_review", [], Never)).IsError);
        Assert.Equal(1, runner.Calls);
        now += TimeSpan.FromMinutes(61);
        Assert.False((await d.HandleAgentAsync(session, "request_review", [], Never)).IsError);
        Assert.Equal(2, runner.Calls);
    }

    [Fact]
    public async Task Agent_request_asks_the_user_when_confirmation_is_on()
    {
        var (session, settings) = ChangedSession();
        settings.Delegate.AgentToolConfirm = true;
        var runner = new GateRunner(Found());
        var d = new Delegator(() => settings, runner);
        var (_, error) = await d.HandleAgentAsync(session, "request_review", [], (_, _, extra) => Task.FromResult<string?>(extra + "보안 위주"));
        Assert.False(error);
        Assert.Contains("보안 위주", runner.Prompt);
    }

    [Fact]
    public async Task Agent_requests_are_refused_while_off_busy_or_without_changes()
    {
        var (session, settings) = ChangedSession();
        var runner = new GateRunner(Found());
        var d = new Delegator(() => settings, runner);
        settings.Delegate.AgentTool = false;
        Assert.True((await d.HandleAgentAsync(session, "request_review", [], Never)).IsError);
        settings.Delegate.AgentTool = true;
        Assert.False((await d.HandleAgentAsync(session, "request_review", [], Never)).IsError);
        Assert.True((await d.HandleAgentAsync(session, "request_review", [], Never)).IsError); // 이미 돌고 있음
        runner.Gate.SetResult();
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\n");
        Assert.True((await d.HandleAgentAsync(session, "request_review", [], Never)).IsError); // 바뀐 것 없음
        Assert.Equal(1, runner.Calls);
        Assert.False((await d.HandleAgentAsync(session, "review_status", [], Never)).IsError);
    }

    [Fact]
    public void Agent_request_body_is_read_strictly()
    {
        Assert.Equal("review_status", Delegator.ParseAgentRequest("""{"tool":"review_status"}""")!.Value.Tool);
        Assert.Null(Delegator.ParseAgentRequest("""{"tool":1}"""));
        Assert.Null(Delegator.ParseAgentRequest("nope"));
    }
}
