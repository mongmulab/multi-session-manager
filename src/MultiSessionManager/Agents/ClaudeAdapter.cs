using MultiSessionManager.Pty;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Agents;

/// <summary>
/// Claude Code CLI 어댑터.
/// 세션 ID 는 앱이 먼저 정해 <c>--session-id</c> 로 넘기고, 다음 기동 때 같은 ID 로 <c>--resume</c> 한다.
/// CLI 출력을 읽어 ID 를 알아낼 필요가 없어진다.
/// </summary>
public sealed class ClaudeAdapter : IAgentAdapter
{
    private readonly string _executable;
    private readonly string _projectsDirectory;
    private readonly Func<Dictionary<string, string>> _baseEnvironment;

    public string Kind => "claude";

    /// <summary>
    /// 상태 알림을 받을 곳. 있으면 세션마다 Hook 설정 파일을 만들어 <c>--settings</c> 로 넘긴다.
    /// 사용자의 settings.json 은 고치지 않는다. Claude 는 이 Hook 을 사용자 Hook 에 더해서 돌린다(바꿔치지 않는다).
    /// </summary>
    public HookServer? Hooks { get; set; }

    /// <summary>세션별 Hook 설정 파일을 두는 곳.</summary>
    public string HookSettingsDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiSessionManager", "hooks");

    /// <summary>세션마다 vault 를 붙일지 정한다. null 을 돌려주면 붙이지 않는다.</summary>
    public Func<SessionRecord, Vault.VaultOptions?>? Vault { get; set; }

    /// <summary>세션마다 리뷰 맡기기 MCP 도구를 붙일지 정한다. 앱 수신기 주소를 돌려주면 붙이고, null 이면 붙이지 않는다.</summary>
    public Func<SessionRecord, string?>? ReviewUrl { get; set; }

    /// <summary>vault MCP 서버로 띄울 실행 파일(이 앱).</summary>
    public string? VaultExecutable { get; set; } = global::MultiSessionManager.Vault.VaultLaunch.AppExecutable;

    // 상태에 쓰는 Hook 만 건다. 짧게 끊어, 앱이 응답하지 못해도 Claude 가 기다리지 않게 한다.
    internal static readonly string[] HookEvents =
        ["UserPromptSubmit", "PostToolUse", "PostToolUseFailure", "Stop", "StopFailure", "PermissionRequest", "Notification"];

    internal static string HookSettingsJson(string url, string? statusLineScript = null)
    {
        var hook = new[] { new { type = "http", url, timeout = 3 } };
        var hooks = HookEvents.ToDictionary(e => e, e => (object)(e.StartsWith("PostToolUse") ? new object[] { new { matcher = "*", hooks = hook } } : new object[] { new { hooks = hook } }));
        // 사용량 표시를 켰을 때만 상태줄을 바꾼다. 원래 상태줄은 중계 명령이 대신 돌려 화면은 같다.
        return statusLineScript is null
            ? System.Text.Json.JsonSerializer.Serialize(new { hooks })
            : System.Text.Json.JsonSerializer.Serialize(new { hooks, statusLine = global::MultiSessionManager.Usage.StatusLineRelay.Setting(statusLineScript) });
    }

    /// <summary>하단 사용량 표시가 켜져 있는가. 켜져 있으면 Claude 상태줄로 사용 한도를 받는다.</summary>
    public Func<bool>? UsageEnabled { get; set; }

    public ClaudeAdapter(string executable, string? projectsDirectory = null, Func<Dictionary<string, string>>? baseEnvironment = null)
    {
        _executable = executable;
        _projectsDirectory = projectsDirectory ?? DefaultProjectsDirectory();
        _baseEnvironment = baseEnvironment ?? EnvironmentBlock.FromCurrentProcess;
    }

    public static string DefaultProjectsDirectory()
    {
        var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(configDir))
            configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return Path.Combine(configDir, "projects");
    }

    /// <summary>설정에 경로가 있고 그 파일이 있으면 그것을, 아니면 PATH 에서 찾은 claude 를 쓴다.</summary>
    public static ClaudeAdapter? TryCreate(string? configuredPath = null)
    {
        var path = AgentProcess.Locate("claude", configuredPath);
        return path is null ? null : new ClaudeAdapter(path);
    }

    public IReadOnlyList<string> BuildArguments(SessionRecord session) => BuildArguments(session, HasConversation(session));

    private static IReadOnlyList<string> BuildArguments(SessionRecord session, bool resumes)
    {
        var args = new List<string>();
        if (resumes)
            args.AddRange(["--resume", session.AgentSessionId]);
        else
            args.AddRange(["--session-id", session.AgentSessionId]);

        if (!string.IsNullOrWhiteSpace(session.Title))
            args.AddRange(["--name", session.Title]);
        return args;
    }

    public PtyStartInfo BuildStartInfo(SessionRecord session, int columns, int rows) => Prepare(session, columns, rows).StartInfo;

    public AgentLaunch Prepare(SessionRecord session, int columns, int rows)
    {
        var resumes = HasConversation(session);
        var env = AgentProcess.Environment(_baseEnvironment);

        var args = BuildArguments(session, resumes).ToList();
        // 첫 지시는 값을 여러 개 받는 옵션(--mcp-config · --allowedTools)보다 앞에 둔다. 뒤에 두면 그 옵션의 값으로 먹힌다.
        if (session.TakeInitialPrompt() is { } prompt) args.Add(prompt);
        if (Hooks is not null)
        {
            // 포트가 실행마다 바뀌므로 띄울 때마다 새로 쓴다.
            Directory.CreateDirectory(HookSettingsDirectory);
            var path = Path.Combine(HookSettingsDirectory, session.Id + ".json");
            string? script = null;
            if (UsageEnabled?.Invoke() == true)
            {
                // 사용량 표시: 상태줄을 중계 스크립트로 바꾸고, 원래 상태줄은 그 스크립트가 대신 돌린다.
                var configDir = Path.GetDirectoryName(_projectsDirectory) ?? "";
                var original = global::MultiSessionManager.Usage.StatusLineRelay.OriginalCommand(session.WorkingDirectory, configDir);
                script = Path.Combine(HookSettingsDirectory, session.Id + ".statusline.ps1");
                // Windows PowerShell 5.1 은 BOM 이 없으면 한글 등 비 ASCII 글자를 시스템 코드 페이지로 읽는다.
                File.WriteAllText(script, global::MultiSessionManager.Usage.StatusLineRelay.Script(Hooks.StatusUrlFor(session.Id), original), new System.Text.UTF8Encoding(true));
            }
            File.WriteAllText(path, HookSettingsJson(Hooks.UrlFor(session.Id), script));
            args.AddRange(["--settings", path]);
        }
        var vault = Vault?.Invoke(session);
        var reviewUrl = ReviewUrl?.Invoke(session);
        if ((vault is not null || reviewUrl is not null) && VaultExecutable is { } exe)
        {
            Directory.CreateDirectory(HookSettingsDirectory);
            var config = Path.Combine(HookSettingsDirectory, session.Id + ".mcp.json");
            File.WriteAllText(config, global::MultiSessionManager.Delegation.ReviewLaunch.ClaudeConfigJson(exe, vault, reviewUrl));
            args.AddRange(vault is not null
                ? global::MultiSessionManager.Vault.VaultLaunch.ClaudeArguments(config, vault)
                : ["--mcp-config", config]);
            if (reviewUrl is not null) args.AddRange(global::MultiSessionManager.Delegation.ReviewLaunch.ClaudeAllowedTools);
        }
        return new AgentLaunch(AgentProcess.StartInfo(_executable, args, session.WorkingDirectory, env, columns, rows), resumes);
    }

    public bool CanListConversations => true;

    public bool FollowsReportedConversation => true;

    public IReadOnlyList<PastConversation> ListConversations(string workingDirectory) =>
        PastConversations.Claude(_projectsDirectory, workingDirectory);

    public bool HasConversation(SessionRecord session) =>
        ClaudeTranscriptLocator.Find(_projectsDirectory, session.AgentSessionId) is not null;

    public Usage.TaskTokens? Tokens(SessionRecord session, DateTimeOffset from, DateTimeOffset to) =>
        ClaudeTranscriptLocator.Find(_projectsDirectory, session.AgentSessionId) is { } path ? Usage.TaskUsage.Claude(path, from, to) : null;
}
