using System.Globalization;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Delegation;

/// <summary>예약 실행 하나: 정한 시각에 세션에 지시를 넣는다. settings.json 의 Schedules 칸.</summary>
public sealed class ScheduledRun
{
    public const int MaxCount = 30;
    public const int MaxInstructionChars = 4000;

    public string Id { get; set; } = "s-" + Guid.NewGuid().ToString("N")[..6];
    public string Name { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string Instruction { get; set; } = "";
    /// <summary>"HH:mm". 이 PC 의 시각이다.</summary>
    public string At { get; set; } = "09:00";
    /// <summary>되풀이할 요일. 비었으면 다음에 오는 그 시각에 한 번만.</summary>
    public List<DayOfWeek> Days { get; set; } = [];
    public bool Enabled { get; set; } = true;
    /// <summary>세션이 꺼져 있으면 켜서 넣는다.</summary>
    public bool StartIfStopped { get; set; } = true;
    /// <summary>이 시각까지는 살폈다. 그 뒤에 처음 오는 시각이 다음 차례다.</summary>
    public DateTime CheckedUntil { get; set; } = DateTime.Now;
    public DateTime? LastAt { get; set; }
    public string? LastResult { get; set; }

    public bool Once => Days.Count == 0;

    public static TimeSpan? ParseTime(string? text) =>
        TimeSpan.TryParseExact(text?.Trim(), [@"h\:mm", @"hh\:mm"], CultureInfo.InvariantCulture, out var t) && t < TimeSpan.FromDays(1) ? t : null;

    /// <summary>그 시각 뒤에 처음 오는 차례. 시각이 잘못됐으면 null.</summary>
    public DateTime? NextAfter(DateTime after)
    {
        if (ParseTime(At) is not { } time) return null;
        for (var d = 0; d <= 7; d++)
        {
            var at = after.Date.AddDays(d) + time;
            if (at > after && (Once || Days.Contains(at.DayOfWeek))) return at;
        }
        return null;
    }

    /// <summary>못 쓰는 예약(세션 · 지시 · 시각이 빔)이면 false.</summary>
    public bool Normalize()
    {
        Name = (Name ?? "").Trim();
        Instruction = (Instruction ?? "").Trim();
        if (Instruction.Length > MaxInstructionChars) Instruction = Instruction[..MaxInstructionChars];
        Days = (Days ?? []).Where(Enum.IsDefined).Distinct().Order().ToList();
        if (string.IsNullOrWhiteSpace(Id)) Id = "s-" + Guid.NewGuid().ToString("N")[..6];
        return !string.IsNullOrWhiteSpace(SessionId) && Instruction.Length > 0 && ParseTime(At) is not null;
    }
}

public enum ScheduleOutcome
{
    /// <summary>넣었다.</summary>
    Sent,
    /// <summary>아직 넣을 수 없다. 기다렸다 다시 본다.</summary>
    Busy,
    /// <summary>세션이 목록에 없다.</summary>
    Missing,
    /// <summary>세션이 꺼져 있고 켜지 않게 해 두었다.</summary>
    Stopped,
    /// <summary>꺼진 세션을 켜지 못했다.</summary>
    StartFailed,
    /// <summary>사용 한도에 가깝다.</summary>
    Limited,
    /// <summary>앱이 꺼져 있던 사이에 시각이 지났다.</summary>
    Missed,
}

/// <summary>
/// 예약을 살피고 때가 된 것을 넣는다. 넣는 일은 받은 함수가 한다.
/// 앱이 꺼져 있는 동안 지난 차례는 <see cref="Grace"/> 안이면 늦게라도 넣고, 더 지났으면 건너뛴다(몰아서 돌리지 않는다).
/// </summary>
public sealed class Scheduler(Func<IReadOnlyList<ScheduledRun>> runs, Func<ScheduledRun, Task<ScheduleOutcome>> deliver)
{
    /// <summary>제때 못 넣은 것을 이만큼까지 다시 해 본다.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(30);

    private readonly Dictionary<string, DateTime> _due = [];
    private bool _ticking;

    /// <summary>예약의 상태가 바뀌었다(저장할 것). 결과가 났으면 그 결과, 차례가 왔을 뿐이면 null.</summary>
    public event Action<ScheduledRun, ScheduleOutcome?>? Changed;

    /// <summary>차례가 와서 넣을 때를 기다리는 중인지.</summary>
    public bool IsWaiting(ScheduledRun run) => _due.ContainsKey(run.Id);

    public async Task TickAsync(DateTime now)
    {
        if (_ticking) return;
        _ticking = true;
        try
        {
            var all = runs();
            foreach (var gone in _due.Keys.Where(id => !all.Any(r => r.Id == id && r.Enabled)).ToList()) _due.Remove(gone);
            foreach (var run in all.Where(r => r.Enabled).ToList())
            {
                if (run.NextAfter(run.CheckedUntil) is { } next && next <= now)
                {
                    // 여러 번 지났으면 마지막 것 하나만 본다.
                    while (!run.Once && run.NextAfter(next) is { } later && later <= now) next = later;
                    _due[run.Id] = next;
                    // 넣기 전에 적어 둔다. 넣다가 앱이 꺼져도 같은 차례를 두 번 돌리지 않는다.
                    run.CheckedUntil = now;
                    Changed?.Invoke(run, null);
                }
                if (!_due.TryGetValue(run.Id, out var due)) continue;
                var late = now - due > Grace;
                var outcome = late ? ScheduleOutcome.Missed : await deliver(run);
                if (outcome == ScheduleOutcome.Busy) continue;
                _due.Remove(run.Id);
                run.LastAt = now;
                run.LastResult = outcome.ToString();
                if (run.Once) run.Enabled = false;
                Changed?.Invoke(run, outcome);
            }
        }
        finally
        {
            _ticking = false;
        }
    }

    public static string OutcomeText(string? outcome)
    {
        if (!Enum.TryParse<ScheduleOutcome>(outcome, out var o)) return "";
        var key = "schedule.out." + o.ToString().ToLowerInvariant();
        return Loc.T(key);
    }
}
