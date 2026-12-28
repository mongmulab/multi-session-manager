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
}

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

    private readonly SessionRelay _relay;
    private readonly string? _file;
    private readonly List<BoardTask> _tasks = [];
    private readonly List<TaskCompletionSource> _waiters = [];

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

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

    public int Open => _tasks.Count(t => t.Status is BoardStatus.Todo or BoardStatus.Doing);

    public async Task<(string Text, bool IsError)> HandleAsync(Session from, string tool, JsonObject arguments, SessionRelay.Confirm confirm)
    {
        try
        {
            return tool switch
            {
                AddTool => Add(from.Title, Text(arguments, "title", MaxTitleChars + 1), Text(arguments, "detail", MaxDetailChars + 1)),
                ListTool => (await ListAsync(Wait(arguments)), false),
                AssignTool => await AssignAsync(from, Text(arguments, "task_id", 50), Text(arguments, "session", 200), confirm),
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

    public (string, bool) Add(string by, string title, string detail)
    {
        title = SessionRelay.Clean(title).Replace('\n', ' ');
        detail = SessionRelay.Clean(detail);
        if (title.Length == 0) return (Loc.T("board.needTitle"), true);
        if (title.Length > MaxTitleChars) return (Loc.F("board.tooLong", MaxTitleChars), true);
        if (detail.Length > MaxDetailChars) return (Loc.F("board.tooLong", MaxDetailChars), true);
        if (_tasks.Count >= MaxTasks) return (Loc.F("board.full", MaxTasks), true);
        var task = new BoardTask
        {
            Id = NewId(), Title = title, Detail = detail, CreatedBy = by, CreatedAt = Now(), UpdatedAt = Now(),
        };
        _tasks.Add(task);
        AppLog.Info($"작업판 추가 {task.Id} {title.Length}자");
        Save();
        return (Loc.F("board.added", task.Id), false);
    }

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
            sb.Append('\n').Append(t.Id).Append(" · ").Append(StatusText(t.Status)).Append(" · ").Append(t.Title);
            if (t.AssigneeTitle is not null) sb.Append(" · ").Append(Loc.F("board.assignee", t.AssigneeTitle));
            if (t.Detail.Length > 0) sb.Append('\n').Append("  ").Append(Loc.T("board.detail")).Append(' ').Append(t.Detail.Replace("\n", "\n  "));
            if (t.Result is not null) sb.Append('\n').Append("  ").Append(Loc.T("board.result")).Append(' ').Append(t.Result.Replace("\n", "\n  "));
        }
        return sb.ToString();
    }

    private async Task<(string, bool)> AssignAsync(Session from, string id, string session, SessionRelay.Confirm confirm)
    {
        if (Find(id) is not { } task) return (Loc.F("board.unknown", id), true);
        if (task.Status == BoardStatus.Doing) return (Loc.F("board.alreadyDoing", task.Id, task.AssigneeTitle ?? ""), true);
        if (task.Status == BoardStatus.Done) return (Loc.F("board.alreadyDone", task.Id), true);
        var message = task.Title + (task.Detail.Length > 0 ? "\n\n" + task.Detail : "");
        var (text, error, request) = await _relay.AskAsync(from, session, message, confirm, Loc.F("board.label", task.Id));
        if (error || request is null) return (text, true);
        task.Status = BoardStatus.Doing;
        task.AssigneeId = request.ToId;
        task.AssigneeTitle = request.ToTitle;
        task.RequestId = request.Id;
        task.Result = null;
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 맡김 {task.Id} → {request.ToId} {request.Id}");
        Save();
        return (Loc.F("board.assigned", task.Id, request.ToTitle, request.Id), false);
    }

    public (string, bool) Update(string id, string status, string note)
    {
        if (Find(id) is not { } task) return (Loc.F("board.unknown", id), true);
        if (ParseStatus(status) is not { } s) return (Loc.T("board.badStatus"), true);
        note = SessionRelay.Clean(note);
        if (note.Length > MaxDetailChars) return (Loc.F("board.tooLong", MaxDetailChars), true);
        task.Status = s;
        if (note.Length > 0) task.Result = note;
        // 다시 할 일로 돌리면 맡긴 것을 잊는다(다른 세션에 다시 맡길 수 있게).
        if (s == BoardStatus.Todo) { task.AssigneeId = null; task.AssigneeTitle = null; task.RequestId = null; }
        task.UpdatedAt = Now();
        Save();
        return (Loc.F("board.updated", task.Id, StatusText(s)), false);
    }

    // ── 사람의 몫(창) ──

    public void Remove(string id)
    {
        if (_tasks.RemoveAll(t => t.Id == id) > 0) Save();
    }

    /// <summary>끝난 일(끝남 · 막힘)을 지운다.</summary>
    public int ClearFinished()
    {
        var n = _tasks.RemoveAll(t => t.Status is BoardStatus.Done or BoardStatus.Blocked);
        if (n > 0) Save();
        return n;
    }

    public void Clear()
    {
        _tasks.Clear();
        Save();
    }

    // ── 맡긴 요청이 끝났을 때 ──

    private void OnSettled(RelayRequest request)
    {
        // 답이 턴 끝보다 늦게 오면(이미 "답 없이 끝남") 답으로 고쳐 적는다.
        if (_tasks.FirstOrDefault(t => t.RequestId == request.Id && (t.Status == BoardStatus.Doing || request.Answer is not null)) is not { } task) return;
        if (request.Answer is { } answer)
        {
            task.Status = BoardStatus.Done;
            task.Result = answer;
        }
        else if (request.Gone)
        {
            task.Status = BoardStatus.Blocked;
            task.Result = Loc.F("board.gone", request.ToTitle);
        }
        else
        {
            // 답 없이 턴만 끝났다. 일은 했을 수 있으니 끝남으로 두고 그 사실을 적는다(필요하면 다시 맡긴다).
            task.Status = request.Failed ? BoardStatus.Blocked : BoardStatus.Done;
            task.Result = Loc.F(request.Failed ? "board.failed" : "board.noAnswer", request.ToTitle);
        }
        task.UpdatedAt = Now();
        AppLog.Info($"작업판 {task.Id} {task.Status}");
        Save();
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
