using MultiSessionManager;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>임시 폴더 하나를 만들고 시험이 끝나면 지운다.</summary>
public abstract class TempDirTest : IDisposable
{
    protected readonly string Dir = Path.Combine(Path.GetTempPath(), "msm-agent-" + Guid.NewGuid().ToString("N"));

    protected TempDirTest() => Directory.CreateDirectory(Dir);

    public void Dispose()
    {
        try
        {
            // git 이 만든 객체 파일은 읽기 전용이라 그대로는 지워지지 않는다.
            foreach (var f in Directory.EnumerateFiles(Dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    protected static Dictionary<string, string> EmptyEnv() => new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CodexAdapterTests : TempDirTest
{
    private static readonly DateTimeOffset Started = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private string Sessions => Path.Combine(Dir, "sessions");

    /// <summary>Codex 가 남기는 것과 같은 모양의 기록 파일을 만든다.</summary>
    private string Rollout(string id, string cwd, DateTimeOffset at, string originator = "codex_cli_rs", bool legacy = false)
    {
        var day = Path.Combine(Sessions, at.UtcDateTime.ToString("yyyy"), at.UtcDateTime.ToString("MM"), at.UtcDateTime.ToString("dd"));
        Directory.CreateDirectory(day);
        var file = Path.Combine(day, $"rollout-{at.UtcDateTime:yyyy-MM-ddTHH-mm-ss}-{id}.jsonl");
        var meta = new { id, timestamp = at.UtcDateTime.ToString("O"), cwd, originator, cli_version = "0.174.0" };
        var line = legacy
            ? System.Text.Json.JsonSerializer.Serialize(meta)
            : System.Text.Json.JsonSerializer.Serialize(new { timestamp = at.UtcDateTime.ToString("O"), type = "session_meta", payload = meta });
        File.WriteAllText(file, line + "\n{\"type\":\"response_item\"}\n");
        return file;
    }

    private CodexAdapter Adapter() => new(@"C:\tools\codex.exe", Sessions, EmptyEnv);

    private static SessionRecord Record(string cwd = @"D:\work\api") =>
        new() { Agent = "codex", WorkingDirectory = cwd, Title = "api", LastStartedAt = Started };

    [Fact]
    public void New_session_has_no_id_until_bound()
    {
        var record = Record();
        Adapter().Initialize(record);
        Assert.Equal("", record.AgentSessionId);
        Assert.True(Adapter().NeedsBinding(record));
        Assert.False(Adapter().HasConversation(record));
    }

    [Fact]
    public void Fresh_start_has_no_resume_argument()
    {
        var record = Record();
        Adapter().Initialize(record);
        var launch = Adapter().Prepare(record, 80, 24);
        Assert.False(launch.Resumes);
        // 상태 알림 설정만 붙고 resume 은 없다.
        Assert.Equal(CodexNotifications.Arguments, launch.StartInfo.Arguments);
        Assert.Equal(@"D:\work\api", launch.StartInfo.WorkingDirectory);
        Assert.Equal("xterm-256color", launch.StartInfo.Environment["TERM"]);
    }

    [Fact]
    public void Binds_to_the_rollout_started_in_the_same_folder_after_launch()
    {
        var id = Guid.NewGuid().ToString();
        Rollout(id, @"D:\work\api", Started.AddSeconds(3));
        var record = Record();
        Adapter().Initialize(record);

        Assert.True(Adapter().Bind(record, new HashSet<string>()));
        Assert.Equal(id, record.AgentSessionId);
        Assert.False(Adapter().NeedsBinding(record));

        var launch = Adapter().Prepare(record, 80, 24);
        Assert.True(launch.Resumes);
        Assert.Equal([.. CodexNotifications.Arguments, "resume", id], launch.StartInfo.Arguments);
    }

    [Fact]
    public void Folder_match_ignores_case_and_trailing_slash()
    {
        var id = Guid.NewGuid().ToString();
        Rollout(id, @"d:\WORK\api\", Started.AddSeconds(1));
        var record = Record();
        Adapter().Initialize(record);
        Assert.True(Adapter().Bind(record, new HashSet<string>()));
        Assert.Equal(id, record.AgentSessionId);
    }

    [Fact]
    public void Long_path_prefix_is_ignored()
    {
        var id = Guid.NewGuid().ToString();
        Rollout(id, @"\\?\D:\work\api", Started.AddSeconds(1));
        var record = Record();
        Adapter().Initialize(record);
        Assert.True(Adapter().Bind(record, new HashSet<string>()));
        Assert.Equal(id, record.AgentSessionId);
    }

    [Fact]
    public void Skips_other_folders_older_runs_exec_runs_and_claimed_ids()
    {
        var claimed = Guid.NewGuid().ToString();
        Rollout(Guid.NewGuid().ToString(), @"D:\work\other", Started.AddSeconds(2));
        Rollout(Guid.NewGuid().ToString(), @"D:\work\api", Started.AddMinutes(-5));
        Rollout(Guid.NewGuid().ToString(), @"D:\work\api", Started.AddSeconds(2), originator: "codex_exec");
        Rollout(claimed, @"D:\work\api", Started.AddSeconds(2));
        var record = Record();
        Adapter().Initialize(record);

        Assert.False(Adapter().Bind(record, new HashSet<string> { claimed }));
        Assert.Equal("", record.AgentSessionId);
    }

    [Fact]
    public void Picks_the_earliest_when_several_match()
    {
        var first = Guid.NewGuid().ToString();
        Rollout(Guid.NewGuid().ToString(), @"D:\work\api", Started.AddMinutes(3));
        Rollout(first, @"D:\work\api", Started.AddSeconds(5));
        var record = Record();
        Adapter().Initialize(record);
        Adapter().Bind(record, new HashSet<string>());
        Assert.Equal(first, record.AgentSessionId);
    }

    [Fact]
    public void Reads_the_older_first_line_format()
    {
        var id = Guid.NewGuid().ToString();
        Rollout(id, @"D:\work\api", Started.AddSeconds(2), legacy: true);
        var record = Record();
        Adapter().Initialize(record);
        Assert.True(Adapter().Bind(record, new HashSet<string>()));
        Assert.Equal(id, record.AgentSessionId);
    }

    [Fact]
    public void Broken_or_empty_files_are_ignored()
    {
        var day = Path.Combine(Sessions, "2026", "12", "18");
        Directory.CreateDirectory(day);
        File.WriteAllText(Path.Combine(day, "rollout-x-" + Guid.NewGuid() + ".jsonl"), "{not json");
        File.WriteAllText(Path.Combine(day, "rollout-y-" + Guid.NewGuid() + ".jsonl"), "");
        var record = Record();
        Adapter().Initialize(record);
        Assert.False(Adapter().Bind(record, new HashSet<string>()));
    }

    [Fact]
    public void Missing_rollout_starts_fresh_and_can_bind_again()
    {
        var record = Record();
        record.AgentSessionId = Guid.NewGuid().ToString();
        var launch = Adapter().Prepare(record, 80, 24);
        Assert.False(launch.Resumes);
        Assert.Equal("", record.AgentSessionId);
        Assert.True(Adapter().NeedsBinding(record));
    }

    [Fact]
    public void Not_started_yet_means_nothing_to_bind()
    {
        Rollout(Guid.NewGuid().ToString(), @"D:\work\api", Started.AddSeconds(2));
        var record = Record();
        record.LastStartedAt = null;
        Adapter().Initialize(record);
        Assert.False(Adapter().Bind(record, new HashSet<string>()));
    }

    [Fact]
    public void Codex_home_environment_variable_moves_the_sessions_folder()
    {
        var before = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", Dir);
            Assert.Equal(Path.Combine(Dir, "sessions"), CodexAdapter.DefaultSessionsDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", before);
        }
    }
}

public sealed class GeminiAdapterTests : TempDirTest
{
    private GeminiAdapter Adapter() => new(@"C:\tools\gemini.cmd", Dir, EmptyEnv);

    private string Chat(string sessionId, string project = "abc123", bool jsonl = false)
    {
        var chats = Path.Combine(Dir, project, "chats");
        Directory.CreateDirectory(chats);
        var file = Path.Combine(chats, $"session-2026-12-18T10-00-{sessionId[..8]}.{(jsonl ? "jsonl" : "json")}");
        File.WriteAllText(file, jsonl
            ? $"{{\"sessionId\":\"{sessionId}\",\"projectHash\":\"{project}\"}}\n"
            : $"{{\n  \"sessionId\": \"{sessionId}\",\n  \"messages\": []\n}}");
        return file;
    }

    [Fact]
    public void Fresh_session_passes_its_id()
    {
        var record = new SessionRecord { Agent = "gemini", WorkingDirectory = @"D:\work\api" };
        var launch = Adapter().Prepare(record, 80, 24);
        Assert.False(launch.Resumes);
        // .cmd 는 cmd.exe 로 감싼다. 마지막 인자에 명령 전체가 들어 있다.
        Assert.EndsWith("cmd.exe", launch.StartInfo.ApplicationPath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--session-id " + record.AgentSessionId, launch.StartInfo.Arguments[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Existing_chat_resumes(bool jsonl)
    {
        var record = new SessionRecord { Agent = "gemini", WorkingDirectory = @"D:\work\api" };
        Chat(record.AgentSessionId, jsonl: jsonl);
        Assert.True(Adapter().HasConversation(record));
        Assert.Equal(["--resume", record.AgentSessionId], GeminiAdapter.BuildArguments(record, resumes: true));
        Assert.True(Adapter().Prepare(record, 80, 24).Resumes);
    }

    [Fact]
    public void Same_short_id_with_another_session_is_not_a_match()
    {
        var record = new SessionRecord { Agent = "gemini" };
        // 앞 8자만 같은 다른 대화
        var other = record.AgentSessionId[..8] + Guid.NewGuid().ToString()[8..];
        Chat(other);
        Assert.False(Adapter().HasConversation(record));
    }

    [Fact]
    public void Nothing_on_disk_is_no_conversation()
    {
        Assert.False(Adapter().HasConversation(new SessionRecord { Agent = "gemini" }));
        Assert.Null(GeminiSessionLocator.Find(Path.Combine(Dir, "missing"), Guid.NewGuid().ToString()));
        Assert.Null(GeminiSessionLocator.Find(Dir, "not-a-guid*"));
    }
}

public sealed class AgentRouterTests : TempDirTest
{
    private AgentRouter Router() => new([
        new ClaudeAdapter(@"C:\tools\claude.exe", Path.Combine(Dir, "claude"), EmptyEnv),
        new CodexAdapter(@"C:\tools\codex.exe", Path.Combine(Dir, "codex"), EmptyEnv),
    ]);

    [Fact]
    public void Routes_by_the_session_agent()
    {
        var router = Router();
        Assert.Equal(["claude", "codex"], router.Kinds);

        var claude = new SessionRecord { Agent = "claude", WorkingDirectory = Dir };
        router.Initialize(claude);
        Assert.Contains("--session-id", router.Prepare(claude, 80, 24).StartInfo.Arguments);

        var codex = new SessionRecord { Agent = "codex", WorkingDirectory = Dir };
        router.Initialize(codex);
        Assert.Equal("", codex.AgentSessionId);
        Assert.True(router.NeedsBinding(codex));
        Assert.DoesNotContain("resume", router.Prepare(codex, 80, 24).StartInfo.Arguments);
    }

    [Fact]
    public void Missing_cli_fails_with_its_name_but_queries_stay_safe()
    {
        var gemini = new SessionRecord { Agent = "gemini" };
        var ex = Assert.Throws<InvalidOperationException>(() => Router().Prepare(gemini, 80, 24));
        Assert.Contains("Gemini CLI", ex.Message);
        Assert.False(Router().HasConversation(gemini));
        Assert.False(Router().NeedsBinding(gemini));
        Assert.False(Router().Bind(gemini, new HashSet<string>()));
    }

    [Fact]
    public void Old_records_without_agent_are_claude()
    {
        var json = "{\"Sessions\":[{\"Id\":\"a\",\"Title\":\"t\",\"WorkingDirectory\":\"D:/w\",\"AgentSessionId\":\"" + Guid.NewGuid() + "\"}]}";
        var file = Path.Combine(Dir, "sessions.json");
        File.WriteAllText(file, json);
        var state = new SessionStore(file).Load();
        Assert.Equal("claude", state.Sessions[0].Agent);
    }

    [Fact]
    public void Manager_creates_codex_session_without_id_and_binds_it()
    {
        var codexDir = Path.Combine(Dir, "codex");
        var router = Router();
        using var manager = new SessionManager(new SessionStore(Path.Combine(Dir, "s.json")), router);
        var session = manager.Create(@"D:\work\api", agent: "codex");
        Assert.Equal("codex", session.Record.Agent);
        Assert.Equal("Codex", session.AgentLabel);
        Assert.Equal("", session.Record.AgentSessionId);

        session.Record.LastStartedAt = DateTimeOffset.Now;
        var id = Guid.NewGuid().ToString();
        // 날짜 폴더는 오늘(UTC) 기준으로 만든다.
        var day = Path.Combine(codexDir, DateTime.UtcNow.ToString("yyyy"), DateTime.UtcNow.ToString("MM"), DateTime.UtcNow.ToString("dd"));
        Directory.CreateDirectory(day);
        File.WriteAllText(Path.Combine(day, $"rollout-now-{id}.jsonl"),
            "{\"type\":\"session_meta\",\"payload\":{\"id\":\"" + id + "\",\"timestamp\":\"" + DateTime.UtcNow.ToString("O") +
            "\",\"cwd\":\"D:\\\\work\\\\api\",\"originator\":\"codex_cli_rs\"}}\n");

        manager.BindAllNow();
        Assert.Equal(id, session.Record.AgentSessionId);
        // 저장도 됐다.
        Assert.Equal(id, new SessionStore(Path.Combine(Dir, "s.json")).Load().Sessions[0].AgentSessionId);

        // 다른 세션이 가진 ID 는 다시 고르지 않는다.
        var second = manager.Create(@"D:\work\api", agent: "codex");
        second.Record.LastStartedAt = DateTimeOffset.Now.AddSeconds(-5);
        manager.BindAllNow();
        Assert.Equal("", second.Record.AgentSessionId);
    }

    [Fact]
    public void Settings_keep_a_path_per_cli()
    {
        var s = new AppSettings();
        s.SetPath("codex", @"C:\x\codex.exe");
        s.SetPath("gemini", @"C:\x\gemini.cmd");
        Assert.Equal(@"C:\x\codex.exe", s.PathFor("codex"));
        Assert.Equal(@"C:\x\gemini.cmd", s.PathFor("gemini"));
        Assert.Null(s.PathFor("claude"));
        Assert.Null(s.PathFor("other"));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.SetPath("other", "x"));

        var file = Path.Combine(Dir, "settings.json");
        s.LastAgent = "codex";
        s.Save(file);
        var loaded = AppSettings.Load(file);
        Assert.Equal(@"C:\x\codex.exe", loaded.CodexPath);
        Assert.Equal("codex", loaded.LastAgent);
    }
}
