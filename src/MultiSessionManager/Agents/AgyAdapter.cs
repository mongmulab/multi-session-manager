using System.Text;
using System.Text.RegularExpressions;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Agents;

/// <summary>
/// Antigravity CLI(<c>agy</c>) 어댑터. 0.9 부터 Gemini CLI 연결을 대신한다.
/// agy 는 새 대화의 ID 를 미리 받지 않는다. Codex 처럼 그냥 띄운 뒤, agy 가 남긴 대화 파일
/// (<c>~/.gemini/antigravity-cli/conversations/&lt;ID&gt;.db</c>)에서 띄운 뒤에 생기고 같은 폴더에서 시작한 것을 찾아 묶는다.
/// 묶은 뒤에는 <c>agy --conversation &lt;ID&gt;</c> 로 이어 간다.
/// </summary>
public sealed class AgyAdapter : IAgentAdapter
{
    private readonly string _executable;

    /// <summary>찾은 agy 실행 파일. 사용량(<c>agy usage</c>)을 물을 때 쓴다.</summary>
    public string Executable => _executable;
    private readonly string _conversationsDirectory;
    private readonly Func<Dictionary<string, string>> _baseEnvironment;

    public string Kind => "agy";

    /// <summary>
    /// 상태 알림을 받을 곳. 있으면 띄울 때 Hook 주소를 환경 변수로 넘긴다.
    /// 알림은 <see cref="AgyPlugin"/> 이 깔려 있어야 온다(앱 설정에서 켠다).
    /// </summary>
    public HookServer? Hooks { get; set; }

    /// <summary>세션마다 vault 를 붙일지 정한다. 값은 환경 변수로 넘기고, 플러그인의 vault 서버가 읽는다.</summary>
    public Func<SessionRecord, Vault.VaultOptions?>? Vault { get; set; }

    /// <summary>세션마다 리뷰 맡기기 MCP 도구를 붙일지 정한다. 앱 수신기 주소를 돌려주면 붙이고, null 이면 붙이지 않는다.</summary>
    public Func<SessionRecord, string?>? ReviewUrl { get; set; }

    public AgyAdapter(string executable, string? conversationsDirectory = null, Func<Dictionary<string, string>>? baseEnvironment = null)
    {
        _executable = executable;
        _conversationsDirectory = conversationsDirectory ?? DefaultConversationsDirectory();
        _baseEnvironment = baseEnvironment ?? Pty.EnvironmentBlock.FromCurrentProcess;
    }

    public static string DefaultConversationsDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "conversations");

    /// <summary>PATH 에 없으면 설치 기본 위치(<c>%LOCALAPPDATA%\agy\bin\agy.exe</c>)도 본다.</summary>
    public static string? Locate(string? configuredPath = null)
    {
        if (AgentProcess.Locate("agy", configuredPath) is { } found) return found;
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    public static AgyAdapter? TryCreate(string? configuredPath = null) =>
        Locate(configuredPath) is { } path ? new AgyAdapter(path) : null;

    public void Initialize(SessionRecord session) => session.AgentSessionId = "";

    public bool NeedsBinding(SessionRecord session) => string.IsNullOrEmpty(session.AgentSessionId);

    public bool Bind(SessionRecord session, IReadOnlySet<string> claimed)
    {
        if (!NeedsBinding(session) || session.LastStartedAt is not { } since) return false;
        var id = AgyConversationLocator.FindNew(_conversationsDirectory, session.WorkingDirectory, since, claimed);
        if (id is null) return false;
        session.AgentSessionId = id;
        return true;
    }

    public bool CanListConversations => true;

    /// <summary>제목은 agy 에 물어서 붙인다. agy 가 답하는 데 몇 초 걸려서, 파일을 훑는 동안 같이 묻는다.</summary>
    public IReadOnlyList<PastConversation> ListConversations(string workingDirectory)
    {
        var asking = Task.Run(() => PastConversations.AgyTitles(_executable, TimeSpan.FromSeconds(20)));
        var found = PastConversations.Agy(_conversationsDirectory, workingDirectory, new Dictionary<string, string>());
        if (found.Count == 0) return found;
        var titles = asking.GetAwaiter().GetResult();
        return found.Select(c => titles.TryGetValue(c.Id, out var t) ? c with { Title = PastConversations.Shorten(t) } : c).ToList();
    }

    public bool HasConversation(SessionRecord session) =>
        !NeedsBinding(session) && AgyConversationLocator.Find(_conversationsDirectory, session.AgentSessionId) is not null;

    internal static IReadOnlyList<string> BuildArguments(SessionRecord session, bool resumes) =>
        resumes ? ["--conversation", session.AgentSessionId] : [];

    public AgentLaunch Prepare(SessionRecord session, int columns, int rows)
    {
        var resumes = HasConversation(session);
        if (!resumes && !NeedsBinding(session))
            session.AgentSessionId = "";
        var env = AgentProcess.Environment(_baseEnvironment);
        if (Hooks is not null) env[AgyPlugin.HookUrlVariable] = Hooks.UrlFor(session.Id);
        if (ReviewUrl?.Invoke(session) is { } reviewUrl) env[global::MultiSessionManager.Delegation.DelegateMcpServer.UrlVariable] = reviewUrl;
        if (Vault?.Invoke(session) is { } vault) env[global::MultiSessionManager.Vault.VaultOptions.EnvVariable] = vault.ToEnvironment();
        var args = BuildArguments(session, resumes).ToList();
        // agy 는 값을 붙여 써야 한다(-p 와 같다). 떨어뜨리면 다음 인자를 값으로 먹는다.
        if (session.TakeInitialPrompt() is { } prompt) args.Add("--prompt-interactive=" + prompt);
        return new AgentLaunch(AgentProcess.StartInfo(_executable, args, session.WorkingDirectory, env, columns, rows), resumes);
    }
}

/// <summary>
/// agy 대화 파일 찾기. 파일은 SQLite 이고 메타데이터(protobuf) 안에 작업 폴더가 <c>file:///…</c> URI 로 들어 있다.
/// 형식을 해석하지 않고 바이트에서 URI 만 골라낸다(새 대화는 아직 -wal 쪽에 있을 수 있어 둘 다 본다).
/// </summary>
public static partial class AgyConversationLocator
{
    internal static readonly TimeSpan Slack = TimeSpan.FromSeconds(30);

    /// <summary>한 파일에서 읽는 최대 크기. 메타데이터는 대화 초반에 쓰인다.</summary>
    private const int MaxBytes = 8 * 1024 * 1024;

    [GeneratedRegex(@"file:///[A-Za-z0-9%:/._~!$&'()*+,;=@-]+")]
    private static partial Regex UriPattern();

    public static string? Find(string directory, string id)
    {
        if (!Guid.TryParse(id, out _)) return null;
        var file = Path.Combine(directory, id + ".db");
        return File.Exists(file) ? file : null;
    }

    /// <summary><paramref name="since"/> 뒤에 생기고 <paramref name="workingDirectory"/> 를 작업 폴더로 가진, 다른 세션이 갖지 않은 가장 이른 대화.</summary>
    public static string? FindNew(string directory, string workingDirectory, DateTimeOffset since, IReadOnlySet<string> claimed)
    {
        if (!Directory.Exists(directory)) return null;
        var from = (since - Slack).UtcDateTime;
        (string Id, DateTime Created)? best = null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.db"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (!Guid.TryParse(id, out _) || claimed.Contains(id)) continue;
                var created = File.GetCreationTimeUtc(file);
                if (created < from) continue;
                if (!Workspaces(file).Any(w => CodexSessionLocator.SamePath(w, workingDirectory))) continue;
                if (best is null || created < best.Value.Created) best = (id, created);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return best?.Id;
    }

    /// <summary>대화 파일(과 -wal)에 적힌 작업 폴더들.</summary>
    public static IReadOnlyList<string> Workspaces(string dbFile)
    {
        var found = new List<string>();
        foreach (var file in new[] { dbFile, dbFile + "-wal" })
            foreach (var path in PathsIn(ReadBytes(file)))
                if (!found.Contains(path, StringComparer.OrdinalIgnoreCase)) found.Add(path);
        return found;
    }

    internal static IEnumerable<string> PathsIn(byte[] bytes)
    {
        if (bytes.Length == 0) yield break;
        // URI 는 ASCII 라 Latin1 로 바이트를 그대로 글자로 옮겨 찾는다.
        var text = Encoding.Latin1.GetString(bytes);
        foreach (Match m in UriPattern().Matches(text))
        {
            string? path = null;
            try
            {
                var uri = new Uri(m.Value.TrimEnd('/', '.', ','));
                if (uri.IsFile && Path.IsPathFullyQualified(uri.LocalPath)) path = uri.LocalPath;
            }
            catch (UriFormatException) { }
            if (path is not null) yield return path;
        }
    }

    private static byte[] ReadBytes(string file)
    {
        try
        {
            if (!File.Exists(file)) return [];
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[Math.Min(stream.Length, MaxBytes)];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return read == buffer.Length ? buffer : buffer[..read];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
