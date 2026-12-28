using System.Text;
using System.Text.Json.Nodes;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Delegation;

/// <summary>세션끼리 넘긴 요청 하나.</summary>
public sealed class RelayRequest
{
    public required string Id { get; init; }
    public required string FromId { get; init; }
    public required string ToId { get; init; }
    public required string ToTitle { get; init; }
    public required string Message { get; init; }
    public DateTimeOffset SentAt { get; init; }
    public string? Answer { get; set; }
    /// <summary>받은 세션의 턴이 끝났다(답을 보냈든 안 보냈든).</summary>
    public bool TurnEnded { get; set; }
    /// <summary>받은 세션의 턴이 오류로 끝났다.</summary>
    public bool Failed { get; set; }
    /// <summary>받은 세션이 닫혔거나 다시 시작했다.</summary>
    public bool Gone { get; set; }
    /// <summary>아직 뜨지 않은 새 세션의 첫 입력으로 준 요청(<see cref="SessionRelay.Reserve"/>). 그 세션이 처음 뜰 때 지우지 않는다.</summary>
    public bool AwaitingStart { get; set; }
    public bool Settled => Answer is not null || TurnEnded || Gone;
}

/// <summary>
/// 세션 안의 에이전트가 다른 세션에 일을 넘기고 답을 받는다(MCP 도구 list_sessions · ask_session · answer_request · get_answer).
/// 넘길 글은 받는 세션의 입력칸에 붙여 넣어 보낸다(사람이 친 것과 같은 길, 화면에 그대로 보인다).
/// 받는 세션이 입력을 기다릴 때만 넣고, 바쁘면 거절한다. 그래서 서로 기다리며 멈추는 일이 생기지 않는다
/// (답을 기다리는 세션은 작업 중이라 다른 요청을 받지 않는다).
/// </summary>
public sealed class SessionRelay
{
    public const string ListTool = "list_sessions";
    public const string AskTool = "ask_session";
    public const string AnswerTool = "answer_request";
    public const string GetTool = "get_answer";

    public static readonly string[] Tools = [ListTool, AskTool, AnswerTool, GetTool];

    public const int MaxMessageChars = 4000;
    public const int MaxAnswerChars = 8000;
    public const int MaxWaitSeconds = 600;

    /// <summary>받은 세션의 턴이 끝난 뒤 답(answer_request)을 조금 더 기다린다. 도구 호출과 Stop Hook 이 엇갈려 올 수 있다.</summary>
    public static readonly TimeSpan AnswerGrace = TimeSpan.FromSeconds(3);

    private readonly Func<AppSettings> _settings;
    private readonly Func<IReadOnlyList<Session>> _sessions;
    private readonly Func<Session, bool> _canReceive;
    private readonly Func<Session, string, Task<bool>> _deliver;
    private readonly Func<Session, bool> _isRunning;
    private readonly Dictionary<string, RelayRequest> _requests = [];
    private readonly Dictionary<string, List<DateTimeOffset>> _sent = [];
    private readonly Dictionary<string, List<TaskCompletionSource>> _waiters = [];

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    /// <summary>세션의 CLI 가 한도에 가까우면 그 설명. 목록에 붙이고, 그 세션에는 넘기지 않는다.</summary>
    public Func<Session, string?> LimitNote { get; set; } = _ => null;

    /// <summary>사람에게 묻는다. 보내도 되면 true.</summary>
    public delegate Task<bool> Confirm(Session from, Session to, string message);

    /// <summary>요청을 넣었다(상태줄 표시용).</summary>
    public event Action<Session, Session, RelayRequest>? Sent;

    /// <summary>요청이 끝났다(답 · 답 없이 턴 끝 · 받는 세션 닫힘). 작업판이 듣는다.</summary>
    public event Action<RelayRequest>? Settled;

    /// <param name="canReceive">이 세션에 지금 글을 넣어도 되는지(입력 대기 · 쓰던 글 없음 · 자동 반복 아님).</param>
    /// <param name="deliver">글을 입력칸에 넣고 보낸다. 넣었으면 true.</param>
    /// <param name="isRunning">프로세스가 떠 있는지. 기본은 <see cref="SessionStatus.Running"/>(시험에서 바꾼다).</param>
    public SessionRelay(Func<AppSettings> settings, Func<IReadOnlyList<Session>> sessions, Func<Session, bool> canReceive, Func<Session, string, Task<bool>> deliver,
        Func<Session, bool>? isRunning = null)
    {
        _isRunning = isRunning ?? (s => s.Status == SessionStatus.Running);
        _settings = settings;
        _sessions = sessions;
        _canReceive = canReceive;
        _deliver = deliver;
    }

    private DelegateOptions Options => _settings().Delegate;

    public static bool Handles(string tool) => Tools.Contains(tool);

    public async Task<(string Text, bool IsError)> HandleAsync(Session from, string tool, JsonObject arguments, Confirm confirm)
    {
        if (!Options.SessionTool) return (Loc.T("relay.off"), true);
        try
        {
            return tool switch
            {
                ListTool => (List(from), false),
                AskTool => Drop(await AskAsync(from, Text(arguments, "session", 200), Text(arguments, "message", MaxMessageChars + 1), confirm)),
                AnswerTool => Answer(from, Text(arguments, "request_id", 100), Text(arguments, "answer", MaxAnswerChars + 1)),
                GetTool => await GetAsync(from, Text(arguments, "request_id", 100), Wait(arguments)),
                _ => ("Unknown tool: " + tool, true),
            };
        }
        catch (FormatException ex)
        {
            return (ex.Message, true);
        }
    }

    private static string Text(JsonObject arguments, string name, int max)
    {
        if (arguments[name] is not JsonValue v || !v.TryGetValue<string>(out var s)) return "";
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }

    private static TimeSpan Wait(JsonObject arguments) =>
        arguments["wait_seconds"] is JsonValue v && v.TryGetValue<int>(out var n) ? TimeSpan.FromSeconds(Math.Clamp(n, 0, MaxWaitSeconds)) : TimeSpan.Zero;

    // ── list_sessions ──

    private string List(Session from)
    {
        var lines = new StringBuilder();
        foreach (var s in _sessions())
        {
            if (!_isRunning(s)) continue;
            var state = s.Id == from.Id ? Loc.T("relay.state.self") : _canReceive(s) ? Loc.T("relay.state.ready") : Loc.T("relay.state.busy");
            lines.Append(s.Id).Append(" · ").Append(OneLine(s.Title)).Append(" · ").Append(s.AgentLabel).Append(" · ").Append(state)
                .Append(" · ").Append(s.WorkingDirectory);
            if (s.Id != from.Id && LimitNote(s) is { } note) lines.Append(" · ").Append(note);
            lines.Append('\n');
        }
        return lines.Length == 0 ? Loc.T("relay.noSessions") : Loc.T("relay.listHead") + "\n" + lines.ToString().TrimEnd();
    }

    private static string OneLine(string s) => s.Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>id 로, 없으면 제목(대소문자 무시)이 하나뿐일 때 찾는다.</summary>
    public Session? Find(string key)
    {
        var all = _sessions();
        if (all.FirstOrDefault(s => s.Id == key) is { } byId) return byId;
        var byTitle = all.Where(s => string.Equals(s.Title.Trim(), key, StringComparison.OrdinalIgnoreCase)).ToList();
        return byTitle.Count == 1 ? byTitle[0] : null;
    }

    // ── ask_session ──

    public (int Used, TimeSpan Wait) Quota(Session from)
    {
        var now = Now();
        if (!_sent.TryGetValue(from.Id, out var list)) return (0, TimeSpan.Zero);
        list.RemoveAll(t => now - t >= TimeSpan.FromHours(1));
        var wait = list.Count >= Options.SessionMaxPerHour ? list.Min() + TimeSpan.FromHours(1) - now : TimeSpan.Zero;
        return (list.Count, wait);
    }

    private static (string, bool) Drop((string Text, bool IsError, RelayRequest? Request) r) => (r.Text, r.IsError);

    /// <summary>
    /// 에이전트가 다른 세션에 요청을 넣는다(ask_session · 작업판 맡기기). 설정 · 확인 · 횟수 · 한도를 모두 거친다.
    /// <paramref name="label"/> 은 받는 세션 머리에 붙이는 짧은 표(작업판 번호 등).
    /// </summary>
    public async Task<(string Text, bool IsError, RelayRequest? Request)> AskAsync(Session from, string key, string message, Confirm confirm, string? label = null)
    {
        if (!Options.SessionTool) return (Loc.T("relay.off"), true, null);
        if (key.Length == 0) return (Loc.T("relay.noTarget"), true, null);
        message = Clean(message);
        if (message.Length == 0) return (Loc.T("relay.emptyMessage"), true, null);
        if (message.Length > MaxMessageChars) return (Loc.F("relay.tooLong", MaxMessageChars), true, null);
        if (Find(key) is not { } to) return (Loc.F("relay.unknownTarget", key), true, null);
        if (to.Id == from.Id) return (Loc.T("relay.self"), true, null);
        if (!_isRunning(to)) return (Loc.F("relay.notRunning", to.Title), true, null);
        if (_requests.Values.FirstOrDefault(r => r.ToId == to.Id && !r.Settled) is { } open)
            return (Loc.F("relay.targetHasRequest", to.Title, open.Id), true, null);
        if (!_canReceive(to)) return (Loc.F("relay.targetBusy", to.Title), true, null);
        if (LimitNote(to) is { } limit) return (Loc.F("relay.limited", to.Title, limit), true, null);
        var (_, wait) = Quota(from);
        if (wait > TimeSpan.Zero) return (Loc.F("relay.quota", Options.SessionMaxPerHour, Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))), true, null);
        if (Options.SessionToolConfirm && !await confirm(from, to, message)) return (Loc.T("relay.declined"), true, null);
        // 묻는 사이 받는 쪽이 바빠졌을 수 있다.
        if (!_canReceive(to)) return (Loc.F("relay.targetBusy", to.Title), true, null);
        var request = await DeliverAsync(from.Id, to, message, id => (label is null ? "" : label + " · ") + Loc.F("relay.envelopeHead", OneLine(from.Title), from.AgentLabel, id));
        if (request is null) return (Loc.F("relay.targetBusy", to.Title), true, null);
        _sent.TryAdd(from.Id, []);
        _sent[from.Id].Add(Now());
        AppLog.Info($"세션 요청 {request.Id} {from.Id} → {to.Id} {message.Length}자");
        Sent?.Invoke(from, to, request);
        return (Loc.F("relay.sent", to.Title, request.Id), false, request);
    }

    /// <summary>새 세션에 줄 요청을 지금 만들 수 있는지(설정 · 시간당 횟수). 안 되면 그 까닭.</summary>
    public string? CheckReserve(Session from)
    {
        if (!Options.SessionTool) return Loc.T("relay.off");
        var (_, wait) = Quota(from);
        return wait > TimeSpan.Zero ? Loc.F("relay.quota", Options.SessionMaxPerHour, Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))) : null;
    }

    /// <summary>
    /// 아직 뜨지 않은 새 세션(작업판의 작업 트리 세션)에 줄 요청을 만든다. 넣지는 않는다: 돌려준 글을 그 세션의 첫 입력으로 준다.
    /// 설정 · 글 길이 · 시간당 횟수를 본다. 확인은 부르는 쪽이 세션을 만들기 전에 한다.
    /// </summary>
    public (string Text, bool IsError, RelayRequest? Request) Reserve(Session from, Session to, string message, string? label = null)
    {
        if (CheckReserve(from) is { } refused) return (refused, true, null);
        message = Clean(message);
        if (message.Length == 0) return (Loc.T("relay.emptyMessage"), true, null);
        if (message.Length > MaxMessageChars) return (Loc.F("relay.tooLong", MaxMessageChars), true, null);
        var request = new RelayRequest
        {
            Id = "r-" + Guid.NewGuid().ToString("N")[..8],
            FromId = from.Id,
            ToId = to.Id,
            ToTitle = to.Title,
            Message = message,
            SentAt = Now(),
            AwaitingStart = true,
        };
        _requests[request.Id] = request;
        _sent.TryAdd(from.Id, []);
        _sent[from.Id].Add(Now());
        var head = (label is null ? "" : label + " · ") + Loc.F("relay.envelopeHead", OneLine(from.Title), from.AgentLabel, request.Id);
        AppLog.Info($"세션 요청(새 세션) {request.Id} {from.Id} → {to.Id} {message.Length}자");
        Sent?.Invoke(from, to, request);
        return (Envelope(head, request), false, request);
    }

    /// <summary>
    /// 받는 세션에 넣을 글. 터미널 제어 문자(ESC 등)는 지운다: 붙여넣기 끝 표시(ESC[201~)를 끼워 넣어
    /// 붙여넣기 밖으로 키를 보내는 일을 막는다. 줄바꿈 · 탭만 남긴다.
    /// </summary>
    public static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n"))
            if (c is '\n' or '\t' || (!char.IsControl(c) && c is not ('\u2028' or '\u2029'))) sb.Append(c);
        return sb.ToString().Trim();
    }

    /// <summary>머리 · 요청 · 답하는 법을 감싼 글.</summary>
    public static string Envelope(string head, RelayRequest request) =>
        head + "\n\n" + request.Message + "\n\n" + Loc.F("relay.envelopeTail", request.Id);

    private async Task<RelayRequest?> DeliverAsync(string fromId, Session to, string message, Func<string, string> head)
    {
        var request = new RelayRequest
        {
            Id = "r-" + Guid.NewGuid().ToString("N")[..8],
            FromId = fromId,
            ToId = to.Id,
            ToTitle = to.Title,
            Message = message,
            SentAt = Now(),
        };
        // 넣기 전에 적어 둔다. 넣는 사이 받는 세션이 닫히면(Forget) 그 요청도 닫혀야 기다리는 쪽이 풀린다.
        _requests[request.Id] = request;
        if (await _deliver(to, Envelope(head(request.Id), request))) return request;
        _requests.Remove(request.Id);
        return null;
    }

    // ── 앱이 보내기(작업 사슬) ──

    /// <summary>이 세션에 지금 넣을 수 있는지(떠 있고 · 입력 대기 · 열린 요청 없음).</summary>
    public bool CanReceive(Session to) =>
        _isRunning(to) && _canReceive(to) && !_requests.Values.Any(r => r.ToId == to.Id && !r.Settled);

    /// <summary>
    /// 사람이 정한 사슬이 보낸다. 도구 설정 · 확인 · 횟수 제한을 거치지 않는다(사람이 시작했다).
    /// 넣지 못하면 null.
    /// </summary>
    public async Task<RelayRequest?> SendAsync(string fromId, Session to, string message, string head)
    {
        message = Clean(message);
        if (message.Length == 0 || !CanReceive(to)) return null;
        var request = await DeliverAsync(fromId, to, message, id => head + " · " + Loc.F("relay.requestId", id));
        if (request is not null) AppLog.Info($"사슬 요청 {request.Id} {fromId} → {to.Id} {message.Length}자");
        return request;
    }

    /// <summary>요청이 끝나기(답 · 턴 끝 · 닫힘)를 기다린다. 시간 안에 끝났으면 true.</summary>
    public async Task<bool> WaitAsync(RelayRequest request, TimeSpan timeout, CancellationToken ct = default)
    {
        while (!request.Settled)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.TryAdd(request.Id, []);
            _waiters[request.Id].Add(tcs);
            var left = request.SentAt + timeout - Now();
            if (left <= TimeSpan.Zero) return false;
            var done = await Task.WhenAny(tcs.Task, Task.Delay(left, ct));
            _waiters.GetValueOrDefault(request.Id)?.Remove(tcs);
            ct.ThrowIfCancellationRequested();
            if (done != tcs.Task && !request.Settled) return false;
        }
        return true;
    }

    /// <summary>사슬이 끝나면 요청 기록을 지운다.</summary>
    public void Drop(RelayRequest request) => _requests.Remove(request.Id);

    // ── answer_request ──

    private (string, bool) Answer(Session from, string id, string answer)
    {
        if (!_requests.TryGetValue(id, out var request) || request.ToId != from.Id) return (Loc.F("relay.unknownRequest", id), true);
        answer = Clean(answer);
        if (answer.Length == 0) return (Loc.T("relay.emptyAnswer"), true);
        if (answer.Length > MaxAnswerChars) return (Loc.F("relay.tooLong", MaxAnswerChars), true);
        if (request.Answer is not null) return (Loc.T("relay.alreadyAnswered"), true);
        request.Answer = answer;
        AppLog.Info($"세션 답 {request.Id} {from.Id} {answer.Length}자");
        Wake(request.Id);
        Settled?.Invoke(request);
        return (Loc.T("relay.answerTaken"), false);
    }

    // ── get_answer ──

    private async Task<(string, bool)> GetAsync(Session from, string id, TimeSpan wait)
    {
        if (!_requests.TryGetValue(id, out var request) || request.FromId != from.Id) return (Loc.F("relay.unknownRequest", id), true);
        if (!request.Settled && wait > TimeSpan.Zero)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.TryAdd(id, []);
            _waiters[id].Add(tcs);
            await Task.WhenAny(tcs.Task, Task.Delay(wait));
            _waiters.GetValueOrDefault(id)?.Remove(tcs);
        }
        if (request.Answer is { } answer) return (Loc.F("relay.answer", request.ToTitle) + "\n\n" + answer, false);
        if (request.Gone) return (Loc.F("relay.gone", request.ToTitle), true);
        if (request.TurnEnded) return (Loc.F("relay.noAnswer", request.ToTitle), false);
        return (Loc.F("relay.working", request.ToTitle, (int)(Now() - request.SentAt).TotalSeconds), false);
    }

    private void Wake(string id)
    {
        if (_waiters.Remove(id, out var list))
            foreach (var w in list) w.TrySetResult();
    }

    // ── 세션 사건 ──

    /// <summary>
    /// 세션의 턴이 끝났다. 그 세션이 받은 요청이 열려 있으면 끝난 것으로 둔다.
    /// 답 도구와 Stop Hook 이 엇갈려 올 수 있어 <see cref="AnswerGrace"/> 만큼 기다린 뒤 닫는다.
    /// </summary>
    public async Task OnTurnEndedAsync(Session session, TimeSpan? grace = null, bool failed = false)
    {
        var open = _requests.Values.Where(r => r.ToId == session.Id && !r.Settled).ToList();
        if (open.Count == 0) return;
        await Task.Delay(grace ?? AnswerGrace);
        foreach (var r in open.Where(r => !r.Settled))
        {
            r.TurnEnded = true;
            r.Failed = failed;
            AppLog.Info($"세션 요청 턴 끝 {r.Id} 답 {(r.Answer is null ? "없음" : "있음")}");
            Wake(r.Id);
            Settled?.Invoke(r);
        }
    }

    /// <summary>
    /// 세션을 닫거나 다시 시작했다. 받은 요청은 끝난 것으로, 보낸 요청의 기록은 지운다.
    /// <paramref name="starting"/>: 세션을 띄우는 참이다. 첫 입력으로 줄 요청(<see cref="Reserve"/>)은 이때 남긴다.
    /// </summary>
    public void Forget(Session session, bool starting = false)
    {
        foreach (var r in _requests.Values.Where(r => r.ToId == session.Id && !r.Settled).ToList())
        {
            if (starting && r.AwaitingStart)
            {
                r.AwaitingStart = false;
                continue;
            }
            r.Gone = true;
            Wake(r.Id);
            Settled?.Invoke(r);
        }
        foreach (var id in _requests.Values.Where(r => r.FromId == session.Id).Select(r => r.Id).ToList())
        {
            Wake(id);
            _requests.Remove(id);
        }
        _sent.Remove(session.Id);
    }

    public RelayRequest? Request(string id) => _requests.GetValueOrDefault(id);
}
