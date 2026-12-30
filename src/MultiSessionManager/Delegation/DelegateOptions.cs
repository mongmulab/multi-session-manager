namespace MultiSessionManager.Delegation;

/// <summary>맡기기 수준. 숫자가 클수록 앱이 더 많이 대신 한다(최솟값 계산에 쓴다).</summary>
public enum DelegateMode
{
    Off = 0,
    /// <summary>사용자가 세션 메뉴에서 시작하고, 결과도 사용자가 돌려보낸다.</summary>
    Manual = 1,
    /// <summary>턴이 끝나고 변경분이 바뀌었으면 리뷰를 자동으로 시작한다. 돌려보내기는 사용자가 한다.</summary>
    Semi = 2,
    /// <summary>리뷰 → 돌려보내기 → 반영 → 재리뷰를 상한까지 되풀이한다. 세션마다 사용자가 켠다.</summary>
    Auto = 3,
}

/// <summary>외부 모델로 코드를 보내도 된다고 허락받은 저장소. 경로는 원본 저장소(worktree 가 아니라)의 맨 위 폴더다.</summary>
public sealed class DelegateRepo
{
    public string Path { get; set; } = "";

    /// <summary>이 저장소의 세션이 쓸 수 있는 가장 높은 수준(manual · semi · auto).</summary>
    public string MaxMode { get; set; } = "auto";
}

/// <summary>작업판 검증 명령을 둔 저장소.</summary>
public sealed class BoardVerifyRepo
{
    public string Path { get; set; } = "";
    public string Command { get; set; } = "";
}

/// <summary>설정 → "다른 에이전트에게 맡기기". settings.json 의 Delegate 칸.</summary>
public sealed class DelegateOptions
{
    /// <summary>전역 기본 수준(off · manual · semi). 자동은 여기서 고르지 않고 세션마다 켠다.</summary>
    public string Mode { get; set; } = "manual";

    /// <summary>리뷰를 맡을 CLI: codex · agy · both(둘 다 함께 돌려 지적을 합친다).</summary>
    public string Reviewer { get; set; } = "codex";

    /// <summary>리뷰 한 번의 시간 상한(분). 넘으면 끝내고 실패로 남긴다.</summary>
    public int ReviewTimeoutMinutes { get; set; } = 10;

    /// <summary>리뷰 지시문 끝에 붙일 사용자 글(예: "보안 위주로").</summary>
    public string ExtraInstructions { get; set; } = "";

    /// <summary>돌려보낼 글의 최대 길이(글자).</summary>
    public int MaxReturnChars { get; set; } = 8000;

    /// <summary>돌려보내는 지적의 최소 심각도(high · medium · low). 자동 반복에서 "지적 없음" 판정에도 쓴다.</summary>
    public string MinSeverity { get; set; } = "medium";

    /// <summary>턴이 끝난 뒤 이만큼(초) 사용자가 입력하지 않으면 자동 리뷰를 시작한다.</summary>
    public int StartDelaySeconds { get; set; } = 3;

    // ── 자동 반복 ──

    /// <summary>자동 반복에서 리뷰를 몇 번까지 할지(1~5).</summary>
    public int AutoMaxRounds { get; set; } = 2;

    /// <summary>자동 반복 한 번의 전체 시간 상한(분).</summary>
    public int AutoTimeLimitMinutes { get; set; } = 30;

    /// <summary>직전 회차와 같은 지적이 절반 이상이면 멈춘다.</summary>
    public bool AutoStopOnRepeat { get; set; } = true;

    /// <summary>반영 턴이 오류로 끝나면 멈춘다.</summary>
    public bool AutoStopOnFailure { get; set; } = true;

    /// <summary>자동 반복 중에 사용자가 그 세션에 입력하면 멈춘다.</summary>
    public bool AutoStopOnInput { get; set; } = true;

    /// <summary>자동이어도 돌려보내기 전에 결과 창을 띄워 확인받는다(끄면 바로 넣는다).</summary>
    public bool AutoConfirmReturn { get; set; }

    // ── 에이전트가 직접 맡기기(MCP 도구) ──

    /// <summary>세션 안의 에이전트에게 리뷰 맡기기 도구(request_review · review_status · review_result)를 준다. 다음에 띄우는 세션부터.</summary>
    public bool AgentTool { get; set; }

    /// <summary>에이전트가 요청할 때마다 확인 창을 띄운다. 끄면 허락한 저장소 · 비밀값 없음일 때 바로 시작한다.</summary>
    public bool AgentToolConfirm { get; set; } = true;

    /// <summary>세션 하나가 한 시간에 요청할 수 있는 횟수.</summary>
    public int AgentMaxPerHour { get; set; } = 3;

    public const int MaxPerHourLimit = 20;

    // ── 세션끼리 일 넘기기(MCP 도구) ──

    /// <summary>세션 안의 에이전트에게 다른 세션에 일을 넘기는 도구(list_sessions · ask_session · answer_request · get_answer)를 준다. 다음에 띄우는 세션부터.</summary>
    public bool SessionTool { get; set; }

    /// <summary>넘길 때마다 확인 창을 띄운다.</summary>
    public bool SessionToolConfirm { get; set; } = true;

    /// <summary>
    /// 작업판의 board_assign 이 일마다 git 작업 트리(브랜치 msm/board-…)와 새 세션을 만들 수 있게 한다.
    /// 세션끼리 일 넘기기가 켜져 있어야 쓴다. 한 번에 떠 있는 것은 <see cref="BoardMaxWorktrees"/> 개까지.
    /// </summary>
    public bool BoardWorktrees { get; set; }

    public const int BoardMaxWorktrees = 4;

    /// <summary>
    /// 작업판 검증: 맡은 세션이 답하면 그 일의 폴더에서 이 명령(시험 등)을 돌려 통과해야 끝남으로 둔다.
    /// 저장소마다 하나(<see cref="BoardVerify"/>), 일마다 board_add 의 verify 로 덮어쓴다.
    /// 실패하면 같은 세션에 이만큼 다시 맡기고, 그래도 실패하면 막힘.
    /// </summary>
    public int BoardVerifyRetries { get; set; } = 2;

    public const int BoardVerifyRetriesLimit = 5;

    /// <summary>작업판 일마다 토큰 상한(입력 + 출력, 캐시 읽기는 뺀다). 넘으면 그 턴을 멈추고 막힘. 0 이면 보지 않는다.</summary>
    public long BoardTokenLimit { get; set; }

    public const long BoardTokenLimitMax = 10_000_000;

    /// <summary>검증 명령 한 번의 시간 상한(분).</summary>
    public int BoardVerifyTimeoutMinutes { get; set; } = 10;

    /// <summary>저장소마다 기본 검증 명령. 경로는 원본 저장소의 맨 위 폴더.</summary>
    public List<BoardVerifyRepo> BoardVerify { get; set; } = [];

    /// <summary>작업판 묶음(작업판 창에서 저장 · 불러오기).</summary>
    public List<BoardTemplate> BoardTemplates { get; set; } = [];

    /// <summary>이 저장소(맨 위 폴더)의 기본 검증 명령. 없으면 null.</summary>
    public string? VerifyCommandFor(string root) =>
        BoardVerify.FirstOrDefault(v => SamePath(v.Path, root))?.Command is { Length: > 0 } c ? c : null;

    /// <summary>저장소의 기본 검증 명령을 바꾼다. 빈 글이면 지운다.</summary>
    public void SetVerifyCommand(string root, string command)
    {
        BoardVerify.RemoveAll(v => SamePath(v.Path, root));
        command = command.Trim();
        if (command.Length > 0) BoardVerify.Add(new BoardVerifyRepo { Path = root, Command = command });
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.Replace('/', '\\').TrimEnd('\\'), b.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>세션 하나가 한 시간에 넘길 수 있는 횟수.</summary>
    public int SessionMaxPerHour { get; set; } = 10;

    public const int SessionPerHourLimit = 50;

    /// <summary>외부 전송을 허락한 저장소. 여기 없는 저장소는 수동에서도 보내지 않는다.</summary>
    public List<DelegateRepo> Repos { get; set; } = [];

    public const int MaxRoundsLimit = 5;

    /// <summary>파일에서 읽은 값이 범위를 벗어나면 기본값 쪽으로 되돌린다.</summary>
    public void Normalize()
    {
        Mode = DelegatePolicy.Name(DelegatePolicy.Parse(Mode) is DelegateMode.Auto ? DelegateMode.Semi : DelegatePolicy.Parse(Mode));
        Reviewer = Reviewers.Normalize(Reviewer);
        ReviewTimeoutMinutes = Math.Clamp(ReviewTimeoutMinutes, 1, 60);
        MaxReturnChars = Math.Clamp(MaxReturnChars, 1000, 30000);
        MinSeverity = DelegatePolicy.ParseSeverity(MinSeverity) is var s ? DelegatePolicy.SeverityName(s) : "medium";
        StartDelaySeconds = Math.Clamp(StartDelaySeconds, 0, 60);
        AutoMaxRounds = Math.Clamp(AutoMaxRounds, 1, MaxRoundsLimit);
        AutoTimeLimitMinutes = Math.Clamp(AutoTimeLimitMinutes, 5, 240);
        AgentMaxPerHour = Math.Clamp(AgentMaxPerHour, 1, MaxPerHourLimit);
        SessionMaxPerHour = Math.Clamp(SessionMaxPerHour, 1, SessionPerHourLimit);
        BoardVerifyRetries = Math.Clamp(BoardVerifyRetries, 0, BoardVerifyRetriesLimit);
        BoardVerifyTimeoutMinutes = Math.Clamp(BoardVerifyTimeoutMinutes, 1, 60);
        BoardTokenLimit = Math.Clamp(BoardTokenLimit, 0, BoardTokenLimitMax);
        BoardVerify ??= [];
        BoardTemplates = BoardTemplate.Normalize(BoardTemplates);
        BoardVerify.RemoveAll(v => string.IsNullOrWhiteSpace(v.Path) || string.IsNullOrWhiteSpace(v.Command));
        ExtraInstructions ??= "";
        Repos ??= [];
        Repos.RemoveAll(r => string.IsNullOrWhiteSpace(r.Path));
        foreach (var r in Repos)
        {
            var m = DelegatePolicy.Parse(r.MaxMode);
            r.MaxMode = DelegatePolicy.Name(m == DelegateMode.Off ? DelegateMode.Manual : m);
        }
    }
}
