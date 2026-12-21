using System.Diagnostics;
using System.Text.Json.Nodes;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;
using MultiSessionManager.Vault;

namespace MultiSessionManager.Tests;

public sealed class VaultStoreTests : TempDirTest
{
    private string Vault => Path.Combine(Dir, "vault");
    private string Backups => Path.Combine(Dir, "backups");
    private string Audit => Path.Combine(Dir, "audit.log");

    public VaultStoreTests()
    {
        Directory.CreateDirectory(Path.Combine(Vault, "Projects"));
        Directory.CreateDirectory(Path.Combine(Vault, ".obsidian"));
        Directory.CreateDirectory(Path.Combine(Vault, ".git"));
        File.WriteAllText(Path.Combine(Vault, "Projects", "plan.md"), "# Plan\nship the vault bridge\n");
        File.WriteAllText(Path.Combine(Vault, "Projects", "결제.md"), "# 결제\n카드 승인 흐름\n");
        File.WriteAllText(Path.Combine(Vault, ".obsidian", "app.json"), "{\"secret\":\"vault bridge\"}");
        File.WriteAllText(Path.Combine(Vault, ".git", "config"), "vault bridge");
    }

    private VaultStore Store(VaultMode mode, bool snapshot = false) =>
        new(new VaultOptions(Vault, mode, "AI-Inbox", snapshot, "s1", Audit, Backups));

    [Fact]
    public void Read_list_and_search_skip_protected_folders()
    {
        var store = Store(VaultMode.ReadOnly);
        Assert.Contains("ship the vault bridge", store.Read("Projects/plan.md"));
        Assert.Contains("ship", store.Read(@"Projects\plan.md"));
        Assert.Equal(["Projects/"], store.List(""));
        Assert.Equal(["Projects/plan.md", "Projects/결제.md"], store.List("Projects"));

        var hits = store.Search("vault bridge", 20);
        Assert.Equal(["Projects/plan.md"], hits.Select(h => h.Path));
        Assert.Equal("ship the vault bridge", hits[0].Snippet);
        Assert.Equal(["Projects/결제.md"], store.Search("승인", 20).Select(h => h.Path));
        // 파일 이름으로도 찾는다.
        Assert.Equal(["Projects/plan.md"], store.Search("plan", 20).Select(h => h.Path));
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData(@"..\outside.md")]
    [InlineData("Projects/../../outside.md")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("C:outside.md")]
    [InlineData(".obsidian/app.json")]
    [InlineData(".git/config")]
    [InlineData(".trash/x.md")]
    [InlineData("")]
    public void Paths_outside_or_protected_are_refused(string path)
    {
        var store = Store(VaultMode.ReadWrite);
        Assert.Throws<VaultException>(() => store.Read(path));
        Assert.Throws<VaultException>(() => store.Write(path.Length == 0 ? "" : path, "x", VaultStore.WriteKind.Overwrite));
    }

    [Fact]
    public void Junction_inside_the_vault_is_not_followed()
    {
        var outside = Path.Combine(Dir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.md"), "secret");
        var link = Path.Combine(Vault, "linked");
        var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        mk.WaitForExit(10000);
        Assert.True(Directory.Exists(link), "정션을 만들지 못했습니다");

        var store = Store(VaultMode.ReadWrite);
        Assert.Throws<VaultException>(() => store.Read("linked/secret.md"));
        Assert.Throws<VaultException>(() => store.Write("linked/new.md", "x", VaultStore.WriteKind.Create));
        Assert.DoesNotContain("linked/", store.List(""));
        Assert.Empty(store.Search("secret", 20));
        Assert.False(File.Exists(Path.Combine(outside, "new.md")));
        Directory.Delete(link); // 정션만 지운다(안의 파일은 그대로)
    }

    [Fact]
    public void Read_only_refuses_every_write()
    {
        var ex = Assert.Throws<VaultException>(() => Store(VaultMode.ReadOnly).Write("AI-Inbox/a.md", "x", VaultStore.WriteKind.Create));
        Assert.Contains("read-only", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(Vault, "AI-Inbox")));
        Assert.False(File.Exists(Audit));
    }

    [Fact]
    public void Inbox_mode_writes_only_under_the_inbox()
    {
        var store = Store(VaultMode.Inbox);
        Assert.Throws<VaultException>(() => store.Write("Projects/plan.md", "gone", VaultStore.WriteKind.Overwrite));
        Assert.Throws<VaultException>(() => store.Write("AI-Inboxer/a.md", "x", VaultStore.WriteKind.Create));
        Assert.Contains("ship", File.ReadAllText(Path.Combine(Vault, "Projects", "plan.md")));

        Assert.StartsWith("Created", store.Write("AI-Inbox/오늘 메모.md", "첫 줄", VaultStore.WriteKind.Create));
        Assert.StartsWith("Appended", store.Write("ai-inbox/오늘 메모.md", "둘째 줄", VaultStore.WriteKind.Append));
        Assert.Equal("첫 줄\n둘째 줄", File.ReadAllText(Path.Combine(Vault, "AI-Inbox", "오늘 메모.md")));
        Assert.Throws<VaultException>(() => store.Write("AI-Inbox/오늘 메모.md", "x", VaultStore.WriteKind.Create));
    }

    [Fact]
    public void Read_write_mode_backs_up_before_overwrite_and_audits()
    {
        var store = Store(VaultMode.ReadWrite);
        Assert.StartsWith("Replaced", store.Write("Projects/plan.md", "# New plan\n", VaultStore.WriteKind.Overwrite));
        Assert.Equal("# New plan\n", File.ReadAllText(Path.Combine(Vault, "Projects", "plan.md")));

        var backup = Directory.EnumerateFiles(Backups, "plan.md", SearchOption.AllDirectories).Single();
        Assert.Contains("ship the vault bridge", File.ReadAllText(backup));
        var audit = File.ReadAllLines(Audit);
        Assert.Single(audit);
        Assert.Contains("\ts1\treadwrite\toverwrite\t", audit[0]);
        Assert.Contains("Projects/plan.md", audit[0]);
        Assert.Contains(backup, audit[0]);
    }

    [Fact]
    public void Only_notes_are_written_and_size_is_capped()
    {
        var store = Store(VaultMode.ReadWrite);
        Assert.Throws<VaultException>(() => store.Write("Projects/run.ps1", "x", VaultStore.WriteKind.Create));
        Assert.Throws<VaultException>(() => store.Write("Projects/a.md", new string('x', VaultStore.MaxWriteBytes + 1), VaultStore.WriteKind.Create));
        Assert.Throws<VaultException>(() => VaultStore.ParseKind("delete"));
        Assert.Equal(VaultStore.WriteKind.Create, VaultStore.ParseKind(null));
    }

    [Fact]
    public void Missing_vault_folder_is_reported()
    {
        Assert.Throws<VaultException>(() => new VaultStore(new VaultOptions(Path.Combine(Dir, "nope"), VaultMode.ReadOnly)));
    }
}

public sealed class VaultGitTests : TempDirTest
{
    private static (int Code, string Out) Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return (p.ExitCode, o);
    }

    [Fact]
    public void Read_write_mode_commits_user_changes_first_then_the_ai_change()
    {
        var vault = Path.Combine(Dir, "vault");
        Directory.CreateDirectory(vault);
        Git(vault, "init", "-q");
        Git(vault, "config", "user.name", "t");
        Git(vault, "config", "user.email", "t@example.com");
        File.WriteAllText(Path.Combine(vault, "a.md"), "v1\n");
        Git(vault, "add", "-A");
        Git(vault, "commit", "-q", "-m", "init");
        File.WriteAllText(Path.Combine(vault, "a.md"), "v2 by user\n"); // 사용자가 커밋하지 않은 변경

        var store = new VaultStore(new VaultOptions(vault, VaultMode.ReadWrite, Snapshot: true, AuditFile: Path.Combine(Dir, "a.log"), BackupDirectory: Path.Combine(Dir, "b")));
        var result = store.Write("a.md", "v3 by ai\n", VaultStore.WriteKind.Overwrite);
        Assert.Contains("Committed", result);

        var log = Git(vault, "log", "--format=%s").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["msm(ai): overwrite a.md", "msm: snapshot before AI overwrite a.md", "init"], log);
        Assert.Equal("v2 by user\n", Git(vault, "show", "HEAD~1:a.md").Out);
        Assert.Equal("", Git(vault, "status", "--porcelain").Out);
    }

    [Fact]
    public void No_git_means_no_commit_but_the_write_succeeds()
    {
        var vault = Path.Combine(Dir, "plain");
        Directory.CreateDirectory(vault);
        var store = new VaultStore(new VaultOptions(vault, VaultMode.ReadWrite, Snapshot: true, AuditFile: Path.Combine(Dir, "a.log"), BackupDirectory: Path.Combine(Dir, "b")));
        Assert.Equal("Created x.md.", store.Write("x.md", "hi", VaultStore.WriteKind.Create));
    }
}

public sealed class VaultMcpServerTests : TempDirTest
{
    private VaultMcpServer Server(VaultMode mode)
    {
        var vault = Path.Combine(Dir, "vault");
        Directory.CreateDirectory(vault);
        File.WriteAllText(Path.Combine(vault, "note.md"), "hello vault\n");
        return new VaultMcpServer(new VaultStore(new VaultOptions(vault, mode, "AI-Inbox", false, null, Path.Combine(Dir, "a.log"), Path.Combine(Dir, "b"))));
    }

    private static JsonObject Call(VaultMcpServer server, string json) => server.Handle(json)!;

    [Fact]
    public void Initialize_echoes_a_known_protocol_and_explains_the_mode()
    {
        var r = Call(Server(VaultMode.Inbox), """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        Assert.Equal(1, r["id"]!.GetValue<int>());
        Assert.Equal("2025-03-26", r["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Contains("AI-Inbox", r["result"]!["instructions"]!.GetValue<string>());

        var unknown = Call(Server(VaultMode.ReadOnly), """{"jsonrpc":"2.0","id":"a","method":"initialize","params":{"protocolVersion":"1999-01-01"}}""");
        Assert.Equal("2025-06-18", unknown["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("a", unknown["id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(VaultMode.ReadOnly, false)]
    [InlineData(VaultMode.Inbox, true)]
    [InlineData(VaultMode.ReadWrite, true)]
    public void Write_tool_is_listed_only_when_writing_is_allowed(VaultMode mode, bool listed)
    {
        var r = Call(Server(mode), """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var names = r["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["search", "read", "list"], names.Take(3));
        Assert.Equal(listed, names.Contains("write"));
    }

    [Fact]
    public void Calls_return_text_and_refusals_are_tool_errors()
    {
        var server = Server(VaultMode.ReadOnly);
        var read = Call(server, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read","arguments":{"path":"note.md"}}}""");
        Assert.False(read["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("hello vault\n", read["result"]!["content"]![0]!["text"]!.GetValue<string>());

        var write = Call(server, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"write","arguments":{"path":"x.md","content":"x"}}}""");
        Assert.True(write["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("read-only", write["result"]!["content"]![0]!["text"]!.GetValue<string>());

        var escape = Call(server, """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"read","arguments":{"path":"../../Windows/win.ini"}}}""");
        Assert.True(escape["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public void Protocol_errors_and_notifications()
    {
        var server = Server(VaultMode.ReadOnly);
        Assert.Null(server.Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Equal(-32601, Call(server, """{"jsonrpc":"2.0","id":6,"method":"resources/list"}""")["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32700, Call(server, "{not json")["error"]!["code"]!.GetValue<int>());
        Assert.NotNull(Call(server, """{"jsonrpc":"2.0","id":7,"method":"ping"}""")["result"]);
    }

    [Fact]
    public void Run_answers_one_line_per_request()
    {
        var server = Server(VaultMode.ReadOnly);
        var input = new StringReader(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""" + "\n" +
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n\n" +
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"search","arguments":{"query":"hello"}}}""" + "\n");
        var output = new StringWriter();
        server.Run(input, output);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("note.md: hello vault", JsonNode.Parse(lines[1])!["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }
}

public sealed class VaultLaunchTests : TempDirTest
{
    [Fact]
    public void Options_round_trip_through_arguments()
    {
        var o = new VaultOptions(@"D:\My Vault", VaultMode.Inbox, "AI/받은함", false, "abc", @"C:\a.log", @"C:\b");
        var args = o.ToArguments();
        Assert.Equal(VaultOptions.Flag, args[0]);
        Assert.Equal(o, VaultOptions.Parse(args));
        Assert.Null(VaultOptions.Parse([VaultOptions.Flag, "--vault", @"D:\v", "--mode", "off"]));
        Assert.Null(VaultOptions.Parse([VaultOptions.Flag, "--mode", "readonly"]));
    }

    [Fact]
    public void Session_options_follow_settings_and_the_per_session_switch()
    {
        var settings = new AppSettings { VaultPath = Dir, VaultMode = "readwrite", VaultInbox = "/Inbox/", VaultSnapshot = false };
        var claude = new SessionRecord { Agent = "claude" };
        var o = VaultLaunch.ForSession(settings, claude)!;
        Assert.Equal(VaultMode.ReadWrite, o.Mode);
        Assert.Equal("Inbox", o.InboxFolder);
        Assert.False(o.Snapshot);
        Assert.Equal(claude.Id, o.SessionId);

        Assert.NotNull(VaultLaunch.ForSession(settings, new SessionRecord { Agent = "codex" }));
        Assert.NotNull(VaultLaunch.ForSession(settings, new SessionRecord { Agent = "agy" }));
        Assert.Null(VaultLaunch.ForSession(settings, new SessionRecord { Agent = "other" }));
        Assert.Null(VaultLaunch.ForSession(settings, new SessionRecord { Agent = "claude", VaultDisabled = true }));
        Assert.Null(VaultLaunch.ForSession(new AppSettings { VaultPath = Dir, VaultMode = "off" }, claude));
        Assert.Null(VaultLaunch.ForSession(new AppSettings { VaultPath = Path.Combine(Dir, "missing"), VaultMode = "readonly" }, claude));
    }

    [Fact]
    public void Claude_gets_a_per_session_mcp_config_and_read_only_blocks_the_write_tool()
    {
        var settings = new AppSettings { VaultPath = Dir, VaultMode = "readonly" };
        var adapter = new ClaudeAdapter(@"C:\tools\claude.exe", Dir, EmptyEnv)
        {
            HookSettingsDirectory = Dir,
            Vault = s => VaultLaunch.ForSession(settings, s),
            VaultExecutable = @"C:\apps\MultiSessionManager.exe",
        };
        var record = new SessionRecord { Agent = "claude", WorkingDirectory = Dir };
        var args = adapter.Prepare(record, 80, 24).StartInfo.Arguments.ToList();
        var i = args.IndexOf("--mcp-config");
        Assert.True(i >= 0, string.Join(" ", args));
        var json = JsonNode.Parse(File.ReadAllText(args[i + 1]))!;
        var server = json["mcpServers"]!["vault"]!;
        Assert.Equal(@"C:\apps\MultiSessionManager.exe", server["command"]!.GetValue<string>());
        var serverArgs = server["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        Assert.Equal(VaultMode.ReadOnly, VaultOptions.Parse(serverArgs)!.Mode);
        Assert.Equal("mcp__vault__write", args[args.IndexOf("--disallowedTools") + 1]);

        settings.VaultMode = "inbox";
        args = adapter.Prepare(record, 80, 24).StartInfo.Arguments.ToList();
        Assert.Contains("--mcp-config", args);
        Assert.DoesNotContain("--disallowedTools", args);

        settings.VaultMode = "off";
        Assert.DoesNotContain("--mcp-config", adapter.Prepare(record, 80, 24).StartInfo.Arguments);
    }

    [Fact]
    public void Codex_gets_config_overrides_before_the_subcommand()
    {
        var settings = new AppSettings { VaultPath = Dir, VaultMode = "inbox" };
        var adapter = new CodexAdapter(@"C:\tools\codex.exe", Path.Combine(Dir, "sessions"), EmptyEnv)
        {
            Vault = s => VaultLaunch.ForSession(settings, s),
            VaultExecutable = @"C:\apps\MultiSessionManager.exe",
        };
        var record = new SessionRecord { Agent = "codex", WorkingDirectory = Dir, AgentSessionId = "" };
        var args = adapter.Prepare(record, 80, 24).StartInfo.Arguments;
        var at = args.ToList().IndexOf(@"mcp_servers.vault.command='C:\apps\MultiSessionManager.exe'");
        Assert.True(at > 0, string.Join(" ", args));
        Assert.Equal("-c", args[at - 1]);
        Assert.StartsWith("mcp_servers.vault.args=['--vault-mcp', '--vault', '" + Dir + "', '--mode', 'inbox'", args[at + 2]);
    }

    [Theory]
    [InlineData(@"C:\apps\MultiSessionManager.exe", @"C:\apps\MultiSessionManager.exe")]
    [InlineData(@"C:\apps\msm.exe", @"C:\apps\msm.exe")]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", null)]
    [InlineData(null, null)]
    public void Server_executable(string? processPath, string? expected) => Assert.Equal(expected, VaultLaunch.ExecutableFrom(processPath));

    [Theory]
    [InlineData(@"C:\a b\c", @"'C:\a b\c'")]
    [InlineData(@"C:\it's", "\"C:\\\\it's\"")]
    [InlineData("a\"b'c", "\"a\\\"b'c\"")]
    public void Toml_strings(string value, string expected) => Assert.Equal(expected, VaultLaunch.Toml(value));
}
