using System.Text;
using System.Text.Json;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Vault;

/// <summary>
/// 세션을 띄울 때 vault MCP 서버를 CLI 에 붙이는 인자를 만든다. 사용자의 CLI 설정 파일은 고치지 않는다.
/// Claude Code: 세션별 JSON 을 <c>--mcp-config</c> 로. Codex: <c>-c mcp_servers.vault.*</c> 로.
/// agy: 시작 인자로 MCP 서버를 더할 수 없어(<c>--settings</c> 도 받지 않는다) 앱의 agy 플러그인에 서버를 두고,
/// 값은 환경 변수(<see cref="VaultOptions.EnvVariable"/>)로 넘긴다.
/// </summary>
public static class VaultLaunch
{
    /// <summary>agy 는 앱의 agy 플러그인(설정에서 켬)이 깔려 있어야 실제로 붙는다.</summary>
    public static bool Supports(string agentKind) => agentKind is "claude" or "codex" or "agy";

    /// <summary>설정과 세션으로 이번 실행의 vault 값을 정한다. 끔이거나 폴더가 없으면 null.</summary>
    public static VaultOptions? ForSession(AppSettings settings, SessionRecord session)
    {
        var mode = VaultOptions.ParseMode(settings.VaultMode);
        if (mode == VaultMode.Off || session.VaultDisabled || !Supports(session.Agent)) return null;
        if (string.IsNullOrWhiteSpace(settings.VaultPath) || !Directory.Exists(settings.VaultPath)) return null;
        var inbox = string.IsNullOrWhiteSpace(settings.VaultInbox) ? VaultOptions.DefaultInbox : settings.VaultInbox!.Trim().Trim('/', '\\');
        return new VaultOptions(settings.VaultPath, mode, inbox, settings.VaultSnapshot, session.Id);
    }

    /// <summary>
    /// 앱 실행 파일. 단일 파일 게시본이면 그 exe(이름을 바꿨어도), 개발 중이면 bin 의 exe.
    /// <c>dotnet MultiSessionManager.dll</c> 로 띄우면 dotnet.exe 라 서버로 쓸 수 없어 null.
    /// </summary>
    public static string? AppExecutable => ExecutableFrom(Environment.ProcessPath);

    internal static string? ExecutableFrom(string? processPath) =>
        processPath is { } p && p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        !Path.GetFileName(p).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ? p : null;

    public static string ClaudeConfigJson(string executable, VaultOptions options) =>
        JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                [VaultMcpServer.ServerName] = new { type = "stdio", command = executable, args = options.ToArguments() },
            },
        });

    /// <summary>Claude 에 더할 인자. 읽기 전용이면 쓰기 도구를 한 번 더 막는다(서버가 내놓지 않지만, 겹으로 둔다).</summary>
    public static IReadOnlyList<string> ClaudeArguments(string configFile, VaultOptions options)
    {
        var args = new List<string> { "--mcp-config", configFile };
        if (!options.CanWrite) args.AddRange(["--disallowedTools", $"mcp__{VaultMcpServer.ServerName}__write"]);
        return args;
    }

    /// <summary>Codex 에 더할 인자. 하위 명령(resume) 앞에 둔다.</summary>
    public static IReadOnlyList<string> CodexArguments(string executable, VaultOptions options)
    {
        var list = string.Join(", ", options.ToArguments().Select(Toml));
        return
        [
            "-c", $"mcp_servers.{VaultMcpServer.ServerName}.command={Toml(executable)}",
            "-c", $"mcp_servers.{VaultMcpServer.ServerName}.args=[{list}]",
        ];
    }

    /// <summary>TOML 문자열. 작은따옴표가 없으면 문자 그대로(역슬래시를 그대로 둔다), 있으면 이스케이프한 큰따옴표 문자열.</summary>
    internal static string Toml(string value)
    {
        if (!value.Contains('\'') && !value.Any(char.IsControl)) return "'" + value + "'";
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsControl(c)) sb.Append($"\\u{(int)c:X4}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
