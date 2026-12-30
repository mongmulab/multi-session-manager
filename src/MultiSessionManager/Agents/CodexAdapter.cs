using System.Text.Json;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Agents;

/// <summary>
/// Codex CLI 어댑터.
/// Codex 는 새 대화의 ID 를 미리 받지 않는다. 그래서 처음에는 그냥 띄우고, Codex 가 남긴 기록 파일
/// (<c>~/.codex/sessions/YYYY/MM/DD/rollout-…-&lt;ID&gt;.jsonl</c>)에서 같은 폴더·띄운 뒤에 생긴 것을 찾아 ID 를 묶는다.
/// 묶은 뒤에는 <c>codex resume &lt;ID&gt;</c> 로 이어 간다.
/// </summary>
public sealed class CodexAdapter : IAgentAdapter
{
    private readonly string _executable;
    private readonly string _sessionsDirectory;
    private readonly Func<Dictionary<string, string>> _baseEnvironment;

    public string Kind => "codex";

    /// <summary>모든 실행 앞에 붙이는 인자(예: <c>-c key=value</c>). 시험에서 업데이트 확인을 끄는 데 쓴다.</summary>
    public IReadOnlyList<string> ExtraArguments { get; init; } = [];

    /// <summary>세션마다 vault 를 붙일지 정한다. null 을 돌려주면 붙이지 않는다.</summary>
    public Func<SessionRecord, Vault.VaultOptions?>? Vault { get; set; }

    /// <summary>세션마다 리뷰 맡기기 MCP 도구를 붙일지 정한다. 앱 수신기 주소를 돌려주면 붙이고, null 이면 붙이지 않는다.</summary>
    public Func<SessionRecord, string?>? ReviewUrl { get; set; }

    /// <summary>vault MCP 서버로 띄울 실행 파일(이 앱).</summary>
    public string? VaultExecutable { get; set; } = global::MultiSessionManager.Vault.VaultLaunch.AppExecutable;

    public CodexAdapter(string executable, string? sessionsDirectory = null, Func<Dictionary<string, string>>? baseEnvironment = null)
    {
        _executable = executable;
        _sessionsDirectory = sessionsDirectory ?? DefaultSessionsDirectory();
        _baseEnvironment = baseEnvironment ?? Pty.EnvironmentBlock.FromCurrentProcess;
    }

    public static string DefaultSessionsDirectory()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrEmpty(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return Path.Combine(home, "sessions");
    }

    public static CodexAdapter? TryCreate(string? configuredPath = null) =>
        AgentProcess.Locate("codex", configuredPath) is { } path ? new CodexAdapter(path) : null;

    public void Initialize(SessionRecord session) => session.AgentSessionId = "";

    public bool NeedsBinding(SessionRecord session) => string.IsNullOrEmpty(session.AgentSessionId);

    public bool Bind(SessionRecord session, IReadOnlySet<string> claimed)
    {
        if (!NeedsBinding(session) || session.LastStartedAt is not { } since) return false;
        var id = CodexSessionLocator.FindNew(_sessionsDirectory, session.WorkingDirectory, since, claimed);
        if (id is null) return false;
        session.AgentSessionId = id;
        return true;
    }

    public bool ReportsByTerminalNotifications(SessionRecord session) => true;

    public bool CanListConversations => true;

    public IReadOnlyList<PastConversation> ListConversations(string workingDirectory) =>
        PastConversations.Codex(_sessionsDirectory, workingDirectory);

    public bool HasConversation(SessionRecord session) =>
        !NeedsBinding(session) && CodexSessionLocator.Find(_sessionsDirectory, session.AgentSessionId) is not null;

    public Usage.TaskTokens? Tokens(SessionRecord session, DateTimeOffset from, DateTimeOffset to) =>
        !NeedsBinding(session) && CodexSessionLocator.Find(_sessionsDirectory, session.AgentSessionId) is { } path ? Usage.TaskUsage.Codex(path, from, to) : null;

    internal static IReadOnlyList<string> BuildArguments(SessionRecord session, bool resumes) =>
        resumes ? ["resume", session.AgentSessionId] : [];

    public AgentLaunch Prepare(SessionRecord session, int columns, int rows)
    {
        var resumes = HasConversation(session);
        // 묶어 둔 기록이 지워졌으면 새로 시작하고, 새 기록을 다시 묶을 수 있게 비운다.
        if (!resumes && !NeedsBinding(session))
            session.AgentSessionId = "";
        var env = AgentProcess.Environment(_baseEnvironment);
        var args = ExtraArguments.ToList();
        args.AddRange(CodexNotifications.Arguments);
        if (Vault?.Invoke(session) is { } vault && VaultExecutable is { } exe)
            args.AddRange(global::MultiSessionManager.Vault.VaultLaunch.CodexArguments(exe, vault));
        if (ReviewUrl?.Invoke(session) is { } reviewUrl && VaultExecutable is { } app)
            args.AddRange(global::MultiSessionManager.Delegation.ReviewLaunch.CodexArguments(app, reviewUrl));
        args.AddRange(BuildArguments(session, resumes));
        if (session.TakeInitialPrompt() is { } prompt) args.Add(prompt);
        return new AgentLaunch(AgentProcess.StartInfo(_executable, args, session.WorkingDirectory, env, columns, rows), resumes);
    }
}

/// <summary>Codex 기록 파일 찾기. 파일 첫 줄(session_meta)에 ID · 작업 폴더 · 시작 시각이 있다.</summary>
public static class CodexSessionLocator
{
    /// <summary>띄운 시각과 기록 시각이 이만큼 어긋나도 같은 실행으로 본다(시계·쓰기 지연).</summary>
    internal static readonly TimeSpan Slack = TimeSpan.FromSeconds(30);

    public sealed record Meta(string Id, string Cwd, DateTimeOffset Started, string Originator);

    public static string? Find(string sessionsDirectory, string id)
    {
        if (!Guid.TryParse(id, out _) || !Directory.Exists(sessionsDirectory)) return null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(sessionsDirectory, "rollout-*" + id + ".jsonl", SearchOption.AllDirectories))
                if (new FileInfo(file).Length > 0)
                    return file;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// <paramref name="since"/> 뒤에 <paramref name="workingDirectory"/> 에서 시작한 대화화면(exec 아님) 기록 중
    /// 다른 세션이 갖지 않은 가장 이른 것. 같은 폴더에서 Codex 를 거의 동시에 둘 띄우면 서로 바뀔 수 있다.
    /// </summary>
    public static string? FindNew(string sessionsDirectory, string workingDirectory, DateTimeOffset since, IReadOnlySet<string> claimed)
    {
        if (!Directory.Exists(sessionsDirectory)) return null;
        var from = since - Slack;
        Meta? best = null;
        foreach (var file in Candidates(sessionsDirectory, from))
        {
            if (ReadMeta(file) is not { } meta) continue;
            if (meta.Started < from || claimed.Contains(meta.Id)) continue;
            if (meta.Originator.Contains("exec", StringComparison.OrdinalIgnoreCase)) continue;
            if (!SamePath(meta.Cwd, workingDirectory)) continue;
            if (best is null || meta.Started < best.Started) best = meta;
        }
        return best?.Id;
    }

    // 날짜 폴더(YYYY/MM/DD)에서 기준일 하루 전부터만 본다. 시간대 차이로 하루가 밀릴 수 있다.
    private static IEnumerable<string> Candidates(string root, DateTimeOffset from)
    {
        var floor = from.UtcDateTime.Date.AddDays(-1);
        var files = new List<string>();
        try
        {
            foreach (var year in Directory.EnumerateDirectories(root))
            {
                if (!int.TryParse(Path.GetFileName(year), out var y) || y < floor.Year) continue;
                foreach (var month in Directory.EnumerateDirectories(year))
                {
                    if (!int.TryParse(Path.GetFileName(month), out var m) || m is < 1 or > 12) continue;
                    if (new DateTime(y, m, DateTime.DaysInMonth(y, m)) < floor) continue;
                    foreach (var day in Directory.EnumerateDirectories(month))
                    {
                        if (!int.TryParse(Path.GetFileName(day), out var d) || d < 1 || d > DateTime.DaysInMonth(y, m)) continue;
                        if (new DateTime(y, m, d) < floor) continue;
                        files.AddRange(Directory.EnumerateFiles(day, "rollout-*.jsonl"));
                    }
                }
            }
            // 날짜 폴더를 쓰지 않는 판에 대비해 맨 위의 파일도 본다.
            files.AddRange(Directory.EnumerateFiles(root, "rollout-*.jsonl"));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return files;
    }

    /// <summary>첫 줄을 읽는다. 새 판은 {type:"session_meta", payload:{…}}, 옛 판은 첫 줄 자체가 meta 다.</summary>
    public static Meta? ReadMeta(string file)
    {
        try
        {
            string? line;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
                line = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(line)) return null;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("type", out var type) && type.GetString() != "session_meta") return null;
                root = payload;
            }
            var id = Str(root, "id");
            var cwd = Str(root, "cwd");
            if (id is null || cwd is null || !Guid.TryParse(id, out _)) return null;
            if (!DateTimeOffset.TryParse(Str(root, "timestamp"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var started))
                return null;
            return new Meta(id, cwd, started, Str(root, "originator") ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Codex 는 작업 폴더를 \\?\D:\… 꼴(긴 경로 접두어)로 남기기도 한다(자체 DB 에서 확인). 떼고 비교한다.
    private static string Normalize(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        return Path.GetFullPath(path).TrimEnd('\\', '/');
    }
}
