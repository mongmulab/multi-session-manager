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

    /// <summary>설정으로 이 세션에 도구를 붙일지. 맡기기가 꺼졌거나 에이전트 요청을 허락하지 않았으면 붙이지 않는다.</summary>
    public static bool Enabled(DelegateOptions options) =>
        options.AgentTool && DelegatePolicy.Parse(options.Mode) != DelegateMode.Off;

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
    /// Claude 에서 묻지 않고 쓰게 할 도구: 상태 · 결과 읽기만. 리뷰 시작(request_review)은 Claude 의 권한 확인을 그대로 거친다
    /// (앱의 확인 창은 그 뒤에 따로 뜬다).
    /// </summary>
    public static IReadOnlyList<string> ClaudeAllowedTools =>
        ["--allowedTools", $"mcp__{DelegateMcpServer.ServerName}__{DelegateMcpServer.StatusTool},mcp__{DelegateMcpServer.ServerName}__{DelegateMcpServer.ResultTool}"];

    public static IReadOnlyList<string> CodexArguments(string executable, string url)
    {
        var name = DelegateMcpServer.ServerName;
        var list = string.Join(", ", ServerArguments(url).Select(Vault.VaultLaunch.Toml));
        return
        [
            "-c", $"mcp_servers.{name}.command={Vault.VaultLaunch.Toml(executable)}",
            "-c", $"mcp_servers.{name}.args=[{list}]",
            "-c", $"mcp_servers.{name}.tool_timeout_sec={CodexToolTimeoutSeconds}",
            // Claude 와 같은 규칙: 상태 · 결과 읽기는 묻지 않고, 리뷰 시작은 Codex 의 승인을 거친다.
            "-c", $"mcp_servers.{name}.tools.{DelegateMcpServer.StatusTool}.approval_mode='approve'",
            "-c", $"mcp_servers.{name}.tools.{DelegateMcpServer.ResultTool}.approval_mode='approve'",
        ];
    }
}
