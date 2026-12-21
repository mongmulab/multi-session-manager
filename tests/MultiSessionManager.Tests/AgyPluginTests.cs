using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;
using MultiSessionManager.Vault;

namespace MultiSessionManager.Tests;

public sealed class AgyPluginTests : TempDirTest
{
    private string PluginDir => Path.Combine(Dir, "plugins", AgyPlugin.FolderName);

    [Fact]
    public void Install_writes_hooks_without_PreToolUse_and_the_vault_server()
    {
        var plugin = new AgyPlugin(PluginDir);
        Assert.False(plugin.IsInstalled);
        plugin.Install(@"C:\apps\MultiSessionManager.exe");
        Assert.True(plugin.IsInstalled);

        using var hooks = JsonDocument.Parse(File.ReadAllText(Path.Combine(PluginDir, "hooks.json")));
        var spec = hooks.RootElement.GetProperty(AgyPlugin.FolderName);
        Assert.Equal(["SessionStart", "PreInvocation", "PostToolUse", "Stop"], spec.EnumerateObject().Select(p => p.Name));
        // decision 없는 답을 agy 가 "allow" 로 읽어 권한 확인을 건너뛸 수 있다.
        Assert.False(spec.TryGetProperty("PreToolUse", out _));
        Assert.Equal("*", spec.GetProperty("PostToolUse")[0].GetProperty("matcher").GetString());
        var command = spec.GetProperty("Stop")[0].GetProperty("command").GetString()!;
        Assert.Contains("%MSM_AGY_HOOK_URL%", command);
        Assert.Contains("echo {}", command);

        using var mcp = JsonDocument.Parse(File.ReadAllText(Path.Combine(PluginDir, "mcp_config.json")));
        var server = mcp.RootElement.GetProperty("mcpServers").GetProperty(VaultMcpServer.ServerName);
        Assert.Equal(@"C:\apps\MultiSessionManager.exe", server.GetProperty("command").GetString());
        Assert.Equal([VaultOptions.EnvFlag], server.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public void Install_without_executable_drops_the_vault_server_and_uninstall_removes_only_its_folder()
    {
        var sibling = Path.Combine(Dir, "plugins", "someone-else");
        Directory.CreateDirectory(sibling);
        var plugin = new AgyPlugin(PluginDir);
        plugin.Install(@"C:\apps\MultiSessionManager.exe");
        plugin.Install(null);
        Assert.False(File.Exists(Path.Combine(PluginDir, "mcp_config.json")));
        Assert.True(File.Exists(Path.Combine(PluginDir, "hooks.json")));

        plugin.Uninstall();
        Assert.False(Directory.Exists(PluginDir));
        Assert.True(Directory.Exists(sibling));
        plugin.Uninstall(); // 두 번 지워도 된다
    }

    [Fact]
    public void Default_folder_is_agys_global_plugin_folder()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config", "plugins", "multi-session-manager");
        Assert.Equal(expected, AgyPlugin.DefaultDirectory());
    }

    [Fact]
    public void Agy_launch_carries_the_hook_url_and_vault_values_in_its_environment()
    {
        using var hooks = new HookServer();
        var vaultDir = Path.Combine(Dir, "vault");
        Directory.CreateDirectory(vaultDir);
        var agy = new AgyAdapter(@"C:\tools\agy.exe", Path.Combine(Dir, "conv"), () => new Dictionary<string, string>())
        {
            Hooks = hooks,
            Vault = s => new VaultOptions(vaultDir, VaultMode.ReadOnly, SessionId: s.Id),
        };
        var record = new SessionRecord { Agent = "agy", WorkingDirectory = Dir };
        agy.Initialize(record);
        var env = agy.Prepare(record, 80, 24).StartInfo.Environment!;

        Assert.Equal(hooks.UrlFor(record.Id), env[AgyPlugin.HookUrlVariable]);
        var options = VaultOptions.FromEnvironment(env[VaultOptions.EnvVariable]);
        Assert.NotNull(options);
        Assert.Equal(vaultDir, options!.Root);
        Assert.Equal(VaultMode.ReadOnly, options.Mode);
        Assert.Equal(record.Id, options.SessionId);
    }

    [Fact]
    public void Vault_env_values_that_are_missing_or_broken_mean_no_vault()
    {
        Assert.Null(VaultOptions.FromEnvironment(null));
        Assert.Null(VaultOptions.FromEnvironment("not json"));
        Assert.Null(VaultOptions.FromEnvironment("""["--vault-mcp","--vault","D:\\v","--mode","off"]"""));
    }

    [Fact]
    public void Idle_vault_server_answers_without_tools()
    {
        var input = new StringReader(string.Join("\n",
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            "{broken",
            """{"jsonrpc":"2.0","id":3,"method":"ping"}""") + "\n");
        var output = new StringWriter();
        VaultMcpServer.RunIdle(input, output);
        var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(3, replies.Count);
        Assert.Equal("2025-03-26", replies[0].GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal(0, replies[1].GetProperty("result").GetProperty("tools").GetArrayLength());
        Assert.Equal(3, replies[2].GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData("PreInvocation", AgentActivity.Working)]
    [InlineData("PostToolUse", AgentActivity.Working)]
    [InlineData("Stop", AgentActivity.Waiting)]
    public void Agy_events_map_to_activity(string hookEvent, AgentActivity expected) =>
        Assert.Equal(expected, HookServer.Map(hookEvent, null));

    [Fact]
    public void Agy_session_start_carries_no_activity() => Assert.Null(HookServer.Map("SessionStart", null));

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    [Fact]
    public async Task Camel_case_post_reports_conversation_and_gets_json_back()
    {
        using var server = new HookServer();
        var conversation = Guid.NewGuid().ToString();
        var reported = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = new TaskCompletionSource<(string, AgentActivity)>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ConversationReported += (s, c) => reported.TrySetResult((s, c));
        server.Received += (s, a) => activity.TrySetResult((s, a));

        using var response = await Http.PostAsync(server.UrlFor("s1"),
            new StringContent($$"""{"conversationId":"{{conversation}}","hookEventName":"PreInvocation","invocationNum":0}""", Encoding.UTF8, "application/json"));
        Assert.Equal("{}", await response.Content.ReadAsStringAsync());
        Assert.Equal(("s1", conversation), await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(("s1", AgentActivity.Working), await activity.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Claude 쪽 답은 예전처럼 빈 본문이다.
        using var claude = await Http.PostAsync(server.UrlFor("s2"), new StringContent("""{"hook_event_name":"Stop"}""", Encoding.UTF8, "application/json"));
        Assert.Equal("", await claude.Content.ReadAsStringAsync());
    }

    /// <summary>agy 가 하는 그대로 cmd /c 로 Hook 명령을 돌려, 표준 입력의 JSON 이 앱에 닿고 표준 출력이 JSON 인지 본다.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hook_command_runs_through_cmd_and_curl(bool insideApp)
    {
        using var server = new HookServer();
        var conversation = Guid.NewGuid().ToString();
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ConversationReported += (_, c) => reported.TrySetResult(c);

        var start = new ProcessStartInfo("cmd.exe") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add(AgyPlugin.HookCommand);
        start.Environment.Remove(AgyPlugin.HookUrlVariable);
        if (insideApp) start.Environment[AgyPlugin.HookUrlVariable] = server.UrlFor("s1");
        using var process = Process.Start(start)!;
        try
        {
            await process.StandardInput.WriteAsync($$"""{"conversationId":"{{conversation}}","hookEventName":"SessionStart","cwd":"D:\\사업\\폴더"}""");
            process.StandardInput.Close();
        }
        catch (IOException) when (!insideApp)
        {
            // 앱 밖이면 명령이 입력을 읽지 않고 {} 만 찍고 끝나, 쓰는 사이 파이프가 닫힐 수 있다.
        }
        var stdout = await process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(15000));

        Assert.Equal("{}", stdout.Trim());
        if (insideApp) Assert.Equal(conversation, await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        else Assert.False(reported.Task.IsCompleted);
    }

    [Fact]
    public void Reported_conversation_binds_only_an_unbound_session_and_never_a_taken_id()
    {
        var conv = Path.Combine(Dir, "conv");
        using var manager = new SessionManager(new SessionStore(Path.Combine(Dir, "s.json")),
            new AgentRouter([new AgyAdapter(@"C:\tools\agy.exe", conv, () => new Dictionary<string, string>())]));
        var a = manager.Create(Dir, "a", "agy");
        var b = manager.Create(Dir, "b", "agy");
        var id = Guid.NewGuid().ToString();

        Assert.True(manager.BindReported(a, id));
        Assert.Equal(id, a.Record.AgentSessionId);
        Assert.False(manager.BindReported(b, id), "다른 세션이 가진 ID");
        Assert.False(manager.BindReported(a, Guid.NewGuid().ToString()), "이미 묶은 세션");
        Assert.Equal(id, a.Record.AgentSessionId);
        Assert.Equal(id, new SessionStore(Path.Combine(Dir, "s.json")).Load().Sessions[0].AgentSessionId);
    }
}
