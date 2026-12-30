using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Delegation;

public enum BoardStatus { Todo, Doing, Done, Blocked }

/// <summary>작업판의 일 하나. 맡긴 세션은 Id 로 기억하고, 제목은 보여 주기용으로 함께 둔다.</summary>
public sealed class BoardTask
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public BoardStatus Status { get; set; }
    public string CreatedBy { get; set; } = "";
    public string? AssigneeId { get; set; }
    public string? AssigneeTitle { get; set; }
    public string? RequestId { get; set; }
    /// <summary>맡은 세션이 answer_request 로 보낸 답, 또는 board_update 의 메모.</summary>
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>이 일만을 위해 만든 작업 트리(board_assign 의 new_session). 저장소 맨 위 · 폴더 · 브랜치.</summary>
    public string? Root { get; set; }
    public string? Folder { get; set; }
    public string? Branch { get; set; }
    /// <summary>작업 트리를 지웠다(창의 [작업 트리 지우기]).</summary>
    public bool WorktreeRemoved { get; set; }

    public bool HasWorktree => Folder is not null && !WorktreeRemoved;

    /// <summary>작업판 창의 [끝난 일 합치기]로 저장소 브랜치에 합친 때와 그 브랜치. 되돌리면 비운다.</summary>
    public DateTimeOffset? MergedAt { get; set; }
    public string? MergedInto { get; set; }
    /// <summary>합치다 막힌 까닭(충돌 파일 등). 다시 합치면 비운다.</summary>
    public string? MergeNote { get; set; }

    /// <summary>board_add 의 verify: 이 일에 더하는 검증 명령. 저장소 명령을 대신하지 않고 그 뒤에 돈다.</summary>
    public string? Verify { get; set; }
    /// <summary>맡길 때 정해진 저장소 검증 명령(사람이 정한 것)과 검증을 돌릴 폴더.</summary>
    public string? VerifyCommand { get; set; }
    public string? VerifyFolder { get; set; }
    /// <summary>검증이 실패해 같은 세션에 다시 맡긴 횟수.</summary>
    public int Retries { get; set; }
    /// <summary>검증 명령을 돌리는 중(상태는 진행 중).</summary>
    public bool Verifying { get; set; }
    /// <summary>검증 결과 한 줄(통과 · 다시 맡김 · 실패와 출력 끝).</summary>
    public string? VerifyNote { get; set; }

    /// <summary>돌릴 검증 명령: 저장소 명령, 그다음 이 일의 명령. 모두 통과해야 끝남.</summary>
    public IReadOnlyList<string> VerifyCommands =>
        new[] { VerifyCommand, Verify }.OfType<string>().Where(c => c.Length > 0).Distinct().ToList();

    public string? MergeCommand => Root is null || Branch is null ? null : $"git -C \"{Root}\" merge {Branch}";

    /// <summary>board_add 의 after: 이 일들이 끝남이 되어야 맡길 수 있다.</summary>
    public List<string> After { get; set; } = [];

    /// <summary>맡기기 예약: 앞선 일이 끝나고 받을 세션이 비면 앱이 맡긴다.</summary>
    public BoardQueue? Queue { get; set; }

    /// <summary>답 없이 턴만 끝나 끝남이 된 일(검증도 없었다). 뒤의 일은 사람이나 나눈 세션이 끝남으로 확인할 때까지 기다린다.</summary>
    public bool Unconfirmed { get; set; }

    /// <summary>답 없이 턴이 끝나 같은 세션에 답을 한 번 청했다(뒤에 예약된 일이 있을 때만).</summary>
    public bool Nudged { get; set; }

    /// <summary>맡긴 때(진행 중이 된 때)와 끝남 · 막힘이 된 때. 다시 맡겨도(검증 실패) 처음 맡긴 때를 둔다.</summary>
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>맡은 세션이 맡긴 때부터 그 턴이 끝날 때까지 쓴 토큰. 셀 수 없는 CLI(agy)는 null.</summary>
    public Usage.TaskTokens? Tokens { get; set; }

    /// <summary>걸린 시간. 진행 중이면 지금까지.</summary>
    public TimeSpan? Elapsed(DateTimeOffset now) => StartedAt is { } start ? (FinishedAt ?? now) - start : null;

    /// <summary>새 작업 트리를 시작할 브랜치(앞선 일의 브랜치). 맡기는 순간에만 쓴다.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? StartBranch { get; set; }
}

/// <summary>맡기기 예약. Session(떠 있는 세션 id) 또는 Agent(new_session 의 CLI) 가운데 하나.</summary>
public sealed class BoardQueue
{
    public string FromId { get; set; } = "";
    public string FromTitle { get; set; } = "";
    public string? Session { get; set; }
    public string? SessionTitle { get; set; }
    public string? Agent { get; set; }
    /// <summary>예약할 때 사람이 확인했다(확인 설정이 꺼져 있었으면 true).</summary>
    public bool Approved { get; set; }
    public DateTimeOffset QueuedAt { get; set; }
}

/// <summary>사람에게 알릴 작업판 일(Slack · Windows 알림).</summary>
public enum BoardEventKind { Done, Blocked, Retry, AutoAssigned, AllDone }

/// <param name="Done">AllDone 일 때 판의 끝남 개수.</param>
/// <param name="Blocked">AllDone 일 때 판의 막힘 개수.</param>
/// <param name="Time">AllDone 일 때 끝난 일들의 걸린 시간 합.</param>
/// <param name="Tokens">AllDone 일 때 센 토큰 합(센 것이 없으면 null).</param>
public sealed record BoardEvent(BoardEventKind Kind, BoardTask Task, int Done = 0, int Blocked = 0, TimeSpan Time = default, Usage.TaskTokens? Tokens = null);

/// <summary>앱이 만든 작업 트리와 그 안의 새 세션.</summary>
public sealed record BoardSpawn(Session Session, string Root, string Folder, string Branch);

/// <summary>
/// 세션들이 함께 보는 작업판. 에이전트가 MCP 도구(board_add · board_list · board_assign · board_update)로 일을 올리고,
/// 다른 세션에 맡기고(<see cref="SessionRelay.AskAsync"/> 를 그대로 거친다: 설정 · 확인 · 횟수 · 한도),
/// 맡은 세션이 답하면 저절로 끝남이 된다. 판은 하나이고 앱을 다시 켜도 남는다.
/// </summary>
public sealed class TaskBoard
{
    public const string AddTool = "board_add";
    public const string ListTool = "board_list";
    public const string AssignTool = "board_assign";
    public const string UpdateTool = "board_update";
    public static readonly string[] Tools = [AddTool, ListTool, AssignTool, UpdateTool];

    public const int MaxTasks = 100;
    public const int MaxTitleChars = 200;
    public const int MaxDetailChars = 3000;
    public const int MaxWaitSeconds = 600;
    public const int MaxVerifyChars = 500;

    private readonly SessionRelay _relay;
    private readonly string? _file;
    private readonly List<BoardTask> _tasks = [];
    private readonly List<TaskCompletionSource> _waiters = [];

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    /// <summary>
    /// board_assign 의 new_session: 맡기는 세션의 저장소에 이 일의 작업 트리와 새 세션(그 CLI)을 만든다(앱이 준다).
    /// 확인 · 한도 · 개수 제한도 여기서 본다. 실패하면 Error.
    /// 인자: 맡기는 세션 · 일 · CLI · 요청 글 · 첫 입력 만들기(세션 · 브랜치를 받는다. 세션을 만든 바로 그 자리에서 불러 첫 입력으로 준다. null 이면 세션 · 작업 트리를 거둔다).
    /// </summary>
    public Func<Session, BoardTask, string, string, Func<Session, string, string?>, Task<(BoardSpawn? Spawn, string? Error)>>? Spawn { get; set; }

    /// <summary>폴더가 든 저장소의 기본 검증 명령(설정). 없으면 null. 앱이 준다.</summary>
    public Func<string, Task<string?>> RepoVerify { get; set; } = _ => Task.FromResult<string?>(null);

    /// <summary>검증 명령을 그 폴더에서 돌린다(시험에서 바꾼다).</summary>
    public Func<string, string, Task<VerifyResult>> RunVerify { get; set; } = (folder, command) => VerifyRunner.RunAsync(folder, command, TimeSpan.FromMinutes(10));

    /// <summary>검증이 실패하면 같은 세션에 다시 맡길 횟수(설정).</summary>
    public Func<int> VerifyRetries { get; set; } = () => 2;

    /// <summary>답이 온 뒤 맡은 세션의 턴이 끝나기를 이만큼까지 기다렸다가 검증한다.</summary>
    public TimeSpan IdleWait { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 앞선 일을 기다리는 new_session 예약을 사람에게 묻는다(맡기는 세션 · 일 · CLI · 글). 앱이 준다. 없으면 묻지 않는다.
    /// 떠 있는 세션으로의 예약은 board_assign 의 확인을 그대로 쓴다.
    /// </summary>
    public Func<Session, BoardTask, string, string, Task<bool>>? ConfirmQueuedSpawn { get; set; }

    /// <summary>
    /// 끝난 일의 토큰을 센다(일 · 맡긴 때 · 센 끝 때). 앱이 맡은 세션의 대화 기록을 읽는다. 없으면 세지 않는다.
    /// 턴이 끝나기를 기다린 뒤 부르므로, 끝남 알림은 센 뒤에 간다.
    /// </summary>
    public Func<BoardTask, DateTimeOffset, DateTimeOffset, Task<Usage.TaskTokens?>>? MeasureTokens { get; set; }

    /// <summary>일마다 토큰 상한(입력 + 출력). 0 이하면 보지 않는다. 앱이 준다(설정).</summary>
    public Func<long>? TokenLimit { get; set; }

    /// <summary>상한을 넘은 세션의 턴을 멈춘다(Esc). 앱이 준다.</summary>
    public Action<string>? StopTurn { get; set; }

    private bool _checkingTokens;

    /// <summary>상한에 세는 토큰: 입력 + 출력. 캐시 읽기는 싸고 커서 뺀다.</summary>
    public static long Counted(Usage.TaskTokens t) => t.Input + t.Output;

    /// <summary>
    /// 진행 중인 일마다 맡긴 때부터 지금까지 쓴 토큰을 세어 판에 적고, 상한을 넘으면 그 턴을 멈추고 막힘으로 둔다.
    /// 앱이 1분마다 부른다. 검증 중인 일은 세지 않는다(그 사이 에이전트는 쓰지 않는다). 셀 수 없는 CLI 는 건너뛴다.
    /// </summary>
    public async Task CheckTokensAsync()
    {
        if (MeasureTokens is null || _checkingTokens) return;
        var limit = TokenLimit?.Invoke() ?? 0;
        _checkingTokens = true;
        try
        {
            foreach (var task in _tasks.Where(t => t is { Status: BoardStatus.Doing, Verifying: false, StartedAt: not null, AssigneeId: not null }).ToList())
            {
                var start = task.StartedAt!.Value;
                var assignee = task.AssigneeId!;
                var request = task.RequestId;
                Usage.TaskTokens? tokens;
                try
                {
                    tokens = await MeasureTokens(task, start, Now());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    AppLog.Info($"작업판 토큰 세기 실패 {task.Id}: {ex.Message}");
                    continue;
                }
                // 세는 사이 끝났거나 다시 맡겨졌으면 버린다.
                if (tokens is null || !_tasks.Contains(task) || task.Status != BoardStatus.Doing || task.Verifying
                    || task.StartedAt != start || task.AssigneeId != assignee || task.RequestId != request)
                    continue;
                if (limit <= 0 || Counted(tokens) <= limit)
                {
                    if (task.Tokens != tokens) { task.Tokens = tokens; Save(); }
                    continue;
                }
                AppLog.Info($"작업판 토큰 상한 {task.Id} {Counted(tokens)} > {limit}, 턴 멈춤 {assignee}");
                task.Tokens = tokens;
                task.Status = BoardStatus.Blocked;
                // 멈춘 턴의 끝 · 늦은 답이 막힘을 덮지 않게 요청을 뗀다.
                task.RequestId = null;
                task.Result = Loc.F("board.tokenLimitHit", Counted(tokens).ToString("N0"), limit.ToString("N0"));
                // 알림 · 창이 지난 검증 기록 대신 막힌 까닭을 보이게.
                task.VerifyNote = null;
                task.UpdatedAt = Now();
                task.FinishedAt = Now();
                StopTurn?.Invoke(assignee);
                Save();
                Raise(BoardEventKind.Blocked, task);
            }
        }
        finally
        {
            _checkingTokens = false;
        }
    }

    /// <summary>일이 끝나거나 막히거나 다시 맡겨지거나 예약대로 맡겨졌다. 열린 일이 다 끝나면 AllDone 이 한 번 더 온다.</summary>
    public event Action<BoardEvent>? Event;

    /// <summary>열린 일이 다 끝났다고 이미 알렸다. 일이 다시 진행 중이 되면 푼다.</summary>
    private bool _allDoneSent = true;

    private void Raise(BoardEventKind kind, BoardTask task)
    {
        if (kind == BoardEventKind.AutoAssigned || kind == BoardEventKind.Retry) _allDoneSent = false;
        Event?.Invoke(new BoardEvent(kind, task));
        if (kind is BoardEventKind.Done or BoardEventKind.Blocked && !_allDoneSent && Open == 0 && !HasQueued)
        {
            _allDoneSent = true;
            var (time, tokens) = Totals();
            Event?.Invoke(new BoardEvent(BoardEventKind.AllDone, task,
                _tasks.Count(t => t.Status == BoardStatus.Done), _tasks.Count(t => t.Status == BoardStatus.Blocked), time, tokens));
        }
    }

    /// <summary>판이 바뀌었다(창 · 상태줄 갱신용).</summary>
    public event Action? Changed;

    /// <param name="file">저장할 파일. null 이면 저장하지 않는다(시험).</param>
    public TaskBoard(SessionRelay relay, string? file)
    {
        _relay = relay;
        _file = file;
        Load();
        relay.Settled += OnSettled;
    }

    /// <summary>작업판 파일. <c>MSM_BOARD_FILE</c> 로 바꿀 수 있다(시험 · 시연).</summary>
    public static string DefaultFile() =>
        Environment.GetEnvironmentVariable("MSM_BOARD_FILE") is { Length: > 0 } file ? file : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiSessionManager", "board.json");

    public static bool Handles(string tool) => Tools.Contains(tool);

    public IReadOnlyList<BoardTask> Tasks => _tasks;

    /// <summary>판을 저장하는 파일(시험에서는 null).</summary>
    public string? FilePath => _file;

    public int Open => _tasks.Count(t => t.Status is BoardStatus.Todo or BoardStatus.Doing);

    public async Task<(string Text, bool IsError)> HandleAsync(Session from, string tool, JsonObject arguments, SessionRelay.Confirm confirm)
    {
        try
        {
            return tool switch
            {
                AddTool => Add(from.Title, Text(arguments, "title", MaxTitleChars + 1), Text(arguments, "detail", MaxDetailChars + 1), Text(arguments, "verify", MaxVerifyChars + 1),
                    Text(arguments, "after", 400)),
                ListTool => (await ListAsync(Wait(arguments)), false),
                AssignTool => Text(arguments, "new_session", 20) is { Length: > 0 } agent
                    ? await AssignNewAsync(from, Text(arguments, "task_id", 50), agent)
                    : await AssignAsync(from, Text(arguments, "task_id", 50), Text(arguments, "session", 200), confirm, Flag(arguments, "wait")),
                UpdateTool => Update(Text(arguments, "task_id", 50), Text(arguments, "status", 20), Text(arguments, "note", MaxDetailChars + 1)),
                _ => ("Unknown tool: " + tool, true),
            };
        }
        catch (FormatException ex)
        {
            return (ex.Message, true);
        }
    }

    // ── 도구 ──

    /// <param name="after">앞선 일 번호들(쉼표 · 띄어쓰기로 가름). 이미 판에 있는 일만 된다(그래서 돌고 도는 순서는 생기지 않는다).</param>
    public (string, bool) Add(string by, string title, string detail, string verify = "", string after = "")
    {
        title = SessionRelay.Clean(title).Replace('\n', ' ');
        detail = SessionRelay.Clean(detail);
        verify = SessionRelay.Clean(verify).Replace('\n', ' ');
        if (verify.Length > MaxVerifyChars) return (Loc.F("board.tooLong", MaxVerifyChars), true);
        if (title.Length == 0) return (Loc.T("board.needTitle"), true);
        if (title.Length > MaxTitleChars) return (Loc.F("board.tooLong", MaxTitleChars), true);
        if (detail.Length > MaxDetailChars) return (Loc.F("board.tooLong", MaxDetailChars), true);
        if (_tasks.Count >= MaxTasks) return (Loc.F("board.full", MaxTasks), true);
        var before = new List<string>();
        foreach (var key in after.Split([',', ' ', ';', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Find(key) is not { } prior) return (Loc.F("board.unknown", key), true);
            if (!before.Contains(prior.Id)) before.Add(prior.Id);
        }
        var task = new BoardTask
        {
            Id = NewId(), Title = title, Detail = detail, CreatedBy = by, CreatedAt = Now(), UpdatedAt = Now(),
            Verify = verify.Length > 0 ? verify : null,
            After = before,
        };
        _tasks.Add(task);
        AppLog.Info($"작업판 추가 {task.Id} {title.Length}자" + (before.Count > 0 ? " 앞선 일 " + string.Join(",", before) : ""));
        Save();
        return (before.Count > 0 ? Loc.F("board.addedAfter", task.Id, string.Join(", ", before)) : Loc.F("board.added", task.Id), false);
    }

    /// <summary>합친 사실 또는 합치다 막힌 까닭 한 줄. 없으면 null.</summary>
    public static string? MergeText(BoardTask t) =>
        t.MergedInto is { } into ? Loc.F("board.mergedLine", into) : t.MergeNote is { } note ? Loc.F("board.mergeNoteLine", note) : null;

    /// <summary>묶음을 판에 새 번호로 올린다(순서는 새 번호로 이어 준다). 올린 번호들과, 다 못 올렸으면 그 까닭.</summary>
    public (IReadOnlyList<string> Ids, string? Error) AddTemplate(BoardTemplate template, string by)
    {
        if (template.Tasks.Count == 0) return ([], Loc.T("board.templateEmpty"));
        if (_tasks.Count + template.Tasks.Count > MaxTasks) return ([], Loc.F("board.full", MaxTasks));
        var ids = new List<string>();
        foreach (var t in template.Tasks)
        {
            var after = string.Join(",", t.After.Where(a => a >= 0 && a < ids.Count).Select(a => ids[a]));
            var (text, error) = Add(by, t.Title, t.Detail, t.Verify ?? "", after);
            if (error) return (ids, text);
            ids.Add(_tasks[^1].Id);
        }
        AppLog.Info($"작업판 묶음 올림 '{template.Name}' {string.Join(",", ids)}");
        return (ids, null);
    }

    /// <summary>아직 끝남이 아닌 앞선 일.</summary>
    public IReadOnlyList<BoardTask> Pending(BoardTask task) =>
        task.After.Select(Find).OfType<BoardTask>().Where(t => t.Status != BoardStatus.Done || t.Unconfirmed).ToList();

    /// <summary>이 일이 끝나기를 기다리는 예약이 있는지.</summary>
    private bool Awaited(BoardTask task) => _tasks.Any(t => t.Queue is not null && t.Status == BoardStatus.Todo && t.After.Contains(task.Id));

    public bool HasQueued => _tasks.Any(t => t.Queue is not null && t.Status == BoardStatus.Todo);

    /// <param name="wait">맡긴 일(Doing)이 남아 있으면 다 끝날 때까지 이만큼 기다린다.</param>
    public async Task<string> ListAsync(TimeSpan wait)
    {
        if (wait > TimeSpan.Zero && _tasks.Any(t => t.Status == BoardStatus.Doing))
        {
            var until = Now() + wait;
            while (_tasks.Any(t => t.Status == BoardStatus.Doing) && Now() < until)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add(tcs);
                await Task.WhenAny(tcs.Task, Task.Delay(until - Now()));
                _waiters.Remove(tcs);
            }
        }
        return Describe();
    }

    public string Describe()
    {
        if (_tasks.Count == 0) return Loc.T("board.empty");
        var sb = new StringBuilder(Loc.F("board.head", _tasks.Count, Open));
        foreach (var t in _tasks)
        {
            sb.Append('\n').Append(t.Id).Append(" · ").Append(StatusText(t.Status)).Append(t.Unconfirmed ? " " + Loc.T("board.unconfirmed") : "").Append(" · ").Append(t.Title);
            if (t.AssigneeTitle is not null) sb.Append(" · ").Append(Loc.F("board.assignee", t.AssigneeTitle));
            if (t.After.Count > 0 && t.Status != BoardStatus.Done) sb.Append('\n').Append("  ").Append(AfterText(t));
            if (UsageText(t) is { } usage) sb.Append('\n').Append("  ").Append(usage);
            if (QueueText(t) is { } queued) sb.Append('\n').Append("  ").Append(queued);
            if (t.Branch is not null) sb.Append('\n').Append("  ").Append(t.WorktreeRemoved ? Loc.F("board.worktreeGone", t.Branch) : Loc.F("board.worktreeLine", t.Folder ?? "", t.Branch));
            if (MergeText(t) is { } merged) sb.Append('\n').Append("  ").Append(merged);
            if (t.Detail.Length > 0) sb.Append('\n').Append("  ").Append(Loc.T("board.detail")).Append(' ').Append(t.Detail.Replace("\n", "\n  "));
            if (t.Result is not null) sb.Append('\n').Append("  ").Append(Loc.T("board.result")).Append(' ').Append(t.Result.Replace("\n", "\n  "));
            if (t.VerifyNote is not null) sb.Append('\n').Append("  ").Append(Loc.T("board.verifyLabel")).Append(' ').Append(t.VerifyNote.Replace("\n", "\n  "));
            else if (t.VerifyCommands.Count > 0 && t.Status != BoardStatus.Done) sb.Append('\n').Append("  ").Append(Loc.T("board.verifyLabel")).Append(' ').Append(string.Join(" · ", t.VerifyCommands));
        }
        return sb.ToString();
    }

    /// <param name="wait">받는 세션이 바쁘면 실패하지 말고, 빌 때 앱이 맡기도록 예약한다.</param>
    private async Task<(string, bool)> AssignAsync(Session from, string id, string session, SessionRelay.Confirm confirm, bool wait = false)
    {
        if (Find(id) is not { } task) return (Loc.F("board.unknown", id), true);
        if (task.Status == BoardStatus.Doing) return (Loc.F("board.alreadyDoing", task.Id, task.AssigneeTitle ?? ""), true);
        if (task.Status == BoardStatus.Done) return (Loc.F("board.alreadyDone", task.Id), true);
        var target = _relay.Find(session);
        var folder = target?.WorkingDirectory;
        var verify = folder is null ? null : await RepoCommand(folder);
        var message = Message(task, verify);
        var pending = Pending(task);
        if (target is not null && (pending.Count > 0 || (wait && !_relay.CanReceive(target))))
            return await QueueAsync(from, task, target, message, confirm, pending);
        var (text, error, request) = await _relay.AskAsync(from, session, message, confirm, Loc.F("board.label", task.Id));
        if (error || request is null) return (text, true);
        StartVerify(task, verify, folder);
        task.Status = BoardStatus.Doing;
        _allDoneSent = false;
        Started(task);
        task.Queue = null;
        task.AssigneeId = request.ToId;
        task.AssigneeTitle = request.ToTitle;
        task.RequestId = request.Id;
        task.Result = null;
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 맡김 {task.Id} → {request.ToId} {request.Id}");
        Save();
        return (Loc.F("board.assigned", task.Id, request.ToTitle, request.Id), false);
    }

    /// <summary>떠 있는 세션에 맡기기를 예약한다. 확인 설정이면 지금 묻는다(앱이 나중에 맡길 때는 묻지 않는다).</summary>
    private async Task<(string, bool)> QueueAsync(Session from, BoardTask task, Session to, string message, SessionRelay.Confirm confirm, IReadOnlyList<BoardTask> pending)
    {
        if (!_relay.Options.SessionTool) return (Loc.T("relay.off"), true);
        if (to.Id == from.Id) return (Loc.T("relay.self"), true);
        if (_relay.Options.SessionToolConfirm && !await confirm(from, to, message + "\n\n" + Loc.T("board.queueConfirmTail"))) return (Loc.T("relay.declined"), true);
        if (!_tasks.Contains(task) || task.Status is BoardStatus.Doing or BoardStatus.Done) return (Loc.F("board.alreadyDoing", task.Id, task.AssigneeTitle ?? ""), true);
        task.Queue = new BoardQueue { FromId = from.Id, FromTitle = from.Title, Session = to.Id, SessionTitle = to.Title, Approved = true, QueuedAt = Now() };
        if (task.Status == BoardStatus.Blocked) task.Status = BoardStatus.Todo;
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 예약 {task.Id} → {to.Id} 앞선 일 {pending.Count}개");
        Save();
        return (pending.Count > 0
            ? Loc.F("board.queuedAfter", task.Id, to.Title, string.Join(", ", pending.Select(p => p.Id)))
            : Loc.F("board.queuedBusy", task.Id, to.Title), false);
    }

    /// <summary>이 일의 작업 트리 · 새 세션을 만들어 맡긴다. 그 세션의 첫 입력이 요청이다. 앞선 일이 남았으면 예약한다.</summary>
    private async Task<(string, bool)> AssignNewAsync(Session from, string id, string agent)
    {
        if (Find(id) is not { } task) return (Loc.F("board.unknown", id), true);
        if (task.Status == BoardStatus.Doing) return (Loc.F("board.alreadyDoing", task.Id, task.AssigneeTitle ?? ""), true);
        if (task.Status == BoardStatus.Done) return (Loc.F("board.alreadyDone", task.Id), true);
        if (Spawn is null) return (Loc.T("board.worktreeOff"), true);
        if (_relay.CheckReserve(from) is { } refused && Pending(task).Count == 0) return (refused, true);
        // 작업 트리는 맡기는 세션의 저장소에 생기므로 기본 검증 명령도 그 저장소의 것이다.
        var verify = await RepoCommand(from.WorkingDirectory);
        var message = Message(task, verify);
        agent = agent.Trim().ToLowerInvariant();
        if (Pending(task) is { Count: > 0 } pending)
        {
            if (!_relay.Options.SessionTool) return (Loc.T("relay.off"), true);
            if (_relay.Options.SessionToolConfirm && ConfirmQueuedSpawn is { } ask && !await ask(from, task, agent, message)) return (Loc.T("relay.declined"), true);
            if (!_tasks.Contains(task) || task.Status is BoardStatus.Doing or BoardStatus.Done) return (Loc.F("board.alreadyDoing", task.Id, task.AssigneeTitle ?? ""), true);
            task.Queue = new BoardQueue { FromId = from.Id, FromTitle = from.Title, Agent = agent, Approved = true, QueuedAt = Now() };
            if (task.Status == BoardStatus.Blocked) task.Status = BoardStatus.Todo;
            task.UpdatedAt = Now();
            AppLog.Info($"작업판 예약(작업 트리) {task.Id} {agent} 앞선 일 {pending.Count}개");
            Save();
            return (Loc.F("board.queuedNew", task.Id, agent, string.Join(", ", pending.Select(p => p.Id))), false);
        }
        // 앞선 일 하나만 작업 트리 브랜치를 남겼으면 그 브랜치에서 시작한다(그 커밋을 이어서 쓰게).
        var bases = task.After.Select(Find).OfType<BoardTask>().Where(p => p.HasWorktree && p.Branch is not null).ToList();
        task.StartBranch = bases.Count == 1 ? bases[0].Branch : null;
        RelayRequest? request = null;
        string? refusal = null;
        (BoardSpawn? spawn, string? error) = (null, null);
        try
        {
            (spawn, error) = await Spawn(from, task, agent, message, (session, branch) =>
            {
                var tail = Loc.F("board.worktreeTail", branch) + (task.StartBranch is { } start ? "\n" + Loc.F("board.startedFrom", start) : "");
                var (text, failed, r) = _relay.Reserve(from, session, message + "\n\n" + tail, Loc.F("board.label", task.Id));
                if (failed || r is null) { refusal = text; return null; }
                request = r;
                return text;
            });
        }
        finally
        {
            task.StartBranch = null;
        }
        if (spawn is null || request is null) return (refusal ?? error ?? Loc.T("board.worktreeOff"), true);
        task.Queue = null;
        task.Status = BoardStatus.Doing;
        _allDoneSent = false;
        Started(task);
        task.AssigneeId = spawn.Session.Id;
        task.AssigneeTitle = spawn.Session.Title;
        task.RequestId = request.Id;
        task.Result = null;
        task.Root = spawn.Root;
        task.Folder = spawn.Folder;
        task.Branch = spawn.Branch;
        task.WorktreeRemoved = false;
        StartVerify(task, verify, spawn.Folder);
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 맡김(작업 트리) {task.Id} → {spawn.Session.Id} {spawn.Branch} {request.Id}");
        Save();
        return (Loc.F("board.assignedNew", task.Id, spawn.Session.Title, spawn.Branch, request.Id), false);
    }

    /// <summary>작업 트리가 떠 있는(지우지 않은) 일 가운데 아직 진행 중인 것의 수.</summary>
    public int OpenWorktrees => _tasks.Count(t => t.HasWorktree && t.Status == BoardStatus.Doing);

    public BoardTask? Get(string id) => Find(id);

    public void MarkWorktreeRemoved(string id)
    {
        if (Find(id) is not { } task) return;
        task.WorktreeRemoved = true;
        task.UpdatedAt = Now();
        Save();
    }

    /// <summary>합친 일을 적는다(합침 · 이미 들어 있음).</summary>
    public void MarkMerged(IEnumerable<string> ids, string into)
    {
        foreach (var id in ids)
            if (Find(id) is { } task)
            {
                task.MergedAt = Now();
                task.MergedInto = into;
                task.MergeNote = null;
                task.UpdatedAt = Now();
            }
        Save();
    }

    /// <summary>합치기를 되돌렸다.</summary>
    public void UnmarkMerged(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            if (Find(id) is { } task)
            {
                task.MergedAt = null;
                task.MergedInto = null;
                task.UpdatedAt = Now();
            }
        Save();
    }

    /// <summary>합치다 막힌 까닭을 적는다(null 이면 지운다).</summary>
    public void SetMergeNote(string id, string? note)
    {
        if (Find(id) is not { } task) return;
        task.MergeNote = note;
        task.UpdatedAt = Now();
        Save();
    }

    public (string, bool) Update(string id, string status, string note)
    {
        if (Find(id) is not { } task) return (Loc.F("board.unknown", id), true);
        if (ParseStatus(status) is not { } s) return (Loc.T("board.badStatus"), true);
        note = SessionRelay.Clean(note);
        if (note.Length > MaxDetailChars) return (Loc.F("board.tooLong", MaxDetailChars), true);
        task.Status = s;
        // 끝남으로 바꾸는 것이 확인이다(사람 · 나눈 세션).
        task.Unconfirmed = false;
        if (note.Length > 0) task.Result = note;
        // 상태를 손으로 바꾸면 맡기기 예약은 거둔다(다시 맡기려면 board_assign).
        task.Queue = null;
        // 다시 할 일로 돌리면 맡긴 것을 잊는다(다른 세션에 다시 맡길 수 있게).
        if (s == BoardStatus.Todo) { task.AssigneeId = null; task.AssigneeTitle = null; task.RequestId = null; StartVerify(task, null, null); task.StartedAt = task.FinishedAt = null; task.Tokens = null; task.Nudged = false; }
        else if (s == BoardStatus.Doing) { task.StartedAt ??= Now(); task.FinishedAt = null; }
        else if (task.StartedAt is not null) task.FinishedAt ??= Now();
        task.UpdatedAt = Now();
        Save();
        if (s == BoardStatus.Done) Kick();
        return (Loc.F("board.updated", task.Id, StatusText(s)), false);
    }

    // ── 사람의 몫(창) ──

    public void Remove(string id) => RemoveWhere(t => t.Id == id);

    /// <summary>끝난 일(끝남 · 막힘)을 지운다.</summary>
    public int ClearFinished() => RemoveWhere(t => t.Status is BoardStatus.Done or BoardStatus.Blocked);

    public void Clear() => RemoveWhere(_ => true, always: true);

    /// <summary>
    /// 일을 지운다. 남은 일의 앞선 일 목록에서도 뺀다: 끝난 일이었으면 조용히, 끝나지 않은 일이었으면
    /// 그 일을 기다리던 예약을 거두고 까닭을 적는다(사람이 보고 다시 맡긴다).
    /// </summary>
    private int RemoveWhere(Predicate<BoardTask> match, bool always = false)
    {
        var gone = _tasks.Where(t => match(t)).ToList();
        if (gone.Count == 0 && !always) return 0;
        _tasks.RemoveAll(match);
        foreach (var t in _tasks)
        {
            var lost = gone.Where(g => t.After.Contains(g.Id)).ToList();
            if (lost.Count == 0) continue;
            t.After.RemoveAll(a => lost.Any(g => g.Id == a));
            var unfinished = lost.Where(g => g.Status != BoardStatus.Done).Select(g => g.Id).ToList();
            if (unfinished.Count > 0 && t.Queue is not null && t.Status == BoardStatus.Todo)
                Cancel(t, Loc.F("board.queueAfterRemoved", string.Join(", ", unfinished)));
        }
        Save();
        if (gone.Any(g => g.Status == BoardStatus.Done)) Kick();
        return gone.Count;
    }

    // ── 맡기기 예약 ──

    private bool _pumping;

    /// <summary>예약된 일 가운데 맡길 수 있게 된 것을 맡긴다. 앱이 몇 초마다, 그리고 일이 끝날 때마다 부른다.</summary>
    public async Task PumpAsync()
    {
        if (_pumping) return;
        _pumping = true;
        try
        {
            foreach (var task in _tasks.Where(t => t.Queue is not null && t.Status == BoardStatus.Todo).ToList())
            {
                if (task.Queue is not { } q || !_tasks.Contains(task) || task.Status != BoardStatus.Todo || Pending(task).Count > 0) continue;
                if (_relay.Find(q.FromId) is not { } from) { Cancel(task, Loc.F("board.queueFromGone", q.FromTitle)); continue; }
                // 시간당 횟수가 찼으면 다음 차례에.
                if (_relay.Quota(from).Wait > TimeSpan.Zero) continue;
                if (q.Agent is { } agent)
                {
                    if (OpenWorktrees >= DelegateOptions.BoardMaxWorktrees) continue;
                    AppLog.Info($"작업판 자동 맡김 {task.Id} → 새 {agent} 세션");
                    var (text, error) = await AssignNewAsync(from, task.Id, agent);
                    if (error && task.Queue == q && task.Status == BoardStatus.Todo) Cancel(task, Loc.F("board.queueFailed", text));
                    else if (!error) Raise(BoardEventKind.AutoAssigned, task);
                    continue;
                }
                if (q.Session is not { } key || _relay.Find(key) is not { } to) { Cancel(task, Loc.F("board.queueTargetGone", q.SessionTitle ?? q.Session ?? "")); continue; }
                if (!_relay.CanReceive(to)) continue;
                AppLog.Info($"작업판 자동 맡김 {task.Id} → {to.Id}");
                var (said, failed) = await AssignAsync(from, task.Id, to.Id, (_, _, _) => Task.FromResult(q.Approved));
                // 그 사이 받는 쪽이 바빠졌으면 다음 차례에 다시 본다.
                if (failed && task.Queue == q && task.Status == BoardStatus.Todo && _relay.CanReceive(to)) Cancel(task, Loc.F("board.queueFailed", said));
                else if (!failed) Raise(BoardEventKind.AutoAssigned, task);
            }
        }
        finally
        {
            _pumping = false;
        }
    }

    /// <summary>일이 끝났으니 예약을 곧 살핀다.</summary>
    private void Kick()
    {
        if (HasQueued) _ = PumpAsync();
    }

    private void Cancel(BoardTask task, string why)
    {
        task.Queue = null;
        task.Result = why;
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 예약 거둠 {task.Id}: {why}");
        Save();
    }

    public string AfterText(BoardTask t) => Loc.F("board.afterLine",
        string.Join(", ", t.After.Select(a => Find(a) is { } p ? $"{p.Id}({StatusText(p.Status)})" : a)));

    public string? QueueText(BoardTask t)
    {
        if (t.Queue is not { } q || t.Status != BoardStatus.Todo) return null;
        var who = q.Agent is { } agent ? Loc.F("board.queueNewTarget", agent) : q.SessionTitle ?? q.Session ?? "";
        var pending = Pending(t);
        if (pending.Where(p => p.Unconfirmed).Select(p => p.Id).ToList() is { Count: > 0 } unconfirmed)
            return Loc.F("board.queueUnconfirmed", who, string.Join(", ", unconfirmed));
        if (pending.Any(p => p.Status == BoardStatus.Blocked))
            return Loc.F("board.queueStuck", who, string.Join(", ", pending.Where(p => p.Status == BoardStatus.Blocked).Select(p => p.Id)));
        return pending.Count > 0 ? Loc.F("board.queueWaitAfter", who) : Loc.F("board.queueWaitFree", who);
    }

    // ── 맡긴 요청이 끝났을 때 ──

    private void OnSettled(RelayRequest request)
    {
        // 답이 턴 끝보다 늦게 오면(이미 "답 없이 끝남") 답으로 고쳐 적는다.
        if (_tasks.FirstOrDefault(t => t.RequestId == request.Id && (t.Status == BoardStatus.Doing || request.Answer is not null)) is not { } task) return;
        if (task.Verifying)
        {
            // 검증하는 사이 늦게 온 답. 결과만 고쳐 적고 판정은 검증에 맡긴다.
            if (request.Answer is { } late) { task.Result = late; Save(); }
            return;
        }
        if (task.Status == BoardStatus.Doing && task.VerifyCommands is { Count: > 0 } commands && task.VerifyFolder is { } folder && !request.Gone && !request.Failed)
        {
            task.Verifying = true;
            task.Result = request.Answer ?? Loc.F("board.noAnswer", request.ToTitle);
            task.VerifyNote = Loc.F("board.verifyWaiting", string.Join(" · ", commands));
            task.UpdatedAt = Now();
            Save();
            _ = VerifyAsync(task, request, commands, folder);
            return;
        }
        var wasDoing = task.Status == BoardStatus.Doing;
        if (request.Answer is null && !request.Gone && !request.Failed && wasDoing && !task.Nudged && Awaited(task))
        {
            // 답 없이 턴만 끝났는데 뒤의 일이 이 결과를 기다린다. 확인 없이 넘기지 않고 같은 세션에 답을 한 번 청한다.
            task.Nudged = true;
            task.Result = Loc.F("board.noAnswer", request.ToTitle);
            task.UpdatedAt = Now();
            Save();
            _ = NudgeAsync(task, request);
            return;
        }
        if (request.Answer is { } answer)
        {
            task.Status = BoardStatus.Done;
            task.Result = answer;
            task.Unconfirmed = false;
        }
        else if (request.Gone)
        {
            task.Status = BoardStatus.Blocked;
            task.Result = Loc.F("board.gone", request.ToTitle);
        }
        else
        {
            // 답 없이 턴만 끝났다. 일은 했을 수 있으니 끝남으로 두고 그 사실을 적는다(필요하면 다시 맡긴다).
            // 확인되지 않았으므로 뒤의 일은 풀지 않는다.
            task.Status = request.Failed ? BoardStatus.Blocked : BoardStatus.Done;
            task.Unconfirmed = !request.Failed;
            task.Result = Loc.F(request.Failed ? "board.failed" : "board.noAnswer", request.ToTitle);
        }
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 {task.Id} {task.Status}");
        Save();
        if (task.Status == BoardStatus.Done) Kick();
        // 늦게 온 답을 고쳐 적은 것이면(이미 끝났던 일) 다시 알리지 않는다.
        if (wasDoing) Finish(task, task.Status == BoardStatus.Done ? BoardEventKind.Done : BoardEventKind.Blocked);
    }

    /// <summary>답 없이 턴을 마친 세션에 답을 청한다. 넣지 못하면 확인 안 된 끝남으로 둔다.</summary>
    private async Task NudgeAsync(BoardTask task, RelayRequest request)
    {
        await WaitIdleAsync(task.AssigneeId);
        if (!Current(task, request)) return;
        if (task.AssigneeId is { } id && _relay.Find(id) is { } session && _relay.CanReceive(session)
            && await _relay.SendAsync(request.FromId, session, Loc.F("board.nudgeMessage", task.Title),
                Loc.F("board.label", task.Id) + " · " + Loc.T("board.nudgeHead")) is { } again && Current(task, request))
        {
            task.RequestId = again.Id;
            task.UpdatedAt = Now();
            AppLog.Info($"작업판 답 청함 {task.Id} → {session.Id} {again.Id}");
            Save();
            return;
        }
        if (!Current(task, request)) return;
        task.Status = BoardStatus.Done;
        task.Unconfirmed = true;
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 {task.Id} Done(확인 안 됨)");
        Save();
        Finish(task, BoardEventKind.Done);
    }

    // ── 검증 ──

    private async Task<string?> RepoCommand(string folder)
    {
        try { return await RepoVerify(folder); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return null; }
    }

    private string Message(BoardTask task, string? repo)
    {
        var commands = new[] { repo, task.Verify }.OfType<string>().Distinct().ToList();
        var limit = TokenLimit?.Invoke() ?? 0;
        return task.Title + (task.Detail.Length > 0 ? "\n\n" + task.Detail : "")
            + (commands.Count == 0 ? "" : "\n\n" + Loc.F("board.verifyLine", string.Join("`, `", commands)))
            + (limit > 0 ? "\n\n" + Loc.F("board.tokenLimitLine", limit.ToString("N0")) : "");
    }

    private static void StartVerify(BoardTask task, string? command, string? folder)
    {
        task.VerifyCommand = command;
        task.VerifyFolder = folder;
        task.Retries = 0;
        task.Verifying = false;
        task.VerifyNote = null;
    }

    /// <summary>
    /// 맡은 세션이 답했다(또는 답 없이 턴을 마쳤다). 턴이 끝나기를 기다렸다가 그 일의 폴더에서 검증 명령을 돌린다.
    /// 통과하면 끝남. 실패하면 출력 끝을 붙여 같은 세션에 다시 맡기고(설정한 횟수까지), 다 쓰면 막힘.
    /// </summary>
    private async Task VerifyAsync(BoardTask task, RelayRequest request, IReadOnlyList<string> commands, string folder)
    {
        await WaitIdleAsync(task.AssigneeId);
        if (!Current(task, request)) { task.Verifying = false; return; }
        AppLog.Info($"작업판 검증 {task.Id} {folder} {commands.Count}개");
        // 차례로 돌리고 처음 실패한 것에서 멈춘다.
        var command = commands[0];
        var result = new VerifyResult(true, 0, false, "");
        foreach (var c in commands)
        {
            command = c;
            task.VerifyNote = Loc.F("board.verifying", c);
            Save();
            try { result = await RunVerify(folder, c); }
            catch (Exception ex) when (ex is not OperationCanceledException) { result = new VerifyResult(false, -1, false, ex.Message); }
            if (!Current(task, request)) { task.Verifying = false; return; }
            if (!result.Passed) break;
        }
        if (result.Passed) command = string.Join(" · ", commands);
        var why = result.TimedOut ? Loc.T("board.verifyTimeout") : Loc.F("board.verifyExit", result.ExitCode);
        AppLog.Info($"작업판 검증 {task.Id} {(result.Passed ? "통과" : "실패 " + why)}");
        if (result.Passed)
        {
            task.Verifying = false;
            task.Status = BoardStatus.Done;
            task.Unconfirmed = false;
            task.VerifyNote = task.Retries == 0 ? Loc.F("board.verifyPassed", command) : Loc.F("board.verifyPassedAfter", command, task.Retries);
            task.UpdatedAt = Now();
            Save();
            Kick();
            Finish(task, BoardEventKind.Done);
            return;
        }
        var max = Math.Max(0, VerifyRetries());
        if (task.Retries < max && task.AssigneeId is { } id && _relay.Find(id) is { } session)
        {
            if (!_relay.CanReceive(session)) await WaitIdleAsync(id);
            var tail = result.Output.Length > 2000 ? "…\n" + result.Output[^2000..] : result.Output;
            var again = _relay.CanReceive(session)
                ? await _relay.SendAsync(request.FromId, session, Loc.F("board.verifyRetryMessage", command, why, tail.Length > 0 ? tail : "-", task.Title),
                    Loc.F("board.label", task.Id) + " · " + Loc.T("board.verifyHead"))
                : null;
            if (again is not null && Current(task, request))
            {
                task.Retries++;
                task.Verifying = false;
                task.RequestId = again.Id;
                AppLog.Info($"작업판 다시 맡김 {task.Id} → {session.Id} {again.Id} {task.Retries}/{max} 출력 {tail.Length}자");
                task.VerifyNote = Loc.F("board.verifyRetry", command, why, task.Retries, max);
                task.UpdatedAt = Now();
                Save();
                Raise(BoardEventKind.Retry, task);
                return;
            }
        }
        task.Verifying = false;
        task.Status = BoardStatus.Blocked;
        var output = result.Output.Length > 1500 ? "…\n" + result.Output[^1500..] : result.Output;
        task.VerifyNote = Loc.F("board.verifyFailed", command, why, task.Retries) + (output.Length > 0 ? "\n" + output : "");
        task.UpdatedAt = Now();
        Save();
        Finish(task, BoardEventKind.Blocked);
    }

    /// <summary>
    /// 막힘이거나 확인 전인 일을 맡았던 세션에 다시 맡긴다(사람이 Slack 에서). 지난 결과 끝을 붙이고, 시간 · 토큰 · 검증 횟수는 새로 센다.
    /// 세션이 없거나 바쁘면 그 까닭을 돌려준다.
    /// </summary>
    /// <param name="fromId">보낸 쪽(세션이 아님). 답은 판이 받는다.</param>
    public async Task<(string Text, bool IsError)> RetryAsync(string id, string fromId)
    {
        if (Find(id) is not { } task) return (Loc.F("board.unknown", id), true);
        if (task.Status != BoardStatus.Blocked && !task.Unconfirmed) return (Loc.F("board.retryNotBlocked", task.Id), true);
        if (task.AssigneeId is not { } sid || _relay.Find(sid) is not { } session) return (Loc.F("board.retryNoSession", task.Id), true);
        if (!_relay.CanReceive(session)) return (Loc.F("board.retryBusy", task.Id, session.Title), true);
        var previous = task.Result is { Length: > 0 } r ? "\n\n" + Loc.F("board.retryPrevious", r.Length > 1500 ? "…" + r[^1500..] : r) : "";
        var request = await _relay.SendAsync(fromId, session, Message(task, task.VerifyCommand) + previous,
            Loc.F("board.label", task.Id) + " · " + Loc.T("board.retryHead"));
        if (request is null) return (Loc.F("board.retryBusy", task.Id, session.Title), true);
        if (!_tasks.Contains(task)) return (Loc.F("board.unknown", id), true);
        task.Status = BoardStatus.Doing;
        task.RequestId = request.Id;
        task.Retries = 0;
        task.Verifying = false;
        task.VerifyNote = null;
        task.Queue = null;
        task.Result = null;
        Started(task);
        task.UpdatedAt = Now();
        _allDoneSent = false;
        AppLog.Info($"작업판 다시 맡김(사람) {task.Id} → {session.Id} {request.Id}");
        Save();
        return (Loc.F("board.retried", task.Id, session.Title), false);
    }

    private void Started(BoardTask task)
    {
        task.Unconfirmed = false;
        task.Nudged = false;
        task.StartedAt = Now();
        task.FinishedAt = null;
        task.Tokens = null;
    }

    /// <summary>끝남 · 막힘이 되었다. 때를 적고, 셀 수 있으면 턴이 끝나기를 기다려 토큰을 센 뒤 알린다.</summary>
    private void Finish(BoardTask task, BoardEventKind kind)
    {
        task.FinishedAt = Now();
        Save();
        if (MeasureTokens is null || task.StartedAt is null) { Raise(kind, task); return; }
        _ = MeasureThenRaiseAsync(task, kind);
    }

    private async Task MeasureThenRaiseAsync(BoardTask task, BoardEventKind kind)
    {
        var assignee = task.AssigneeId;
        var start = task.StartedAt!.Value;
        // 답은 턴 중간에 온다. 기록이 다 쓰이도록 턴 끝을 기다린다(세션이 없으면 바로).
        await WaitIdleAsync(assignee);
        var end = Now();
        try
        {
            var tokens = await MeasureTokens!(task, start, end);
            // 세는 사이 다시 맡겨졌으면(사람이 todo 로 돌리고 다시 맡김) 버린다.
            if (task.StartedAt == start && task.AssigneeId == assignee) task.Tokens = tokens;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Info($"작업판 토큰 세기 실패 {task.Id}: {ex.Message}");
        }
        if (task.Tokens is { } t) AppLog.Info($"작업판 토큰 {task.Id} 입력 {t.Input} 캐시 {t.CacheRead} 출력 {t.Output}");
        Save();
        Raise(kind, task);
    }

    /// <summary>"걸린 시간 12분 3초 · 토큰 입력 1,234 · 출력 56" 한 줄. 맡긴 적이 없으면 null.</summary>
    public string? UsageText(BoardTask t) => UsageLine(t, Now());

    public static string? UsageLine(BoardTask t, DateTimeOffset now)
    {
        if (t.Elapsed(now) is not { } elapsed) return null;
        var text = Loc.F(t.FinishedAt is null ? "board.elapsedSoFar" : "board.elapsed", DurationText(elapsed));
        if (t.Tokens is { } tokens) text += " · " + Loc.T("board.tokens") + " " + TokensText(tokens);
        return text;
    }

    public static string TokensText(Usage.TaskTokens t) =>
        Usage.TaskUsage.Format(t, Loc.T("board.tokensIn"), Loc.T("board.tokensCache"), Loc.T("board.tokensOut"));

    public static string DurationText(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        if (d.TotalHours >= 1) return Loc.F("board.durationHours", (int)d.TotalHours, d.Minutes);
        if (d.TotalMinutes >= 1) return Loc.F("board.durationMinutes", (int)d.TotalMinutes, d.Seconds);
        return Loc.F("board.durationSeconds", Math.Max(0, (int)d.TotalSeconds));
    }

    /// <summary>판 전체: 끝난 일의 시간 합과 토큰 합. 모두 끝남 알림 · 창 머리에 쓴다.</summary>
    public (TimeSpan Time, Usage.TaskTokens? Tokens) Totals()
    {
        var time = TimeSpan.Zero;
        Usage.TaskTokens? tokens = null;
        foreach (var t in _tasks)
        {
            if (t.FinishedAt is not null && t.Elapsed(Now()) is { } e) time += e;
            if (t.Tokens is { } k) tokens = tokens is null ? k : tokens + k;
        }
        return (time, tokens);
    }

    /// <summary>검증하는 사이 사람이 일을 지우거나 상태를 바꾸지 않았는지.</summary>
    private bool Current(BoardTask task, RelayRequest request) =>
        _tasks.Contains(task) && task.RequestId == request.Id && task.Status == BoardStatus.Doing;

    /// <summary>세션이 입력을 기다릴 때까지(턴 끝) 기다린다. 세션이 없거나 시간이 지나면 그냥 돌아온다.</summary>
    private async Task WaitIdleAsync(string? sessionId)
    {
        var until = DateTimeOffset.UtcNow + IdleWait;
        while (sessionId is not null && _relay.Find(sessionId) is { } s && !_relay.CanReceive(s) && DateTimeOffset.UtcNow < until)
            await Task.Delay(500);
    }

    // ── 안쪽 ──

    public static string StatusText(BoardStatus s) => Loc.T(s switch
    {
        BoardStatus.Doing => "board.status.doing",
        BoardStatus.Done => "board.status.done",
        BoardStatus.Blocked => "board.status.blocked",
        _ => "board.status.todo",
    });

    public static BoardStatus? ParseStatus(string text) => text.Trim().ToLowerInvariant() switch
    {
        "todo" or "할일" or "할 일" => BoardStatus.Todo,
        "doing" or "진행" or "진행 중" => BoardStatus.Doing,
        "done" or "끝남" or "완료" => BoardStatus.Done,
        "blocked" or "막힘" => BoardStatus.Blocked,
        _ => null,
    };

    private BoardTask? Find(string id) => _tasks.FirstOrDefault(t => string.Equals(t.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    private string NewId()
    {
        string id;
        do id = "t-" + Guid.NewGuid().ToString("N")[..4]; while (_tasks.Any(t => t.Id == id));
        return id;
    }

    private static string Text(JsonObject arguments, string name, int max)
    {
        if (arguments[name] is not JsonValue v || !v.TryGetValue<string>(out var s)) return "";
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }

    private static bool Flag(JsonObject arguments, string name) =>
        arguments[name] is JsonValue v && ((v.TryGetValue<bool>(out var b) && b) || (v.TryGetValue<string>(out var s) && s.Trim().ToLowerInvariant() is "true" or "yes" or "1"));

    private static TimeSpan Wait(JsonObject arguments) =>
        arguments["wait_seconds"] is JsonValue v && v.TryGetValue<int>(out var n) ? TimeSpan.FromSeconds(Math.Clamp(n, 0, MaxWaitSeconds)) : TimeSpan.Zero;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private void Load()
    {
        if (_file is null || !File.Exists(_file)) return;
        try
        {
            var tasks = JsonSerializer.Deserialize<List<BoardTask>>(File.ReadAllText(_file)) ?? [];
            // 앱이 꺼지면 맡긴 요청의 답을 받을 길이 없다. 진행 중이던 것은 막힘으로 둔다.
            foreach (var t in tasks.Where(t => t.Status == BoardStatus.Doing))
            {
                t.Verifying = false;
                t.Status = BoardStatus.Blocked;
                t.Result = Loc.T("board.restarted");
            }
            _tasks.AddRange(tasks.Take(MaxTasks));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            AppLog.Error("작업판을 읽지 못했습니다", ex);
        }
    }

    private void Save()
    {
        foreach (var w in _waiters.ToList()) w.TrySetResult();
        Changed?.Invoke();
        if (_file is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_tasks, Json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("작업판을 저장하지 못했습니다", ex);
        }
    }
}
