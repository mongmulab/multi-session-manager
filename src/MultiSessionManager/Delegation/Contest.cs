using MultiSessionManager.Agents;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Delegation;

public enum ContestantState
{
    /// <summary>띄우는 중이거나 아직 일을 시작하지 않았다(신뢰 확인 등).</summary>
    Starting,
    Working,
    Done,
    Failed,
    /// <summary>세션을 닫았거나 다시 시작했다.</summary>
    Gone,
}

public enum ContestCheck
{
    None,
    /// <summary>다른 참가자의 검증이 끝나기를 기다린다.</summary>
    Queued,
    Running,
    Passed,
    Failed,
}

/// <summary>비교 실행에 나간 CLI 하나: 자기 작업 트리 · 브랜치 · 세션.</summary>
public sealed class Contestant
{
    public required string Kind { get; init; }
    public required string SessionId { get; init; }
    public required string Folder { get; init; }
    public required string Branch { get; init; }
    public ContestantState State { get; set; }
    /// <summary>일을 시작한 것을 보았다(Claude · agy 는 시작 Hook 이 온다).</summary>
    public bool SawWork { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>일을 시작한 것을 처음 본 때. 신뢰 질문에 답하느라 흐른 시간은 빼고 센다.</summary>
    public DateTimeOffset? StartedAt { get; set; }
    /// <summary>끝났을 때 센 바뀐 파일 · 줄 수. 못 셌으면 null.</summary>
    public (int Files, int Added, int Removed)? Lines { get; set; }
    /// <summary>끝났을 때 CLI 기록에서 센 토큰. 기록을 못 읽는 CLI(agy)는 null.</summary>
    public Usage.TaskTokens? Tokens { get; set; }
    public ContestCheck Check { get; set; }
    /// <summary>검증 명령의 마지막 결과. 돌린 적이 없으면 null.</summary>
    public VerifyResult? CheckResult { get; set; }
    /// <summary>정리로 작업 트리 · 브랜치를 지웠다.</summary>
    public bool Removed { get; set; }
    public bool Finished => State is ContestantState.Done or ContestantState.Failed or ContestantState.Gone;
}

/// <summary>
/// 비교 실행: 같은 지시를 여러 CLI 에 각자의 작업 트리로 주고, 다 끝나면 서로 리뷰하게 하고 하나를 고른다.
/// 이 클래스는 상태만 따진다. 작업 트리 · 세션을 만들고 닫는 일은 창이 한다.
/// </summary>
public sealed class Contest
{
    public const int MaxTaskChars = 4000;
    public static readonly string[] Kinds = [Reviewers.Claude, Reviewers.Codex, Reviewers.Agy];

    public string Id { get; } = "k-" + Guid.NewGuid().ToString("N")[..6];
    public required string Name { get; init; }
    public required string Task { get; init; }
    public required string Root { get; init; }
    /// <summary>참가자가 끝나면 그 작업 트리에서 돌릴 명령. 비었으면 검증하지 않는다.</summary>
    public string VerifyCommand { get; set; } = "";
    public List<Contestant> Contestants { get; } = [];
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    /// <summary>사용자가 고른 참가자의 세션.</summary>
    public string? PickedSessionId { get; set; }
    /// <summary>모두 끝남을 이미 알렸다.</summary>
    public bool Announced { get; set; }

    public bool AllFinished => Contestants.Count > 0 && Contestants.All(c => c.Finished);
    public int FinishedCount => Contestants.Count(c => c.Finished);

    /// <summary>참가자가 받을 첫 지시. 다른 참가자가 있다는 것과 커밋 · 푸시하지 말라는 것을 붙인다.</summary>
    public static string Prompt(string task, int contestants, string verify = "") =>
        Loc.F("contest.promptHead", contestants) + "\n\n" + task.Trim() + "\n\n" + Loc.T("contest.promptTail")
        + (verify.Length > 0 ? " " + Loc.F("contest.promptVerify", verify) : "");

    /// <summary>검증할 수 있는 참가자: 끝까지 갔고 작업 트리가 남아 있는 것.</summary>
    public static bool CanCheck(Contestant c) => c is { State: ContestantState.Done, Removed: false };

    public static TimeSpan? Elapsed(Contestant c) =>
        c is { StartedAt: { } from, FinishedAt: { } to } && to >= from ? to - from : null;

    /// <summary>"걸린 시간 3분 2초 · +40 -3 · 토큰 입력 … · 출력 …". 아는 것만 적고, 아무것도 모르면 빈 글.</summary>
    public static string NumbersText(Contestant c) => string.Join(" · ", new[]
    {
        Elapsed(c) is { } e ? Loc.F("board.elapsed", TaskBoard.DurationText(e)) : null,
        c.Lines is { } l ? Loc.F("contest.lines", l.Added, l.Removed) : null,
        c.Tokens is { Total: > 0 } t ? Loc.T("board.tokens") + " " + TaskBoard.TokensText(t) : null,
    }.OfType<string>());

    /// <summary>검증 상태 한 줄. 검증하지 않았으면 빈 글.</summary>
    public static string CheckText(Contestant c) => c.Check switch
    {
        ContestCheck.Queued => Loc.T("contest.check.queued"),
        ContestCheck.Running => Loc.T("contest.check.running"),
        ContestCheck.Passed => Loc.T("contest.check.passed"),
        ContestCheck.Failed => Loc.F("contest.check.failed", c.CheckResult is { TimedOut: true } ? Loc.T("board.verifyTimeout")
            : Loc.F("board.verifyExit", c.CheckResult?.ExitCode ?? -1)),
        _ => "",
    };

    /// <summary>모두 끝남 알림에 붙일 검증 결과: "Claude Code 통과 · Codex 실패". 검증한 것이 없으면 빈 글.</summary>
    public string CheckSummary() => string.Join(" · ", Contestants
        .Where(c => c.Check is ContestCheck.Passed or ContestCheck.Failed)
        .Select(c => AgentRouter.DisplayName(c.Kind) + " " + Loc.T(c.Check == ContestCheck.Passed ? "contest.check.short.passed" : "contest.check.short.failed")));

    /// <summary>작업 트리 이름: <c>&lt;이름&gt;-&lt;cli&gt;</c>.</summary>
    public static string WorktreeName(string name, string kind) => name + "-" + kind;

    public static string SuggestName(DateTime now) => "compare-" + now.ToString("MMdd-HHmm");

    /// <summary>고른 뒤 정리할 참가자: 고르지 않았고 아직 지우지 않은 것. 고르기 전에는 없다.</summary>
    public IReadOnlyList<Contestant> Leftovers =>
        PickedSessionId is null ? [] : Contestants.Where(c => c.SessionId != PickedSessionId && !c.Removed).ToList();

    public Contestant? For(string sessionId) => Contestants.FirstOrDefault(c => c.SessionId == sessionId);

    /// <summary>
    /// 세션 상태가 바뀌었다. 끝을 알면 true(창이 다시 그린다).
    /// 끝은 일을 본 뒤의 입력 대기 · 오류다. Codex 는 시작 신호가 없어 턴 끝 알림(대기)만으로 끝으로 본다.
    /// </summary>
    public bool OnActivity(string sessionId, AgentActivity activity, DateTimeOffset now)
    {
        if (For(sessionId) is not { } c || c.Finished) return false;
        switch (activity)
        {
            case AgentActivity.Working:
                c.SawWork = true;
                c.StartedAt ??= now;
                c.State = ContestantState.Working;
                return true;
            case AgentActivity.NeedsInput:
                if (c.SawWork) c.State = ContestantState.Working;
                return true;
            case AgentActivity.Waiting when c.SawWork || c.Kind == Reviewers.Codex:
                c.State = ContestantState.Done;
                c.FinishedAt = now;
                return true;
            case AgentActivity.Failed:
                c.State = ContestantState.Failed;
                c.FinishedAt = now;
                return true;
            default:
                return false;
        }
    }

    public bool OnGone(string sessionId, DateTimeOffset now)
    {
        if (For(sessionId) is not { } c || c.Finished) return false;
        c.State = ContestantState.Gone;
        c.FinishedAt = now;
        return true;
    }

    /// <summary>참가자 c 를 리뷰할 CLI: 나머지 참가자의 CLI(끝까지 간 것만).</summary>
    public IReadOnlyList<string> ReviewersFor(Contestant c) =>
        Contestants.Where(o => o != c && o.State == ContestantState.Done).Select(o => o.Kind).Distinct().ToList();

    public static string StateText(ContestantState state) => state switch
    {
        ContestantState.Working => Loc.T("contest.state.working"),
        ContestantState.Done => Loc.T("contest.state.done"),
        ContestantState.Failed => Loc.T("contest.state.failed"),
        ContestantState.Gone => Loc.T("contest.state.gone"),
        _ => Loc.T("contest.state.starting"),
    };

    /// <summary>고른 참가자의 브랜치를 원래 저장소에 합치는 명령(앱은 합치지 않는다).</summary>
    public string MergeCommand(Contestant c) => $"git -C \"{Root}\" merge {c.Branch}";
}
