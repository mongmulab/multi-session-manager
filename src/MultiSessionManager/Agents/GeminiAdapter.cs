using MultiSessionManager.Sessions;

namespace MultiSessionManager.Agents;

/// <summary>
/// Gemini CLI 어댑터. Claude 와 같은 방식이다: 처음에는 <c>--session-id &lt;UUID&gt;</c> 로 ID 를 정해 주고,
/// 기록이 생긴 뒤에는 <c>--resume &lt;UUID&gt;</c> 로 이어 간다.
/// 기록은 <c>~/.gemini/tmp/&lt;프로젝트&gt;/chats/session-…-&lt;ID 앞 8자&gt;.json(l)</c> 에 남는다.
/// </summary>
public sealed class GeminiAdapter : IAgentAdapter
{
    private readonly string _executable;
    private readonly string _tempDirectory;
    private readonly Func<Dictionary<string, string>> _baseEnvironment;

    public string Kind => "gemini";

    public GeminiAdapter(string executable, string? tempDirectory = null, Func<Dictionary<string, string>>? baseEnvironment = null)
    {
        _executable = executable;
        _tempDirectory = tempDirectory ?? DefaultTempDirectory();
        _baseEnvironment = baseEnvironment ?? Pty.EnvironmentBlock.FromCurrentProcess;
    }

    public static string DefaultTempDirectory()
    {
        var home = Environment.GetEnvironmentVariable("GEMINI_CLI_HOME");
        if (string.IsNullOrEmpty(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".gemini", "tmp");
    }

    public static GeminiAdapter? TryCreate(string? configuredPath = null) =>
        AgentProcess.Locate("gemini", configuredPath) is { } path ? new GeminiAdapter(path) : null;

    public bool HasConversation(SessionRecord session) =>
        GeminiSessionLocator.Find(_tempDirectory, session.AgentSessionId) is not null;

    internal static IReadOnlyList<string> BuildArguments(SessionRecord session, bool resumes) =>
        resumes ? ["--resume", session.AgentSessionId] : ["--session-id", session.AgentSessionId];

    public AgentLaunch Prepare(SessionRecord session, int columns, int rows)
    {
        var resumes = HasConversation(session);
        var env = AgentProcess.Environment(_baseEnvironment);
        return new AgentLaunch(AgentProcess.StartInfo(_executable, BuildArguments(session, resumes), session.WorkingDirectory, env, columns, rows), resumes);
    }
}

public static class GeminiSessionLocator
{
    // 파일 이름에는 ID 앞 8자만 있다. 같은 8자가 겹칠 수 있어 안의 sessionId 까지 본다. 앞부분만 읽는다.
    private const int HeadBytes = 64 * 1024;

    public static string? Find(string tempDirectory, string sessionId)
    {
        if (!Guid.TryParse(sessionId, out _) || !Directory.Exists(tempDirectory)) return null;
        var shortId = sessionId[..8];
        try
        {
            foreach (var project in Directory.EnumerateDirectories(tempDirectory))
            {
                var chats = Path.Combine(project, "chats");
                if (!Directory.Exists(chats)) continue;
                foreach (var file in Directory.EnumerateFiles(chats, "session-*-" + shortId + ".json*"))
                {
                    if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (Head(file).Contains(sessionId, StringComparison.OrdinalIgnoreCase))
                        return file;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static string Head(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[Math.Min(HeadBytes, stream.Length)];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
