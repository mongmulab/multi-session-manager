using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MultiSessionManager.Usage;

/// <summary>
/// 한 일에 쓴 토큰. Input 은 캐시에서 읽지 않은 입력(캐시에 쓴 것 포함), CacheRead 는 캐시에서 읽은 입력, Output 은 출력(생각 포함).
/// CLI 마다 셈이 달라 같은 모양으로 맞춘 것이다. 비용이 아니라 양을 보는 값이다.
/// </summary>
public sealed record TaskTokens(long Input, long CacheRead, long Output)
{
    public long Total => Input + CacheRead + Output;

    public static TaskTokens operator +(TaskTokens a, TaskTokens b) => new(a.Input + b.Input, a.CacheRead + b.CacheRead, a.Output + b.Output);
}

/// <summary>CLI 의 대화 기록에서 한 시간 구간 동안 쓴 토큰을 센다. 기록을 못 읽거나 모르는 모양이면 null.</summary>
public static class TaskUsage
{
    /// <summary>
    /// Claude Code 대화 기록(<c>projects/…/&lt;세션ID&gt;.jsonl</c>). 응답 한 번이 내용 조각마다 여러 줄로 남고
    /// 줄마다 같은 usage 가 붙으므로 message.id 로 하나만 센다.
    /// </summary>
    public static TaskTokens? Claude(string path, DateTimeOffset from, DateTimeOffset to)
    {
        if (!File.Exists(path)) return null;
        var seen = new Dictionary<string, TaskTokens>();
        foreach (var line in Lines(path))
        {
            if (!line.Contains("\"usage\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (Time(root) is not { } at || at < from || at > to) continue;
                if (!root.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object) continue;
                if (!m.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) continue;
                var id = m.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString()! : "line" + seen.Count;
                seen[id] = new TaskTokens(Long(u, "input_tokens") + Long(u, "cache_creation_input_tokens"), Long(u, "cache_read_input_tokens"), Long(u, "output_tokens"));
            }
            catch (JsonException) { }
        }
        return seen.Values.Aggregate(new TaskTokens(0, 0, 0), (a, b) => a + b);
    }

    /// <summary>
    /// Codex 세션 기록(rollout). token_count 의 누적값(total_token_usage)을 구간 끝의 것에서 구간 앞의 것을 빼 센다.
    /// Codex 의 input_tokens 는 캐시에서 읽은 것을 포함한다.
    /// </summary>
    public static TaskTokens? Codex(string path, DateTimeOffset from, DateTimeOffset to)
    {
        if (!File.Exists(path)) return null;
        TaskTokens? before = null, last = null;
        foreach (var line in Lines(path))
        {
            if (!line.Contains("\"token_count\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (Time(root) is not { } at || at > to) continue;
                if (!root.TryGetProperty("payload", out var p) || !p.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) continue;
                if (!info.TryGetProperty("total_token_usage", out var u) || u.ValueKind != JsonValueKind.Object) continue;
                var cached = Long(u, "cached_input_tokens");
                var total = new TaskTokens(Math.Max(0, Long(u, "input_tokens") - cached), cached, Long(u, "output_tokens"));
                if (at < from) before = total; else last = total;
            }
            catch (JsonException) { }
        }
        if (last is null) return new TaskTokens(0, 0, 0);
        var b = before ?? new TaskTokens(0, 0, 0);
        return new TaskTokens(Math.Max(0, last.Input - b.Input), Math.Max(0, last.CacheRead - b.CacheRead), Math.Max(0, last.Output - b.Output));
    }

    /// <summary>쓰고 있는 파일도 읽는다. 못 열면 아무 줄도 없다.</summary>
    private static IEnumerable<string> Lines(string path)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        using var reader = new StreamReader(stream);
        while (true)
        {
            string? line;
            try { line = reader.ReadLine(); }
            catch (IOException) { yield break; }
            if (line is null) yield break;
            yield return line;
        }
    }

    private static DateTimeOffset? Time(JsonElement root) =>
        root.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static long Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    /// <summary>"입력 12,345 · 캐시 읽기 120,000 · 출력 3,400" 처럼 숫자로(사람이 읽는 값이라 자릿수 쉼표).</summary>
    public static string Format(TaskTokens t, string input, string cacheRead, string output) =>
        string.Join(" · ", new[]
        {
            $"{input} {t.Input.ToString("N0", CultureInfo.InvariantCulture)}",
            t.CacheRead > 0 ? $"{cacheRead} {t.CacheRead.ToString("N0", CultureInfo.InvariantCulture)}" : null,
            $"{output} {t.Output.ToString("N0", CultureInfo.InvariantCulture)}",
        }.OfType<string>());
}
