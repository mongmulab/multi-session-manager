using System.Diagnostics;
using System.IO;
using System.Text;

namespace MultiSessionManager.Delegation;

/// <summary>검증 명령 한 번의 결과. 출력은 끝부분만 남긴다.</summary>
public sealed record VerifyResult(bool Passed, int ExitCode, bool TimedOut, string Output);

/// <summary>작업판 검증 명령을 그 일의 폴더에서 cmd.exe 로 돌린다. 창을 띄우지 않고, 시간이 넘으면 프로세스 나무째 끝낸다.</summary>
public static class VerifyRunner
{
    public const int MaxOutputChars = 3000;

    public static async Task<VerifyResult> RunAsync(string folder, string command, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!Directory.Exists(folder)) return new VerifyResult(false, -1, false, "folder not found: " + folder);
        var psi = new ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // ArgumentList 는 안쪽 따옴표를 \" 로 바꿔 cmd 가 못 읽는다. /s /c "…" 는 맨 앞뒤 따옴표만 떼고 그대로 돌린다.
        psi.Arguments = "/d /s /c \"" + command + "\"";
        // 명령(스크립트)이 작업판 검증으로 돌고 있는지 알 수 있게.
        psi.Environment["MSM_VERIFY"] = "1";
        var output = new Tail(MaxOutputChars * 2);
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.Add(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) output.Add(e.Data); };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new VerifyResult(false, -1, false, ex.Message);
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
            ct.ThrowIfCancellationRequested();
        }
        // 비동기 읽기가 끝 줄까지 받도록 한 번 더 기다린다(종료 뒤 인자 없는 WaitForExit).
        if (!timedOut) process.WaitForExit();
        var exit = timedOut ? -1 : process.ExitCode;
        var text = output.ToString();
        if (text.Length > MaxOutputChars) text = "…\n" + text[^MaxOutputChars..];
        return new VerifyResult(!timedOut && exit == 0, exit, timedOut, text.Trim());
    }

    /// <summary>끝에서 이만큼만 남기는 글 모음.</summary>
    private sealed class Tail(int max)
    {
        private readonly StringBuilder _sb = new();

        public void Add(string line)
        {
            lock (_sb)
            {
                _sb.Append(line).Append('\n');
                if (_sb.Length > max * 2) _sb.Remove(0, _sb.Length - max);
            }
        }

        public override string ToString()
        {
            lock (_sb) return _sb.ToString();
        }
    }
}
