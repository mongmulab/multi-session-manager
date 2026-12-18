using System.Diagnostics;
using System.Text;

namespace MultiSessionManager.Git;

/// <summary>git 을 한 번 돌리고 결과를 받는다. git 이 없거나 오래 걸리면 실패(코드 -1)로 돌려준다.</summary>
public static class GitCli
{
    public sealed record Result(int Code, string Output, string Error)
    {
        public bool Ok => Code == 0;
        public string FirstErrorLine => (Error.Length > 0 ? Error : Output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
    }

    public static Result Run(string directory, params string[] args) => Run(directory, TimeSpan.FromSeconds(30), args);

    public static Result Run(string directory, TimeSpan timeout, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(directory);
            foreach (var a in args) psi.ArgumentList.Add(a);
            // 자격 증명 · 편집기를 묻는 창이 뜨지 않게 한다.
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout))
            {
                p.Kill(entireProcessTree: true);
                return new Result(-1, "", "git timed out");
            }
            return new Result(p.ExitCode, output.Result, error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new Result(-1, "", ex.Message);
        }
    }
}
