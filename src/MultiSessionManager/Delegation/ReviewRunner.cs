using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MultiSessionManager.Agents;
using MultiSessionManager.Pty;

namespace MultiSessionManager.Delegation;

public sealed record ReviewRequest(string JobId, string WorkingDirectory, string Prompt, TimeSpan Timeout);

/// <summary>리뷰 한 번의 결과. 실패면 Result 가 null 이고 Error 에 까닭이 있다.</summary>
public sealed record ReviewOutcome(ReviewResult? Result, string? Error, int ExitCode, string OutputFolder);

/// <summary>
/// 비대화형 리뷰 실행. 대화형 세션(<see cref="IAgentAdapter"/>)과 따로 둔다:
/// 터미널을 띄우지 않고, 결과는 화면이 아니라 파일로 받는다.
/// </summary>
public interface IReviewRunner
{
    string Kind { get; }
    string DisplayName { get; }
    bool Available { get; }
    Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct);
}

/// <summary>
/// 리뷰어 이름. 설정 값과 같다. 하나(codex · agy · claude)이거나 여럿을 함께 돌리는 조합이다.
/// both 는 0.11.0 에서 쓰던 이름이라 그대로 둔다(Codex + agy).
/// </summary>
public static class Reviewers
{
    public const string Codex = "codex";
    public const string Agy = "agy";
    public const string Claude = "claude";
    public const string Both = "both";
    public const string CodexClaude = "codex+claude";
    public const string AgyClaude = "agy+claude";
    public const string Every = "all";

    /// <summary>설정 화면의 순서.</summary>
    public static readonly string[] All = [Codex, Agy, Claude, Both, CodexClaude, AgyClaude, Every];

    public static string Normalize(string? name)
    {
        var n = name?.Trim().ToLowerInvariant();
        return All.Contains(n) ? n! : Codex;
    }

    /// <summary>이름에 든 리뷰어(codex · agy · claude), 돌리는 순서대로.</summary>
    public static IReadOnlyList<string> Kinds(string? name) => Normalize(name) switch
    {
        Agy => [Agy],
        Claude => [Claude],
        Both => [Codex, Agy],
        CodexClaude => [Codex, Claude],
        AgyClaude => [Agy, Claude],
        Every => [Codex, Agy, Claude],
        _ => [Codex],
    };

    /// <summary>리뷰어 묶음에 맞는 이름. 묶음이 이름에 없으면(빈 것 등) null.</summary>
    public static string? NameFor(IEnumerable<string> kinds)
    {
        var set = kinds.Select(k => k.ToLowerInvariant()).ToHashSet();
        return All.FirstOrDefault(n => Kinds(n).Count == set.Count && Kinds(n).All(set.Contains));
    }

    public static string DisplayName(string kind) => kind switch
    {
        Agy => "agy",
        Claude => "Claude",
        _ => "Codex",
    };

    /// <summary>설정 값으로 실행기를 만든다. CLI 경로는 부를 때마다 다시 찾는다(설정에서 경로를 바꿨을 수 있다).</summary>
    public static IReviewRunner Create(string? name, AppSettings settings, ProcessJob job)
    {
        IReviewRunner One(string kind) => kind switch
        {
            Agy => new AgyReviewRunner(AgyAdapter.Locate(settings.AgyPath), job),
            Claude => new ClaudeReviewRunner(Locate(Claude, settings), job),
            _ => new CodexReviewRunner(Locate(Codex, settings), job),
        };
        var kinds = Kinds(name);
        return kinds.Count == 1 ? One(kinds[0]) : new CombinedReviewRunner(kinds.Select(One).ToList(), Normalize(name));
    }

    /// <summary>리뷰어 CLI 의 실행 파일(설정 경로 → PATH). 못 찾으면 null.</summary>
    public static string? Locate(string kind, AppSettings settings) =>
        kind == Agy ? AgyAdapter.Locate(settings.AgyPath) : AgentProcess.Locate(kind, settings.PathFor(kind));
}

/// <summary>리뷰 CLI 를 창 없이 띄우고 끝나기를 기다린다. 시간 상한 · 취소면 프로세스 트리를 끝낸다.</summary>
internal static class ReviewProcess
{
    public sealed record Run(int ExitCode, string Stdout, string Stderr, string? Error);

    internal static readonly string[] RelayVariables =
        [DelegateMcpServer.UrlVariable, AgyPlugin.HookUrlVariable, Vault.VaultOptions.EnvVariable];

    public static string WorkFolder(string jobId) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiSessionManager", "delegations", jobId);

    public static async Task<Run> RunAsync(string executable, IReadOnlyList<string> args, string workingDirectory,
        string? stdin, TimeSpan limit, ProcessJob job, CancellationToken ct)
    {
        var psi = ExecutableLocator.NeedsCmdShell(executable)
            ? new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe",
                $"/d /s /c \"{CommandLine.Build(executable, args)}\"")
            : new ProcessStartInfo(executable, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardInputEncoding = new UTF8Encoding(false);
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        psi.WorkingDirectory = workingDirectory;
        foreach (var name in AgentProcess.StrippedVariables) psi.Environment.Remove(name);
        // 맡은 쪽은 다시 맡기지 못한다: 리뷰 도구 · Hook 주소를 물려주지 않는다(agy 플러그인의 서버는 주소가 없으면 도구를 내놓지 않는다).
        foreach (var name in RelayVariables) psi.Environment.Remove(name);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new Run(-1, "", "", ex.Message);
        }
        try
        {
            job.Assign(process.Handle);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            AppLog.Info($"맡긴 프로세스를 잡에 묶지 못함 {ex.Message}");
        }
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        if (stdin is not null) await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new Run(-1, await SafeRead(stdout), await SafeRead(stderr), ct.IsCancellationRequested ? "cancelled" : "timeout");
        }
        return new Run(process.ExitCode, await SafeRead(stdout), await SafeRead(stderr), null);
    }

    private static async Task<string> SafeRead(Task<string> task)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            return "";
        }
    }

    public static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => !l.StartsWith("tokens used", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// <c>codex exec -s read-only --ephemeral --output-schema … -o … -</c>. 지시문은 표준 입력으로 넣는다(명령줄 길이 제한을 피한다).
/// read-only 라 파일을 고치지 못하고, ephemeral 이라 사용자의 Codex 대화 목록에 남지 않는다(2026-12-26 실측).
/// </summary>
public sealed class CodexReviewRunner(string? executable, ProcessJob job) : IReviewRunner
{
    public string Kind => Reviewers.Codex;
    public string DisplayName => "Codex";
    public bool Available => executable is not null;

    public static string WorkFolder(string jobId) => ReviewProcess.WorkFolder(jobId);

    public static IReadOnlyList<string> Arguments(string workingDirectory, string schemaFile, string outputFile) =>
        ["exec", "-s", "read-only", "--ephemeral", "--skip-git-repo-check", "-C", workingDirectory,
         "--output-schema", schemaFile, "-o", outputFile, "--color", "never", "-"];

    public async Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
    {
        var folder = WorkFolder(request.JobId);
        Directory.CreateDirectory(folder);
        var schema = Path.Combine(folder, "schema.json");
        var output = Path.Combine(folder, "result.json");
        await File.WriteAllTextAsync(schema, DelegatePolicy.ResultSchema, ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "prompt.md"), request.Prompt, ct);
        if (executable is null) return new ReviewOutcome(null, "codex-not-found", -1, folder);

        var run = await ReviewProcess.RunAsync(executable, Arguments(request.WorkingDirectory, schema, output),
            request.WorkingDirectory, request.Prompt, request.Timeout, job, ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "codex.log"), run.Stdout + "\n" + run.Stderr, CancellationToken.None);
        if (run.Error is not null) return new ReviewOutcome(null, run.Error, run.ExitCode, folder);
        if (run.ExitCode != 0)
            return new ReviewOutcome(null, ReviewProcess.LastLine(run.Stderr) ?? $"exit {run.ExitCode}", run.ExitCode, folder);
        if (!File.Exists(output)) return new ReviewOutcome(null, "no-output", 0, folder);
        var result = DelegatePolicy.ParseResult(await File.ReadAllTextAsync(output, CancellationToken.None));
        return result is null
            ? new ReviewOutcome(null, "bad-output", 0, folder)
            : new ReviewOutcome(result with { Findings = DelegatePolicy.Tag(result.Findings, DisplayName) }, null, 0, folder);
    }
}

/// <summary>
/// <c>agy --mode plan --sandbox --output-format json --json-schema … -p=…</c>.
/// agy 의 print 모드는 표준 입력을 읽지 않고, 지시문을 명령줄에 다 실으면 길이 제한(약 3만 2천 자)에 걸린다.
/// 그래서 지시문은 작업 폴더의 prompt.md 에 두고 "그 파일을 읽고 따르라" 고만 넘긴다(--add-dir 로 읽게 한다).
/// plan 모드 · 헤드리스라 파일 수정과 명령 실행은 묻지 않고 거절된다. 결과는 stdout JSON 의 structured_output.
/// agy 는 대화를 남기므로 끝나면 <c>agy conversations clean --yes &lt;id&gt;</c> 로 지운다(2026-12-26 실측, 1.6.4).
/// </summary>
public sealed class AgyReviewRunner(string? executable, ProcessJob job) : IReviewRunner
{
    public string Kind => Reviewers.Agy;
    public string DisplayName => "agy";
    public bool Available => executable is not null;

    public static IReadOnlyList<string> Arguments(string promptFile, string folder, string schemaFile, TimeSpan timeout) =>
        ["--mode", "plan", "--sandbox", "--output-format", "json", "--json-schema", schemaFile,
         "--add-dir", folder, "--print-timeout", $"{(int)Math.Max(1, timeout.TotalSeconds)}s",
         $"-p=Read the file {promptFile} and follow its instructions exactly. It contains a code review task. "
         + "Do not run any command and do not create, edit or delete any file. Reply only with the JSON the schema asks for."];

    public async Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
    {
        var folder = ReviewProcess.WorkFolder(request.JobId);
        Directory.CreateDirectory(folder);
        var schema = Path.Combine(folder, "schema.json");
        var prompt = Path.Combine(folder, "prompt.md");
        await File.WriteAllTextAsync(schema, DelegatePolicy.ResultSchema, ct);
        await File.WriteAllTextAsync(prompt, request.Prompt, ct);
        if (executable is null) return new ReviewOutcome(null, "agy-not-found", -1, folder);

        var run = await ReviewProcess.RunAsync(executable, Arguments(prompt, folder, schema, request.Timeout),
            request.WorkingDirectory, null, request.Timeout + TimeSpan.FromSeconds(30), job, ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "agy.log"), run.Stdout + "\n" + run.Stderr, CancellationToken.None);
        var (result, conversation, error) = ParseOutput(run.Stdout);
        if (conversation is not null) await ForgetConversationAsync(conversation, request.WorkingDirectory);
        if (run.Error is not null) return new ReviewOutcome(null, run.Error, run.ExitCode, folder);
        if (result is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(result), CancellationToken.None);
            return new ReviewOutcome(result with { Findings = DelegatePolicy.Tag(result.Findings, DisplayName) }, null, 0, folder);
        }
        return new ReviewOutcome(null, error ?? ReviewProcess.LastLine(run.Stderr) ?? $"exit {run.ExitCode}", run.ExitCode, folder);
    }

    /// <summary>agy --output-format json 의 출력을 읽는다. 결과 · 대화 ID · 실패 까닭.</summary>
    public static (ReviewResult? Result, string? Conversation, string? Error) ParseOutput(string stdout)
    {
        var start = stdout.IndexOf('{');
        if (start < 0) return (null, null, "no-output");
        try
        {
            using var doc = JsonDocument.Parse(stdout[start..]);
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var conversation = Str("conversation_id") is { Length: > 0 } c ? c : null;
            if (Str("status") is { } status && status != "SUCCESS")
                return (null, conversation, Str("error") is { Length: > 0 } e ? e : status.ToLowerInvariant());
            ReviewResult? result = null;
            if (root.TryGetProperty("structured_output", out var so) && so.ValueKind == JsonValueKind.Object)
                result = DelegatePolicy.ParseResult(so.GetRawText());
            if (result is null && Str("response") is { Length: > 0 } response)
                result = DelegatePolicy.ParseResult(response.Trim());
            return result is null ? (null, conversation, "bad-output") : (result, conversation, null);
        }
        catch (JsonException)
        {
            return (null, null, "bad-output");
        }
    }

    private async Task ForgetConversationAsync(string id, string workingDirectory)
    {
        if (executable is null || !Guid.TryParse(id, out _)) return;
        var run = await ReviewProcess.RunAsync(executable, ["conversations", "clean", "--yes", id], workingDirectory, null,
            TimeSpan.FromSeconds(30), job, CancellationToken.None);
        if (run.ExitCode != 0) AppLog.Info($"agy 리뷰 대화를 지우지 못함 {id} {run.Error ?? ReviewProcess.LastLine(run.Stderr)}");
    }
}

/// <summary>
/// <c>claude -p --output-format json --json-schema … --tools Read,Grep,Glob</c>. 지시문은 표준 입력으로 넣는다.
/// 읽기 도구만 주어 파일을 고치거나 명령을 돌리지 못한다. 사용자 설정(Hook · 권한 · MCP)은 읽지 않는다:
/// <c>--setting-sources ""</c> · <c>disableAllHooks</c> · <c>--strict-mcp-config</c>. 그래서 SessionEnd 같은 사용자 Hook 이 돌지 않고,
/// 리뷰 도구(msm_review)도 받지 않아 다시 맡기지 못한다. <c>--no-session-persistence</c> 라 대화 목록에도 남지 않는다.
/// 로그인(구독 · API 키)은 평소대로 쓴다. <c>--bare</c> 는 API 키만 받아 쓰지 않는다(2026-12-26 실측, 2.1.358).
/// </summary>
public sealed class ClaudeReviewRunner(string? executable, ProcessJob job) : IReviewRunner
{
    public string Kind => Reviewers.Claude;
    public string DisplayName => "Claude";
    public bool Available => executable is not null;

    /// <summary>스키마를 한 줄로(명령줄 인자로 넘긴다).</summary>
    internal static string CompactSchema => JsonSerializer.Serialize(JsonDocument.Parse(DelegatePolicy.ResultSchema).RootElement);

    public static IReadOnlyList<string> Arguments() =>
        ["-p", "--output-format", "json", "--json-schema", CompactSchema,
         "--tools", "Read,Grep,Glob", "--strict-mcp-config", "--no-session-persistence",
         "--setting-sources", "", "--settings", """{"disableAllHooks":true}"""];

    public async Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
    {
        var folder = ReviewProcess.WorkFolder(request.JobId);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "prompt.md"), request.Prompt, ct);
        if (executable is null) return new ReviewOutcome(null, "claude-not-found", -1, folder);

        var run = await ReviewProcess.RunAsync(executable, Arguments(), request.WorkingDirectory, request.Prompt, request.Timeout, job, ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "claude.log"), run.Stdout + "\n" + run.Stderr, CancellationToken.None);
        if (run.Error is not null) return new ReviewOutcome(null, run.Error, run.ExitCode, folder);
        var (result, error) = ParseOutput(run.Stdout);
        if (result is null)
            return new ReviewOutcome(null, error ?? ReviewProcess.LastLine(run.Stderr) ?? $"exit {run.ExitCode}", run.ExitCode, folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(result), CancellationToken.None);
        return new ReviewOutcome(result with { Findings = DelegatePolicy.Tag(result.Findings, DisplayName) }, null, 0, folder);
    }

    /// <summary>claude --output-format json 의 출력: structured_output(없으면 result 글). is_error 면 실패.</summary>
    public static (ReviewResult? Result, string? Error) ParseOutput(string stdout)
    {
        var start = stdout.IndexOf('{');
        if (start < 0) return (null, "no-output");
        try
        {
            using var doc = JsonDocument.Parse(stdout[start..]);
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True)
                return (null, Str("result") is { Length: > 0 } r ? r : Str("subtype") ?? "error");
            ReviewResult? result = null;
            if (root.TryGetProperty("structured_output", out var so) && so.ValueKind == JsonValueKind.Object)
                result = DelegatePolicy.ParseResult(so.GetRawText());
            if (result is null && Str("result") is { Length: > 0 } text)
                result = DelegatePolicy.ParseResult(text.Trim());
            return result is null ? (null, "bad-output") : (result, null);
        }
        catch (JsonException)
        {
            return (null, "bad-output");
        }
    }
}

/// <summary>
/// 리뷰어 둘을 함께 돌려 지적을 합친다. 한쪽만 실패하면 남은 쪽 결과를 쓰고 실패한 쪽은 Error 에 적는다.
/// 각자 하위 폴더(<c>&lt;작업&gt;\codex</c> · <c>&lt;작업&gt;\agy</c>)에 기록을 남긴다.
/// </summary>
public sealed class CombinedReviewRunner(IReadOnlyList<IReviewRunner> runners, string kind = Reviewers.Both) : IReviewRunner
{
    public string Kind => kind;
    public string DisplayName => string.Join(" · ", runners.Select(r => r.DisplayName));
    public bool Available => runners.Any(r => r.Available);

    public async Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
    {
        var folder = ReviewProcess.WorkFolder(request.JobId);
        Directory.CreateDirectory(folder);
        var active = runners.Where(r => r.Available).ToList();
        var outcomes = await Task.WhenAll(active.Select(r =>
            r.RunAsync(request with { JobId = Path.Combine(request.JobId, r.Kind) }, ct)));
        var ok = outcomes.Where(o => o.Result is not null).ToList();
        var errors = active.Zip(outcomes).Where(p => p.Second.Result is null)
            .Select(p => $"{p.First.DisplayName}: {p.Second.Error}")
            .Concat(runners.Where(r => !r.Available).Select(r => $"{r.DisplayName}: not-found"))
            .ToList();
        var error = errors.Count == 0 ? null : string.Join(" / ", errors);
        if (ok.Count == 0) return new ReviewOutcome(null, error ?? "no-output", -1, folder);
        var summary = string.Join("\n", active.Zip(outcomes).Where(p => p.Second.Result is not null)
            .Select(p => $"{p.First.DisplayName}: {p.Second.Result!.Summary}"));
        // 여럿이 같은 곳을 짚었으면 한 줄로 합치고 누가 짚었는지 모두 적는다.
        var findings = DelegatePolicy.MergeAgreeing(ok.SelectMany(o => o.Result!.Findings));
        return new ReviewOutcome(new ReviewResult(summary, findings), error, 0, folder);
    }
}
