using System.Text.Json;

namespace MultiSessionManager.Agents;

/// <summary>
/// agy 에 상태 알림(Hook)과 vault MCP 서버를 붙이는 플러그인.
/// agy 는 Claude 처럼 세션마다 Hook · MCP 를 인자로 받지 않는다(<c>--settings</c> 도 hooks · mcpServers 를 거절한다).
/// 그래서 agy 의 전역 자리(<c>~/.gemini/config/plugins/&lt;이름&gt;/</c>)에 이 앱 몫의 폴더 하나를 두고,
/// 세션마다 다른 값은 환경 변수로 넘긴다. agy 는 Hook 명령과 MCP 서버에 자기 환경을 물려준다(agy 1.6.1 에서 확인).
/// 앱 밖에서 agy 를 띄우면 그 변수가 없어 Hook 은 아무것도 하지 않고, vault 서버는 도구를 내놓지 않는다.
/// 사용자의 hooks.json · mcp_config.json 은 건드리지 않는다. 지울 때는 이 폴더만 지운다.
/// </summary>
public sealed class AgyPlugin
{
    public const string FolderName = "multi-session-manager";

    /// <summary>Hook 이 상태를 보낼 주소. 앱이 agy 를 띄울 때만 넣는다.</summary>
    public const string HookUrlVariable = "MSM_AGY_HOOK_URL";

    // PreToolUse 는 걸지 않는다. agy 는 이 Hook 의 답에 decision 이 없으면 "allow" 로 보아,
    // 사용자가 정한 권한 확인을 건너뛸 수 있다. 상태에는 아래 넷이면 된다.
    internal static readonly string[] Events = ["SessionStart", "PreInvocation", "PostToolUse", "Stop"];

    public string Directory { get; }

    public AgyPlugin(string? directory = null) => Directory = directory ?? DefaultDirectory();

    public static string DefaultDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config", "plugins", FolderName);

    public bool IsInstalled => File.Exists(Path.Combine(Directory, "plugin.json"));

    /// <summary>
    /// Windows 에서 agy 는 Hook 명령을 <c>cmd /c</c> 로 돌린다. 변수가 있으면 받은 JSON 을 그대로 앱에 POST 하고
    /// 앱의 답(<c>{}</c>)을 돌려준다. 없으면 <c>{}</c> 만 찍는다(agy 는 stdout 을 JSON 으로 읽는다).
    /// curl.exe 는 Windows 10 1803 부터 들어 있다. 실패해도 agy 는 기록만 남기고 그대로 간다.
    /// 큰따옴표는 쓰지 않는다. 명령이 cmd /c 에 넘어가며 \" 로 바뀌면 cmd 가 읽지 못한다. 주소(127.0.0.1 · 토큰 · 16진수 세션 ID)에는 빈칸이 없다.
    /// </summary>
    internal static string HookCommand =>
        $"if defined {HookUrlVariable} (curl.exe -s -m 3 -H Content-Type:application/json --data-binary @- %{HookUrlVariable}%) else (echo {{}})";

    internal static string HooksJson()
    {
        var handler = new { type = "command", command = HookCommand, timeout = 5 };
        var spec = new Dictionary<string, object>();
        foreach (var e in Events)
            spec[e] = e == "PostToolUse" ? new object[] { new { matcher = "*", hooks = new[] { handler } } } : new object[] { handler };
        return JsonSerializer.Serialize(new Dictionary<string, object> { [FolderName] = spec }, Indented);
    }

    internal static string McpJson(string executable) =>
        JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                [Vault.VaultMcpServer.ServerName] = new { command = executable, args = new[] { Vault.VaultOptions.EnvFlag } },
                // 리뷰 맡기기: 주소는 앱이 띄운 agy 에만 환경 변수로 있다. 없으면 도구를 내놓지 않는다.
                [Delegation.DelegateMcpServer.ServerName] = new { command = executable, args = new[] { Delegation.DelegateMcpServer.EnvFlag } },
            },
        }, Indented);

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// 폴더를 만들거나 새로 쓴다. 앱을 옮겼을 수 있어 켤 때마다 다시 쓴다.
    /// <paramref name="vaultExecutable"/> 가 없으면(개발 중 dotnet 실행 등) vault 서버는 넣지 않는다.
    /// </summary>
    public void Install(string? vaultExecutable)
    {
        System.IO.Directory.CreateDirectory(Directory);
        Write("plugin.json", JsonSerializer.Serialize(new
        {
            name = FolderName,
            author = "AI CLI Multi-Session Manager",
            homepage = "https://github.com/mongmulab/multi-session-manager",
        }, Indented));
        Write("hooks.json", HooksJson());
        var mcp = Path.Combine(Directory, "mcp_config.json");
        if (vaultExecutable is not null) Write("mcp_config.json", McpJson(vaultExecutable));
        else if (File.Exists(mcp)) File.Delete(mcp);
    }

    /// <summary>이 앱이 만든 폴더만 지운다.</summary>
    public void Uninstall()
    {
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(Directory, name);
        if (File.Exists(path) && File.ReadAllText(path) == text) return;
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}
