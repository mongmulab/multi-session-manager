using MultiSessionManager.Localization;

namespace MultiSessionManager.Usage;

/// <summary>한도에 가까운 창 하나. Agent 는 claude · codex · agy.</summary>
public sealed record UsageLimit(string Agent, UsageWindow Window);

/// <summary>
/// 일을 넘기기 전에 받을 CLI 의 사용 한도를 본다. 하단 사용량 표시가 모은 값을 쓰고, 값이 없으면 막지 않는다.
/// 다시 찬 창(다시 차는 시각이 지남)은 세지 않는다.
/// </summary>
public static class UsageGuard
{
    /// <summary>고를 수 있는 기준(%). 0 은 끔.</summary>
    public static readonly int[] Choices = [0, 80, 90, 95];

    /// <summary>기준 이상 쓴 창 중 가장 많이 쓴 것. 없거나 기준이 0 이면 null.</summary>
    public static UsageLimit? Over(UsageSnapshot? snapshot, int percent, DateTimeOffset now)
    {
        if (snapshot is null || percent <= 0) return null;
        var window = snapshot.Windows
            .Where(w => !UsageReport.HasReset(w, now) && w.UsedPercent >= percent)
            .OrderByDescending(w => w.UsedPercent)
            .FirstOrDefault();
        return window is null ? null : new UsageLimit(snapshot.Agent, window);
    }

    /// <summary>"Codex 5h 한도 93% 사용(14:20 에 다시 참)".</summary>
    public static string Note(UsageLimit limit, DateTimeOffset now)
    {
        var name = Agents.AgentRouter.ShortName(limit.Agent);
        var label = limit.Window.Group is null ? limit.Window.Label : limit.Window.Group + " " + limit.Window.Label;
        var used = UsageReport.Percent(limit.Window.UsedPercent);
        if (limit.Window.ResetsAt is not { } r || r <= now) return Loc.F("usage.limit.note", name, label, used);
        var local = r.ToLocalTime();
        var at = local.Date == now.ToLocalTime().Date ? $"{local:HH:mm}" : $"{local:MM-dd HH:mm}";
        return Loc.F("usage.limit.noteReset", name, label, used, at);
    }

    /// <summary>
    /// 리뷰어 묶음에서 한도에 걸린 CLI 를 뺀다. 다 걸리면 그대로 둔다(아무도 없는 리뷰보다는 낫고, 사용자가 고른 것이다).
    /// </summary>
    public static string FilterReviewers(string name, Func<string, bool> over)
    {
        var kinds = Delegation.Reviewers.Kinds(name);
        var keep = kinds.Where(k => !over(k)).ToList();
        if (keep.Count == 0 || keep.Count == kinds.Count) return Delegation.Reviewers.Normalize(name);
        return Delegation.Reviewers.NameFor(keep) ?? Delegation.Reviewers.Normalize(name);
    }
}
