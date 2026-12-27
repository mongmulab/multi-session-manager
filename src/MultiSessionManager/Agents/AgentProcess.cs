using MultiSessionManager.Pty;

namespace MultiSessionManager.Agents;

/// <summary>CLI 마다 같은 부분: 물려받은 환경 정리, 터미널 변수, .cmd 를 cmd.exe 로 감싸기.</summary>
internal static class AgentProcess
{
    // 이 앱을 Claude Code 안에서 띄웠을 때 물려받는, 바깥 세션에 묶인 값. 남겨 두면 자식 CLI 가
    // 자기를 중첩 실행이나 바깥 세션의 일부로 여긴다. 사용자 설정용 CLAUDE_CODE_* (예: GIT_BASH_PATH)는 건드리지 않는다.
    internal static readonly string[] StrippedVariables =
    [
        "CLAUDECODE", "AI_AGENT", "CLAUDE_PID", "CLAUDE_EFFORT",
        "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SSE_PORT", "CLAUDE_CODE_EXECPATH",
        "CLAUDE_CODE_SESSION_ID", "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_SESSION_ATTENDED",
        "CLAUDE_CODE_BRIDGE_SESSION_ID", "CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_MESSAGING_TOKEN",
    ];

    // Ctrl+C: 입력 중이면 지우고, 답하는 중이면 멈추고, 빈 입력에서 두 번이면 나간다. 세 번이면 어느 경우든 나간다.
    // Claude · Codex · agy 모두 같은 길로 나간다.
    internal static readonly IReadOnlyList<string> QuitInput = ["\u0003", "\u0003", "\u0003"];

    public static Dictionary<string, string> Environment(Func<Dictionary<string, string>> baseEnvironment)
    {
        var env = baseEnvironment();
        foreach (var name in StrippedVariables)
            env.Remove(name);
        // 터미널 색·유니코드 처리를 xterm.js 기준으로 맞춘다.
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        return env;
    }

    public static PtyStartInfo StartInfo(string executable, IReadOnlyList<string> args, string workingDirectory,
        IReadOnlyDictionary<string, string> env, int columns, int rows)
    {
        if (ExecutableLocator.NeedsCmdShell(executable))
        {
            var comspec = System.Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
            // cmd /s /c "...": 바깥 따옴표 한 쌍만 벗기고 나머지는 그대로 둔다.
            // cmd 는 줄바꿈에서 명령을 끊는다. 여러 줄 인자(비교 실행의 첫 지시)는 한 줄로 편다.
            var inner = CommandLine.Build(executable, args.Select(CmdSafe).ToList());
            return new PtyStartInfo(comspec, ["/d", "/s", "/c", inner], workingDirectory, env, columns, rows, QuitInput);
        }
        return new PtyStartInfo(executable, args, workingDirectory, env, columns, rows, QuitInput);
    }

    internal static string CmdSafe(string arg) =>
        arg.Contains('\n') || arg.Contains('\r') ? string.Join(" ", arg.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)) : arg;

    /// <summary>설정에 경로가 있고 그 파일이 있으면 그것을, 아니면 PATH 에서 찾는다.</summary>
    public static string? Locate(string name, string? configuredPath) =>
        configuredPath is not null && File.Exists(configuredPath) ? configuredPath : ExecutableLocator.Find(name);
}
