using System.Globalization;
using System.Text.Json;

namespace MultiSessionManager.Usage;

/// <summary>한도 하나: 5시간 · 주간 같은 창 하나의 사용 비율(0~100)과 다시 차는 시각.</summary>
public sealed record UsageWindow(string Label, double UsedPercent, DateTimeOffset? ResetsAt, string? Group = null);

/// <summary>
/// CLI 하나의 사용량. 계정 단위라 세션마다 따로 두지 않는다.
/// <paramref name="ReceivedAt"/> 는 그 값이 나온 때다. Codex 는 기록 줄이 쓰인 때라 앱이 읽은 때보다 이를 수 있다.
/// </summary>
public sealed record UsageSnapshot(string Agent, IReadOnlyList<UsageWindow> Windows, DateTimeOffset ReceivedAt);

/// <summary>CLI 마다 다른 사용량 자료를 <see cref="UsageWindow"/> 로 읽는다. 모르는 모양이면 null 을 돌려준다.</summary>
public static class UsageReport
{
    /// <summary>Claude Code 상태줄 입력의 <c>rate_limits</c>. 구독 계정에서, 세션의 첫 응답 뒤에만 온다.</summary>
    public static UsageSnapshot? FromClaudeStatus(string json, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) return null;
            var windows = new List<UsageWindow>();
            Add(windows, limits, "five_hour", "5h");
            Add(windows, limits, "seven_day", "7d");
            return windows.Count == 0 ? null : new UsageSnapshot("claude", windows, now);
        }
        catch (JsonException) { return null; }

        static void Add(List<UsageWindow> list, JsonElement limits, string name, string label)
        {
            if (!limits.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return;
            if (Number(w, "used_percentage") is not { } used) return;
            list.Add(new UsageWindow(label, used, Epoch(w, "resets_at")));
        }
    }

    /// <summary>Codex 세션 기록(rollout) 한 줄. <c>payload.rate_limits</c> 의 primary · secondary 를 읽는다.</summary>
    public static UsageSnapshot? FromCodexLine(string line, DateTimeOffset now)
    {
        if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return null;
            if (!payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) return null;
            var windows = new List<UsageWindow>();
            foreach (var name in new[] { "primary", "secondary" })
            {
                if (!limits.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) continue;
                if (Number(w, "used_percent") is not { } used) continue;
                var minutes = Number(w, "window_minutes");
                windows.Add(new UsageWindow(WindowLabel(minutes), used, Epoch(w, "resets_at")));
            }
            // 한도는 ChatGPT 와 함께 쓰는데 기록에는 Codex 를 돌린 때의 값만 남는다. 언제 값인지 줄의 시각으로 둔다.
            var at = doc.RootElement.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t < now ? t : now;
            return windows.Count == 0 ? null : new UsageSnapshot("codex", windows, at);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>rollout 파일 끝부분에서 가장 마지막 한도 줄을 찾는다.</summary>
    public static UsageSnapshot? FromCodexText(string text, DateTimeOffset now)
    {
        var lines = text.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
            if (FromCodexLine(lines[i].Trim(), now) is { } found) return found;
        return null;
    }

    /// <summary><c>agy usage --json</c>. 남은 비율(remaining_fraction)을 사용 비율로 바꿔 둔다.</summary>
    public static UsageSnapshot? FromAgyUsage(string json, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("command", out var command) ||
                !command.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array) return null;
            var windows = new List<UsageWindow>();
            foreach (var group in groups.EnumerateArray())
            {
                var groupName = group.TryGetProperty("name", out var gn) ? gn.GetString() : null;
                if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                foreach (var b in buckets.EnumerateArray())
                {
                    if (Number(b, "remaining_fraction") is not { } remaining) continue;
                    var window = b.TryGetProperty("window", out var wn) ? wn.GetString() : null;
                    DateTimeOffset? reset = b.TryGetProperty("reset_time", out var rt) && rt.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(rt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r) ? r : null;
                    var label = window switch { "5h" => "5h", "weekly" => "7d", _ => window ?? "?" };
                    windows.Add(new UsageWindow(label, Math.Clamp((1 - remaining) * 100, 0, 100), reset, groupName));
                }
            }
            return windows.Count == 0 ? null : new UsageSnapshot("agy", windows, now);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>이보다 오래된 값은 흐리게 보인다. 그 사이 다른 곳(웹 · 다른 PC)에서 쓴 양이 빠져 있을 수 있다.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    public static bool IsStale(UsageSnapshot snapshot, DateTimeOffset now) => now - snapshot.ReceivedAt > StaleAfter;

    /// <summary>다시 차는 시각이 지났다. 옛 비율은 더는 맞지 않고, 새 값은 CLI 를 다시 써야 온다.</summary>
    public static bool HasReset(UsageWindow window, DateTimeOffset now) => window.ResetsAt is { } r && r <= now;

    /// <summary>
    /// 하단 표시 한 덩이. 창마다 가장 많이 쓴 값을 보인다(agy 는 모델 묶음이 여럿이라 그중 큰 것).
    /// now 를 주면 다시 차는 시각이 지난 창은 빼고, 그 이름의 창이 모두 지났으면 <c>?</c> 로 둔다.
    /// 예: <c>Claude 5h 23% · 7d 41%</c>
    /// </summary>
    public static string Format(string name, UsageSnapshot snapshot, DateTimeOffset? now = null)
    {
        var parts = snapshot.Windows
            .GroupBy(w => w.Label)
            .OrderBy(g => Order(g.Key))
            .Select(g =>
            {
                var live = g.Where(w => now is null || !HasReset(w, now.Value)).ToList();
                return $"{g.Key} {(live.Count == 0 ? "?" : Percent(live.Max(w => w.UsedPercent)))}";
            });
        return $"{name} {string.Join(" · ", parts)}";
    }

    /// <summary>
    /// 풀어 쓴 설명(툴팁). 이름 옆 괄호는 값이 나온 시각, 창 뒤는 다시 차는 시각이다(이 PC 의 시간대로).
    /// 다시 찬 창은 비율 대신 <c>?</c>.
    /// </summary>
    public static string Describe(string name, UsageSnapshot snapshot, DateTimeOffset now, string? note = null)
    {
        var at = snapshot.ReceivedAt.ToLocalTime();
        var stamp = at.Date == now.ToLocalTime().Date ? $"{at:HH:mm}" : $"{at:MM-dd HH:mm}";
        var lines = new List<string> { note is null ? $"{name} ({stamp})" : $"{name} ({stamp} · {note})" };
        foreach (var w in snapshot.Windows.OrderBy(w => w.Group).ThenBy(w => Order(w.Label)))
        {
            var group = w.Group is null ? "" : w.Group + " ";
            var value = HasReset(w, now) ? "?" : Percent(w.UsedPercent);
            var reset = w.ResetsAt is { } r && r > now ? $" · {r.ToLocalTime():MM-dd HH:mm}" : "";
            lines.Add($"  {group}{w.Label} {value}{reset}");
        }
        return string.Join('\n', lines);
    }

    public static string Percent(double used) => $"{Math.Round(used, MidpointRounding.AwayFromZero):0}%";

    private static int Order(string label) => label switch { "5h" => 0, "7d" => 1, _ => 2 };

    private static string WindowLabel(double? minutes) => minutes switch
    {
        300 => "5h",
        10080 => "7d",
        { } m when m % 1440 == 0 => $"{m / 1440:0}d",
        { } m when m % 60 == 0 => $"{m / 60:0}h",
        { } m => $"{m:0}m",
        _ => "?",
    };

    private static double? Number(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static DateTimeOffset? Epoch(JsonElement obj, string name) =>
        Number(obj, name) is { } s && s > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)s) : null;
}
