using System.Diagnostics;

namespace MultiSessionManager.Agents;

/// <summary>이 PC 의 AI CLI 하나를 살펴본 결과.</summary>
/// <param name="Path">찾은 실행 파일. 없으면 null.</param>
/// <param name="Version">--version 첫 줄. 알아내지 못하면 null.</param>
public sealed record CliInfo(string Kind, string Name, string? Path, string? Version, bool Supported, string InstallUrl)
{
    public bool Found => Path is not null;
}

/// <summary>
/// 첫 실행 안내·피드백에 쓰려고 claude · codex · gemini 가 있는지, 어떤 판인지 본다.
/// --version 만 부른다. 세션을 띄우지 않으므로 사용자 설정이나 대화 기록을 건드리지 않는다.
/// </summary>
public static class CliProbe
{
    public sealed record Known(string Kind, string Name, bool Supported, string InstallUrl);

    public static readonly Known[] All =
    [
        new("claude", "Claude Code", true, "https://github.com/anthropics/claude-code"),
        new("codex", "Codex CLI", true, "https://github.com/openai/codex"),
        new("gemini", "Gemini CLI", true, "https://github.com/google-gemini/gemini-cli"),
        new("agy", "Antigravity CLI (agy)", true, "https://antigravity.google/docs/cli/install"),
    ];

    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(8);

    /// <summary>셋을 나란히 본다. 설정에 경로가 있고 그 파일이 있으면 그것을 쓴다.</summary>
    public static async Task<IReadOnlyList<CliInfo>> ProbeAllAsync(Func<string, string?>? configuredPath = null)
    {
        var tasks = All.Select(k => Task.Run(() =>
        {
            var path = k.Kind == "agy" ? AgyAdapter.Locate(configuredPath?.Invoke(k.Kind)) : AgentProcess.Locate(k.Kind, configuredPath?.Invoke(k.Kind));
            var version = path is null ? null : ReadVersion(path, VersionTimeout);
            return new CliInfo(k.Kind, k.Name, path, version, k.Supported, k.InstallUrl);
        }));
        return await Task.WhenAll(tasks);
    }

    /// <summary><c>실행파일 --version</c> 의 첫 줄. 시간 안에 끝나지 않거나 실패하면 null.</summary>
    public static string? ReadVersion(string path, TimeSpan timeout)
    {
        var start = ExecutableLocator.NeedsCmdShell(path)
            // .cmd 는 cmd.exe 를 거친다. /s 와 바깥 따옴표 한 쌍으로 공백 있는 경로를 지킨다.
            ? new ProcessStartInfo("cmd.exe", $"/d /s /c \"\"{path}\" --version\"")
            : new ProcessStartInfo(path, "--version");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.RedirectStandardInput = true;
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                AppLog.Info($"버전 확인 시간 초과 {path}");
                return null;
            }
            return FirstLine(output.Result) ?? FirstLine(error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            AppLog.Error($"버전 확인 실패 {path}", ex);
            return null;
        }
    }

    /// <summary>빈 줄을 건너뛴 첫 줄. 화면 제어 문자는 떼고 너무 길면 자른다.</summary>
    internal static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = System.Text.RegularExpressions.Regex.Replace(raw, @"\x1B\[[0-9;?]*[A-Za-z]", "").Trim();
            if (line.Length > 0)
                return line.Length > 80 ? line[..80] : line;
        }
        return null;
    }
}
