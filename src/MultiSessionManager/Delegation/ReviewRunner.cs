using System.Diagnostics;
using System.Text;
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
/// <c>codex exec -s read-only --ephemeral --output-schema … -o … -</c>. 지시문은 표준 입력으로 넣는다(명령줄 길이 제한을 피한다).
/// read-only 라 파일을 고치지 못하고, ephemeral 이라 사용자의 Codex 대화 목록에 남지 않는다(2026-12-26 실측).
/// </summary>
public sealed class CodexReviewRunner(string? executable, ProcessJob job) : IReviewRunner
{
    public string Kind => "codex";
    public string DisplayName => "Codex";
    public bool Available => executable is not null;

    public static string WorkFolder(string jobId) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiSessionManager", "delegations", jobId);

    public static IReadOnlyList<string> Arguments(string workingDirectory, string schemaFile, string outputFile) =>
        ["exec", "-s", "read-only", "--ephemeral", "--skip-git-repo-check", "-C", workingDirectory,
         "--output-schema", schemaFile, "-o", outputFile, "--color", "never", "-"];

    public async Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
    {
        var folder = WorkFolder(request.JobId);
        Directory.CreateDirectory(folder);
        var schema = Path.Combine(folder, "schema.json");
        var output = Path.Combine(folder, "result.json");
        var log = Path.Combine(folder, "codex.log");
        await File.WriteAllTextAsync(schema, DelegatePolicy.ResultSchema, ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "prompt.md"), request.Prompt, ct);
        if (executable is null) return new ReviewOutcome(null, "codex-not-found", -1, folder);

        var args = Arguments(request.WorkingDirectory, schema, output);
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
        psi.WorkingDirectory = request.WorkingDirectory;
        foreach (var name in AgentProcess.StrippedVariables) psi.Environment.Remove(name);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new ReviewOutcome(null, ex.Message, -1, folder);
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
        await process.StandardInput.WriteAsync(request.Prompt);
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(request.Timeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await File.WriteAllTextAsync(log, await SafeRead(stdout) + "\n" + await SafeRead(stderr), CancellationToken.None);
            return new ReviewOutcome(null, ct.IsCancellationRequested ? "cancelled" : "timeout", -1, folder);
        }
        var errText = await SafeRead(stderr);
        await File.WriteAllTextAsync(log, await SafeRead(stdout) + "\n" + errText, CancellationToken.None);
        if (process.ExitCode != 0)
            return new ReviewOutcome(null, LastLine(errText) ?? $"exit {process.ExitCode}", process.ExitCode, folder);
        if (!File.Exists(output)) return new ReviewOutcome(null, "no-output", 0, folder);
        var result = DelegatePolicy.ParseResult(await File.ReadAllTextAsync(output, CancellationToken.None));
        return result is null
            ? new ReviewOutcome(null, "bad-output", 0, folder)
            : new ReviewOutcome(result, null, 0, folder);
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

    private static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => !l.StartsWith("tokens used", StringComparison.OrdinalIgnoreCase));
}
