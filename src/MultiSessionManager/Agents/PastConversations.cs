using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MultiSessionManager.Agents;

/// <summary>예전에 한 대화 하나. 고르면 이 ID 로 새 세션을 만들어 이어 연다.</summary>
/// <param name="Title">대화 제목. 없으면 첫 질문, 그것도 없으면 빈 글자.</param>
public sealed record PastConversation(string Id, string Title, DateTimeOffset Modified);

/// <summary>
/// CLI 가 남긴 기록에서 한 폴더의 지난 대화를 찾는다. 기록 형식은 CLI 판마다 바뀔 수 있어
/// 읽지 못하는 줄·파일은 건너뛰고, 대화 하나를 못 읽었다고 목록 전체를 버리지 않는다.
/// </summary>
public static partial class PastConversations
{
    /// <summary>한 번에 보여 줄 최대 개수. 오래된 것까지 다 읽으면 느려진다.</summary>
    public const int Limit = 100;

    /// <summary>제목으로 쓸 최대 글자 수.</summary>
    private const int TitleLength = 80;

    private const int HeadBytes = 512 * 1024;
    private const int TailBytes = 64 * 1024;

    // ---- Claude ---------------------------------------------------------------------------

    /// <summary>
    /// Claude Code 는 작업 폴더의 영숫자 아닌 글자를 모두 '-' 로 바꾼 이름의 폴더에 대화를 둔다.
    /// 한글 경로는 여럿이 같은 이름이 될 수 있어서, 파일 안의 cwd 로 한 번 더 거른다.
    /// </summary>
    internal static string ClaudeFolderName(string workingDirectory) =>
        NonAlnum().Replace(workingDirectory.TrimEnd('\\', '/'), "-");

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex NonAlnum();

    public static IReadOnlyList<PastConversation> Claude(string projectsDirectory, string workingDirectory)
    {
        if (!Directory.Exists(projectsDirectory)) return [];
        var name = ClaudeFolderName(workingDirectory);
        var files = new List<FileInfo>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(projectsDirectory))
                if (string.Equals(Path.GetFileName(dir), name, StringComparison.OrdinalIgnoreCase))
                    files.AddRange(new DirectoryInfo(dir).EnumerateFiles("*.jsonl"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var list = new List<PastConversation>();
        foreach (var file in files.Where(f => f.Length > 0).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            var id = Path.GetFileNameWithoutExtension(file.Name);
            if (!Guid.TryParse(id, out _)) continue;
            var info = ReadClaude(file.FullName);
            // 질문이 하나도 없는 파일은 이어 열 수 없다(--resume 이 실패한다).
            if (info is null || !info.Value.HasPrompt) continue;
            if (info.Value.Cwd is { } cwd && !CodexSessionLocator.SamePath(cwd, workingDirectory)) continue;
            list.Add(new PastConversation(id, info.Value.Title, file.LastWriteTime));
            if (list.Count >= Limit) break;
        }
        return list;
    }

    private static (string? Cwd, string Title, bool HasPrompt)? ReadClaude(string file)
    {
        string? cwd = null, prompt = null, aiTitle = null, customTitle = null;
        foreach (var line in Head(file).Concat(Tail(file)))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                cwd ??= Str(root, "cwd");
                switch (Str(root, "type"))
                {
                    case "custom-title":
                        customTitle = Str(root, "customTitle") ?? customTitle;
                        break;
                    case "ai-title":
                        aiTitle = Str(root, "aiTitle") ?? aiTitle;
                        break;
                    case "user" when prompt is null && !(root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True):
                        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                            prompt = PromptText(message);
                        break;
                }
            }
            catch (JsonException) { }
        }
        if (prompt is null && aiTitle is null && customTitle is null) return null;
        return (cwd, Shorten(customTitle ?? aiTitle ?? prompt ?? ""), prompt is not null);
    }

    // ---- Codex ----------------------------------------------------------------------------

    public static IReadOnlyList<PastConversation> Codex(string sessionsDirectory, string workingDirectory)
    {
        if (!Directory.Exists(sessionsDirectory)) return [];
        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(sessionsDirectory).EnumerateFiles("rollout-*.jsonl", SearchOption.AllDirectories)
                .Where(f => f.Length > 0).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        Dictionary<string, string>? names = null;
        var list = new List<PastConversation>();
        foreach (var file in files)
        {
            if (CodexSessionLocator.ReadMeta(file.FullName) is not { } meta) continue;
            if (meta.Originator.Contains("exec", StringComparison.OrdinalIgnoreCase)) continue;
            if (!CodexSessionLocator.SamePath(meta.Cwd, workingDirectory)) continue;
            names ??= CodexNames(Path.Combine(Path.GetDirectoryName(sessionsDirectory.TrimEnd('\\', '/')) ?? sessionsDirectory, "session_index.jsonl"));
            var title = names.TryGetValue(meta.Id, out var name) ? name : CodexPrompt(file.FullName) ?? "";
            list.Add(new PastConversation(meta.Id, Shorten(title), file.LastWriteTime));
            if (list.Count >= Limit) break;
        }
        return list;
    }

    /// <summary><c>session_index.jsonl</c> 의 대화 이름. 같은 ID 가 여러 번 있으면 뒤의 것이 새 이름이다.</summary>
    internal static Dictionary<string, string> CodexNames(string indexFile)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(indexFile)) return names;
            using var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (Str(doc.RootElement, "id") is { } id && Str(doc.RootElement, "thread_name") is { Length: > 0 } name)
                        names[id] = name;
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return names;
    }

    /// <summary>기록 앞부분에서 사람이 쓴 첫 질문. Codex 가 넣는 AGENTS.md · 환경 안내는 건너뛴다.</summary>
    private static string? CodexPrompt(string file)
    {
        foreach (var line in Head(file))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                string? text = null;
                if (Str(root, "type") == "event_msg" && Str(p, "type") == "user_message")
                    text = Str(p, "message");
                else if (Str(root, "type") == "response_item" && Str(p, "type") == "message" && Str(p, "role") == "user")
                    text = PromptText(p);
                if (text is not null && !text.StartsWith("# AGENTS.md", StringComparison.Ordinal))
                    return text;
            }
            catch (JsonException) { }
        }
        return null;
    }

    // ---- agy ------------------------------------------------------------------------------

    /// <summary>agy 는 한 파일을 열어 작업 폴더를 확인해야 해서, 새 것부터 이만큼만 본다.</summary>
    private const int AgyScan = 300;

    /// <summary>
    /// 대화 파일에서 작업 폴더가 맞는 것을 고르고, 제목은 <paramref name="titles"/>(agy conversations list 결과)에서 붙인다.
    /// </summary>
    public static IReadOnlyList<PastConversation> Agy(string conversationsDirectory, string workingDirectory, IReadOnlyDictionary<string, string> titles)
    {
        if (!Directory.Exists(conversationsDirectory)) return [];
        List<(string Id, string File, DateTime Modified)> files;
        try
        {
            files = Directory.EnumerateFiles(conversationsDirectory, "*.db")
                .Select(f => (Id: Path.GetFileNameWithoutExtension(f), File: f, Modified: LastWrite(f)))
                .Where(f => Guid.TryParse(f.Id, out _))
                .OrderByDescending(f => f.Modified).Take(AgyScan).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        // 파일마다 몇 MB 를 읽어야 해서 나눠 읽는다. 순서(새 것부터)는 지킨다.
        return files.AsParallel().AsOrdered().WithDegreeOfParallelism(4)
            .Where(f => AgyConversationLocator.Workspaces(f.File).Any(w => CodexSessionLocator.SamePath(w, workingDirectory)))
            .Take(Limit)
            .Select(f => new PastConversation(f.Id, Shorten(titles.TryGetValue(f.Id, out var t) ? t : ""), f.Modified.ToLocalTime()))
            .ToList();
    }

    // 새 대화는 -wal 쪽이 더 최근에 바뀐다.
    private static DateTime LastWrite(string db)
    {
        var at = File.GetLastWriteTimeUtc(db);
        var wal = db + "-wal";
        if (File.Exists(wal) && File.GetLastWriteTimeUtc(wal) > at) at = File.GetLastWriteTimeUtc(wal);
        return at;
    }

    [GeneratedRegex(@"^(?<id>[0-9a-fA-F-]{36})\s+\S+\s+\S+\s+\d{4}-\d{2}-\d{2} \d{2}:\d{2}\s+\S+(?:\s+(?<title>.*))?$")]
    private static partial Regex AgyRow();

    /// <summary><c>agy conversations list</c> 표에서 ID → 제목. 머리줄 · 안내줄은 건너뛴다.</summary>
    internal static Dictionary<string, string> ParseAgyList(string output)
    {
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in output.Split('\n'))
        {
            var m = AgyRow().Match(raw.TrimEnd('\r'));
            if (m.Success && Guid.TryParse(m.Groups["id"].Value, out _))
                titles[m.Groups["id"].Value] = m.Groups["title"].Value.Trim();
        }
        return titles;
    }

    /// <summary>agy 에 대화 목록을 물어 제목을 얻는다. 실패하면 빈 표(제목 없이 ID 만 보인다).</summary>
    public static Dictionary<string, string> AgyTitles(string executable, TimeSpan timeout)
    {
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var arg in new[] { "conversations", "list", "--limit", "0", "--sort", "age" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return [];
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return [];
            }
            return ParseAgyList(output.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            AppLog.Info($"agy 대화 목록을 못 읽음: {ex.Message}");
            return [];
        }
    }

    // ---- 공통 -----------------------------------------------------------------------------

    /// <summary>message.content 가 글자면 그대로, 조각 배열이면 첫 글자 조각. 앱·CLI 가 넣은 &lt;태그&gt; 글은 사람이 쓴 것이 아니라 뺀다.</summary>
    private static string? PromptText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        string? text = null;
        if (content.ValueKind == JsonValueKind.String) text = content.GetString();
        else if (content.ValueKind == JsonValueKind.Array)
            foreach (var part in content.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && Str(part, "text") is { } t)
                {
                    text = t;
                    break;
                }
        text = text?.Trim();
        return string.IsNullOrEmpty(text) || text.StartsWith('<') ? null : text;
    }

    internal static string Shorten(string text)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimStart('#', ' ');
        return flat.Length <= TitleLength ? flat : flat[..TitleLength] + "…";
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<string> Head(string file) => Lines(file, fromEnd: false);

    private static IEnumerable<string> Tail(string file) => Lines(file, fromEnd: true);

    private static List<string> Lines(string file, bool fromEnd)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fromEnd && stream.Length <= HeadBytes) return [];   // 앞에서 이미 다 읽었다.
            var size = (int)Math.Min(stream.Length, fromEnd ? TailBytes : HeadBytes);
            if (fromEnd) stream.Seek(-size, SeekOrigin.End);
            var buffer = new byte[size];
            var read = stream.ReadAtLeast(buffer, size, throwOnEndOfStream: false);
            var lines = Encoding.UTF8.GetString(buffer, 0, read).Split('\n').ToList();
            // 잘린 자리의 줄은 온전하지 않다.
            if (fromEnd && lines.Count > 0) lines.RemoveAt(0);
            if (!fromEnd && read < stream.Length && lines.Count > 0) lines.RemoveAt(lines.Count - 1);
            return lines.Select(l => l.TrimEnd('\r')).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
