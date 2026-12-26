using System.Text.Json;

namespace MultiSessionManager.Delegation;

/// <summary>
/// 세션을 띄울 때 리뷰 맡기기 MCP 서버(<see cref="DelegateMcpServer"/>)를 CLI 에 붙이는 인자를 만든다.
/// 사용자의 CLI 설정 파일은 고치지 않는다(vault 와 같은 길).
/// </summary>
public static class ReviewLaunch
{
    /// <summary>Codex 가 도구 답을 기다리는 시간(초). 사용자 확인 · 결과 기다림이 있어 기본(60초)보다 길게 둔다.</summary>
    public const int CodexToolTimeoutSeconds = 900;

    /// <summary>리뷰 맡기기 도구를 줄지. 맡기기가 꺼졌거나 에이전트 요청을 허락하지 않았으면 주지 않는다.</summary>
    public static bool ReviewEnabled(DelegateOptions options) =>
        options.AgentTool && DelegatePolicy.Parse(options.Mode) != DelegateMode.Off;

    /// <summary>설정으로 이 세션에 MCP 서버를 붙일지(리뷰 · 세션 넘기기 중 하나라도 켜졌으면).</summary>
    public static bool Enabled(DelegateOptions options) => ReviewEnabled(options) || options.SessionTool;

    /// <summary>서버가 내놓을 도구 묶음(review · sessions). 주소 끝에 <c>?tools=</c> 로 붙여 서버에 알린다.</summary>
    public static string Groups(DelegateOptions options) =>
        string.Join(",", new[] { ReviewEnabled(options) ? DelegateMcpServer.ReviewGroup : null, options.SessionTool ? DelegateMcpServer.SessionsGroup : null }.OfType<string>());

    /// <summary>세션에 줄 주소. 붙일 도구가 없으면 null.</summary>
    public static string? UrlFor(string baseUrl, DelegateOptions options) =>
        Enabled(options) ? baseUrl + "?tools=" + Groups(options) : null;

    public static IReadOnlyList<string> ServerArguments(string url) => [DelegateMcpServer.Flag, url];

    /// <summary>Claude 의 --mcp-config 파일. vault 와 리뷰 서버 중 있는 것만 담는다.</summary>
    public static string ClaudeConfigJson(string executable, Vault.VaultOptions? vault, string? reviewUrl)
    {
        var servers = new Dictionary<string, object>();
        if (vault is not null)
            servers[Vault.VaultMcpServer.ServerName] = new { type = "stdio", command = executable, args = vault.ToArguments() };
        if (reviewUrl is not null)
            servers[DelegateMcpServer.ServerName] = new { type = "stdio", command = executable, args = ServerArguments(reviewUrl) };
        return JsonSerializer.Serialize(new { mcpServers = servers });
    }

    /// <summary>
    /// 묻지 않고 쓰게 할 도구: 상태 · 결과 읽기, 세션 목록, 받은 요청에 답하기, 답 기다리기.
    /// 일을 시작하는 도구(request_review · ask_session)는 CLI 의 권한 확인을 그대로 거친다(앱의 확인 창은 그 뒤에 따로 뜬다).
    /// </summary>
    public static readonly string[] AutoApprovedTools =
        [DelegateMcpServer.StatusTool, DelegateMcpServer.ResultTool, SessionRelay.ListTool, SessionRelay.AnswerTool, SessionRelay.GetTool];

    public static IReadOnlyList<string> ClaudeAllowedTools =>
        ["--allowedTools", string.Join(",", AutoApprovedTools.Select(t => $"mcp__{DelegateMcpServer.ServerName}__{t}"))];

    public static IReadOnlyList<string> CodexArguments(string executable, string url)
    {
        var name = DelegateMcpServer.ServerName;
        var list = string.Join(", ", ServerArguments(url).Select(Vault.VaultLaunch.Toml));
        return
        [
            "-c", $"mcp_servers.{name}.command={Vault.VaultLaunch.Toml(executable)}",
            "-c", $"mcp_servers.{name}.args=[{list}]",
            "-c", $"mcp_servers.{name}.tool_timeout_sec={CodexToolTimeoutSeconds}",
            // Claude 와 같은 규칙: 읽기 · 답하기는 묻지 않고, 리뷰 시작 · 세션에 넘기기는 Codex 의 승인을 거친다.
            .. AutoApprovedTools.SelectMany(t => new[] { "-c", $"mcp_servers.{name}.tools.{t}.approval_mode='approve'" }),
        ];
    }
}
