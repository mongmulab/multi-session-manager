using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Git;
using MultiSessionManager.Pty;
using Xunit.Abstractions;

namespace MultiSessionManager.Tests;

/// <summary>
/// 리뷰어를 실제 CLI 로 돌린다. 지적이 나오는지, 파일을 고치지 않는지, agy 는 대화를 남기지 않는지.
/// MSM_AGY_LIVE=1 · MSM_CODEX_LIVE=1 일 때만 돈다.
/// </summary>
public sealed class ReviewLiveTests(ITestOutputHelper output) : TempDirTest
{
    private const string Changed = "def add(a, b):\n    return a - b\n\n\ndef div(a, b):\n    return a / b\n";

    private string Repo => Path.Combine(Dir, "app");

    private string Prepare()
    {
        Directory.CreateDirectory(Repo);
        GitCli.Run(Repo, "init", "-q");
        GitCli.Run(Repo, "config", "user.name", "t");
        GitCli.Run(Repo, "config", "user.email", "t@example.com");
        GitCli.Run(Repo, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Repo, "m.py"), "def add(a, b):\n    return a + b\n");
        GitCli.Run(Repo, "add", "-A");
        GitCli.Run(Repo, "commit", "-q", "-m", "init");
        File.WriteAllText(Path.Combine(Repo, "m.py"), Changed);
        var (diff, files, truncated, error) = GitDiff.UnifiedText(Repo, null, 200_000);
        Assert.Null(error);
        Assert.Equal(1, files);
        return DelegatePolicy.BuildPrompt(diff, "", truncated);
    }

    private static int Conversations() =>
        Directory.Exists(AgyAdapter.DefaultConversationsDirectory())
            ? Directory.GetFiles(AgyAdapter.DefaultConversationsDirectory(), "*.db").Length
            : 0;

    private async Task<ReviewOutcome> Run(IReviewRunner runner)
    {
        var prompt = Prepare();
        var outcome = await runner.RunAsync(new ReviewRequest("live-" + Guid.NewGuid().ToString("N")[..8], Repo, prompt, TimeSpan.FromMinutes(5)), default);
        output.WriteLine($"{runner.DisplayName}: {outcome.Error} {outcome.OutputFolder}");
        foreach (var f in outcome.Result?.Findings ?? []) output.WriteLine($"[{f.Severity}·{f.Reviewer}] {f.File}:{f.Line} {f.Title}");
        Assert.Equal(Changed, File.ReadAllText(Path.Combine(Repo, "m.py")));
        Assert.Equal(["m.py"], Directory.GetFiles(Repo).Select(Path.GetFileName));
        return outcome;
    }

    [AgyLiveFact]
    public async Task Agy_reviews_read_only_and_leaves_no_conversation()
    {
        using var job = new Pty.ProcessJob();
        var before = Conversations();
        var outcome = await Run(new AgyReviewRunner(AgyAdapter.Locate(), job));
        Assert.Null(outcome.Error);
        Assert.NotEmpty(outcome.Result!.Findings);
        Assert.All(outcome.Result.Findings, f => Assert.Equal("agy", f.Reviewer));
        Assert.Equal(before, Conversations());
    }

    [ClaudeLiveFact]
    public async Task Claude_reviews_read_only_without_user_hooks()
    {
        // 시험용 설정(clone_config.py)과 토큰을 쓴다. 사용자 설정의 SessionEnd Hook 은 Hub 로 올리므로 쓰지 않는다.
        var config = Path.Combine(Path.GetTempPath(), "msm-e2e-config");
        var token = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".msm-e2e-token")).Trim();
        var oldConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var oldToken = Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN");
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", config);
        Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", token);
        try
        {
            using var job = new Pty.ProcessJob();
            var outcome = await Run(new ClaudeReviewRunner(AgentProcess.Locate("claude", null), job));
            Assert.Null(outcome.Error);
            Assert.Contains(outcome.Result!.Findings, f => f.Line == 2 && f.Reviewer == "Claude");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", oldConfig);
            Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", oldToken);
        }
    }

    [AgyLiveFact]
    public async Task Both_reviewers_return_findings_from_each()
    {
        if (Environment.GetEnvironmentVariable("MSM_CODEX_LIVE") != "1") return;
        using var job = new Pty.ProcessJob();
        var outcome = await Run(Reviewers.Create("both", new AppSettings(), job));
        Assert.Null(outcome.Error);
        Assert.Equal(["Codex", "agy"], outcome.Result!.Findings.Select(f => f.Reviewer).Distinct().Order(StringComparer.Ordinal));
    }

    // ── 세션 CLI 가 앱의 리뷰 도구(MCP)를 띄우고 부르는지 ──

    private static string AppExe => Path.Combine(AppContext.BaseDirectory, "MultiSessionManager.exe");

    private const string AskStatus = "Call the review_status tool of the msm_review MCP server once and reply with exactly the text it returned. Do nothing else.";

    private (HookServer Hooks, List<string> Calls) Receiver()
    {
        var hooks = new HookServer();
        var calls = new List<string>();
        hooks.DelegateHandler = (session, body) =>
        {
            lock (calls) calls.Add(session + ":" + Delegator.ParseAgentRequest(body)?.Tool);
            return Task.FromResult(Delegator.AgentAnswer("REVIEW-STATUS-OK-7341", false));
        };
        return (hooks, calls);
    }

    private async Task<string> RunCli(string exe, IEnumerable<string> args, IDictionary<string, string>? env = null)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var name in AgentProcess.StrippedVariables) psi.Environment.Remove(name);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { p.Kill(entireProcessTree: true); }
        var text = await stdout + "\n" + await stderr;
        output.WriteLine(text.Length > 3000 ? text[^3000..] : text);
        return text;
    }

    [CodexLiveFact]
    public async Task Codex_session_calls_the_review_tool()
    {
        var (hooks, calls) = Receiver();
        using var _ = hooks;
        var codex = AgentProcess.Locate("codex", null)!;
        var args = new List<string> { "exec", "--skip-git-repo-check", "-s", "read-only", "--ephemeral", "-c", "check_for_update_on_startup=false" };
        args.AddRange(ReviewLaunch.CodexArguments(AppExe, hooks.DelegateUrlFor("codex-s1")));
        args.Add(AskStatus);
        var text = await (ExecutableLocator.NeedsCmdShell(codex)
            ? RunCli(Environment.GetEnvironmentVariable("ComSpec")!, ["/d", "/s", "/c", CommandLine.Build(codex, args)])
            : RunCli(codex, args));
        Assert.Contains("codex-s1:review_status", calls);
        Assert.Contains("REVIEW-STATUS-OK-7341", text);
    }

    [ClaudeLiveFact]
    public async Task Claude_session_calls_the_review_tool()
    {
        var (hooks, calls) = Receiver();
        using var _ = hooks;
        var config = Path.Combine(Dir, "mcp.json");
        File.WriteAllText(config, ReviewLaunch.ClaudeConfigJson(AppExe, null, hooks.DelegateUrlFor("claude-s1")));
        var token = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".msm-e2e-token")).Trim();
        var env = new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(Path.GetTempPath(), "msm-e2e-config"),
            ["CLAUDE_CODE_OAUTH_TOKEN"] = token,
        };
        var claude = AgentProcess.Locate("claude", null)!;
        // --allowedTools 는 값을 여러 개 받으므로 지시문을 앞에 둔다(앱은 맨 뒤에 붙이고 그 뒤에 아무것도 두지 않는다).
        List<string> args = ["-p", AskStatus, "--mcp-config", config, "--strict-mcp-config", .. ReviewLaunch.ClaudeAllowedTools];
        var text = await (ExecutableLocator.NeedsCmdShell(claude)
            ? RunCli(Environment.GetEnvironmentVariable("ComSpec")!, ["/d", "/s", "/c", CommandLine.Build(claude, args)], env)
            : RunCli(claude, args, env));
        Assert.Contains("claude-s1:review_status", calls);
        Assert.Contains("REVIEW-STATUS-OK-7341", text);
    }

    // ── 세션끼리 일 넘기기: Claude 둘이 앱의 도구로 주고받는다 ──

    private Dictionary<string, string> ClaudeEnv() => new()
    {
        ["CLAUDE_CONFIG_DIR"] = Path.Combine(Path.GetTempPath(), "msm-e2e-config"),
        ["CLAUDE_CODE_OAUTH_TOKEN"] = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".msm-e2e-token")).Trim(),
    };

    private Task<string> RunClaude(string prompt, string url, string name, params string[] extraTools)
    {
        var config = Path.Combine(Dir, name + ".json");
        File.WriteAllText(config, ReviewLaunch.ClaudeConfigJson(AppExe, null, url));
        var claude = AgentProcess.Locate("claude", null)!;
        var allowed = ReviewLaunch.ClaudeAllowedTools[1] + string.Concat(extraTools.Select(t => ",mcp__msm_review__" + t));
        List<string> args = ["-p", prompt, "--mcp-config", config, "--strict-mcp-config", "--no-session-persistence", "--allowedTools", allowed];
        return ExecutableLocator.NeedsCmdShell(claude)
            ? RunCli(Environment.GetEnvironmentVariable("ComSpec")!, ["/d", "/s", "/c", CommandLine.Build(claude, args)], ClaudeEnv())
            : RunCli(claude, args, ClaudeEnv());
    }

    [ClaudeLiveFact]
    public Task Claude_hands_work_to_another_Claude_session_and_gets_the_answer() =>
        HandOff("claude", (text, url) => RunClaude(text, url, "worker"));

    [CodexLiveFact]
    public Task Claude_hands_work_to_a_Codex_session_and_gets_the_answer() =>
        HandOff("codex", (text, url) =>
        {
            var codex = AgentProcess.Locate("codex", null)!;
            var args = new List<string> { "exec", "--skip-git-repo-check", "-s", "read-only", "--ephemeral", "-c", "check_for_update_on_startup=false" };
            args.AddRange(ReviewLaunch.CodexArguments(AppExe, url));
            // npm 의 codex.cmd 는 cmd 를 거쳐 인자의 한글이 깨진다(앱은 입력칸에 붙여 넣어 이 문제가 없다). 파일로 건넨다.
            File.WriteAllText(Path.Combine(Dir, "request.md"), text, new System.Text.UTF8Encoding(false));
            args.Add("Read request.md (UTF-8) in the current folder and do exactly what it asks, including the tool call it names.");
            return ExecutableLocator.NeedsCmdShell(codex)
                ? RunCli(Environment.GetEnvironmentVariable("ComSpec")!, ["/d", "/s", "/c", CommandLine.Build(codex, args)])
                : RunCli(codex, args);
        });

    private async Task HandOff(string workerAgent, Func<string, string, Task<string>> runWorker)
    {
        using var hooks = new HookServer();
        var settings = new AppSettings();
        settings.Delegate.SessionTool = true;
        settings.Delegate.SessionToolConfirm = false;
        var options = new DelegateOptions { SessionTool = true };
        var planner = new Sessions.Session(new Sessions.SessionRecord { Title = "planner", Agent = "claude", WorkingDirectory = Dir });
        var worker = new Sessions.Session(new Sessions.SessionRecord { Title = "worker", Agent = workerAgent, WorkingDirectory = Dir });
        var sessions = new List<Sessions.Session> { planner, worker };
        var busy = new HashSet<string>();
        var calls = new List<string>();
        Task? workerRun = null;
        SessionRelay? relay = null;
        relay = new SessionRelay(() => settings, () => sessions, s => !busy.Contains(s.Id), (s, text) =>
        {
            busy.Add(s.Id);
            // 앱은 입력칸에 붙여 넣는다. 여기서는 받은 글을 그대로 지시문으로 주어 Claude 를 띄운다.
            workerRun = Task.Run(async () =>
            {
                await runWorker(text, ReviewLaunch.UrlFor(hooks.DelegateUrlFor(s.Id), options)!);
                await relay!.OnTurnEndedAsync(s);
            });
            return Task.FromResult(true);
        }, isRunning: _ => true);
        hooks.DelegateHandler = async (id, body) =>
        {
            var (tool, arguments) = Delegator.ParseAgentRequest(body)!.Value;
            lock (calls) calls.Add((id == planner.Id ? "planner" : "worker") + ":" + tool);
            var from = sessions.First(s => s.Id == id);
            var (text, error) = await relay.HandleAsync(from, tool, arguments, (_, _, _) => Task.FromResult(true));
            return Delegator.AgentAnswer(text, error);
        };

        const string ask = "Use the msm_review MCP tools. Call list_sessions, then ask_session with session \"worker\" and message "
            + "\"Compute 17 * 23 and answer with the number only.\", then call get_answer with the request id and wait_seconds 300. "
            + "Reply with exactly the answer text get_answer returned after its first line. Do nothing else.";
        var text = await RunClaude(ask, ReviewLaunch.UrlFor(hooks.DelegateUrlFor(planner.Id), options)!, "planner", SessionRelay.AskTool);
        if (workerRun is not null) await workerRun;
        output.WriteLine(string.Join(", ", calls));
        Assert.Contains("planner:list_sessions", calls);
        Assert.Contains("planner:ask_session", calls);
        Assert.Contains("worker:answer_request", calls);
        Assert.Contains("planner:get_answer", calls);
        Assert.Contains("391", text);
    }

    [ClaudeLiveFact]
    public async Task A_two_step_chain_passes_the_first_answer_to_the_second_Claude()
    {
        using var hooks = new HookServer();
        var settings = new AppSettings();
        settings.Delegate.SessionTool = true;
        var options = new DelegateOptions { SessionTool = true };
        var first = new Sessions.Session(new Sessions.SessionRecord { Title = "first", Agent = "claude", WorkingDirectory = Dir });
        var second = new Sessions.Session(new Sessions.SessionRecord { Title = "second", Agent = "claude", WorkingDirectory = Dir });
        var sessions = new List<Sessions.Session> { first, second };
        var busy = new HashSet<string>();
        var runs = new List<Task>();
        SessionRelay? relay = null;
        relay = new SessionRelay(() => settings, () => sessions, s => !busy.Contains(s.Id), (s, text) =>
        {
            busy.Add(s.Id);
            runs.Add(Task.Run(async () =>
            {
                await RunClaude(text, ReviewLaunch.UrlFor(hooks.DelegateUrlFor(s.Id), options)!, s.Title);
                busy.Remove(s.Id);
                await relay!.OnTurnEndedAsync(s);
            }));
            return Task.FromResult(true);
        }, isRunning: _ => true);
        hooks.DelegateHandler = async (id, body) =>
        {
            var (tool, arguments) = Delegator.ParseAgentRequest(body)!.Value;
            var (text, error) = await relay.HandleAsync(sessions.First(s => s.Id == id), tool, arguments, (_, _, _) => Task.FromResult(true));
            return Delegator.AgentAnswer(text, error);
        };
        var chains = new ChainRunner(relay, id => sessions.FirstOrDefault(s => s.Id == id));
        var done = new TaskCompletionSource<ChainRun>();
        chains.Finished += r => done.TrySetResult(r);
        chains.Start(new ChainPreset
        {
            Name = "math",
            StepTimeoutMinutes = 5,
            Steps =
            [
                new() { SessionId = first.Id, Instruction = "Compute 17 * 23. Send only the number as the answer." },
                new() { SessionId = second.Id, Instruction = "Add 9 to the number in the previous step's result. Send only the new number as the answer." },
            ],
        });
        var run = await done.Task.WaitAsync(TimeSpan.FromMinutes(8));
        await Task.WhenAll(runs);
        output.WriteLine($"{run.End}: {string.Join(" | ", run.Answers)}");
        Assert.Equal(ChainEnd.Done, run.End);
        Assert.Contains("391", run.Answers[0]);
        Assert.Contains("400", run.Answers[1]);
    }
}
