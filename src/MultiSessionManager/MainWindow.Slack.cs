using System.IO;
using System.Net.Http;
using System.Text.Json;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;
using MultiSessionManager.Messaging;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>
/// Slack 연결: 세션이 확인을 기다리거나 끝나면 알리고, "목록" · "보기" 에 답한다.
/// 설정에서 입력을 켜면 "보내기 · 승인 · 거절 · 선택 · 중지" 로 세션에 글 · 키를 넣는다.
/// 정해 둔 한 사람이 봇과의 1:1 대화에서 보낸 것만 받는다.
/// </summary>
public partial class MainWindow
{
    private static readonly HttpClient SlackHttp = new();
    private readonly SlackApi _slackApi = new(SlackHttp, SlackBaseUrl());
    private readonly SemaphoreSlim _slackSend = new(1, 1);
    private SlackSocket? _slack;
    private string? _slackBot;
    private string? _slackDm;
    private readonly Queue<DateTime> _slackInputs = new();
    // 말로 한 지시를 되물어 둔 것. 2분 안에 "네" 가 오면 그 세션(번호가 아니라 Id)에 보낸다.
    private (string SessionId, string Text, DateTime At, string Nonce)? _slackProposal;
    // 확인을 묻기 시작한 때. Hook 순서에 따라 확인 화면이 떠 있는 동안 상태가 잠깐 Working 으로 바뀌기도 해서,
    // 묻기 시작하고 15초 안에는 "확인을 기다린다" 로 본다. 그 뒤의 Working 은 PC 에서 이미 답한 것일 수 있어(Esc 가 일을 끊는다) 믿지 않는다.
    private readonly Dictionary<string, DateTime> _slackAsked = [];

    private bool SlackWaiting(Session s) =>
        s.Activity == AgentActivity.NeedsInput
        || (s.Activity is AgentActivity.Working or AgentActivity.Unknown
            && _slackAsked.TryGetValue(s.Id, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(15));

    public SlackState SlackState => _slack?.State ?? SlackState.Off;
    public string? SlackError => _slack?.LastError;
    public event Action? SlackStateChanged;

    /// <summary>
    /// Slack API 주소. 시험(E2E)은 MSM_SLACK_API 로 이 PC 안의 가짜 Slack 을 쓴다.
    /// 토큰이 다른 곳으로 새지 않게 루프백(localhost · 127.0.0.1) 주소만 받는다.
    /// </summary>
    internal static string SlackBaseUrl() =>
        Environment.GetEnvironmentVariable("MSM_SLACK_API") is { Length: > 0 } url
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp
            ? (url.EndsWith('/') ? url : url + "/")
            : "https://slack.com/api/";

    /// <summary>설정대로 연결을 (다시) 연다. 꺼져 있거나 토큰 · 멤버 ID 가 없으면 닫기만 한다.</summary>
    private void ApplySlackSetting()
    {
        StopSlack();
        var o = App.Settings.Slack;
        if (!o.Enabled) return;
        var app = CredentialStore.Read(SlackOptions.AppTokenKey);
        var bot = CredentialStore.Read(SlackOptions.BotTokenKey);
        if (!SlackOptions.IsAppToken(app) || !SlackOptions.IsBotToken(bot) || !SlackOptions.IsUserId(o.UserId))
        {
            AppLog.Info("Slack 설정이 덜 되어 연결하지 않음");
            return;
        }
        _slackBot = bot!.Trim();
        var socket = new SlackSocket(_slackApi, app!.Trim());
        socket.Received += m => Dispatcher.InvokeAsync(() => OnSlackMessageSafeAsync(m));
        socket.StateChanged += (state, error) => Dispatcher.BeginInvoke(() =>
        {
            AppLog.Info($"Slack 상태 {state}" + (error is null ? "" : $" {error}"));
            SlackStateChanged?.Invoke();
        });
        _slack = socket;
        socket.Start();
    }

    private void StopSlack()
    {
        var old = _slack;
        _slack = null;
        _slackBot = null;
        _slackDm = null;
        if (old is null) return;
        _ = Task.Run(old.Dispose);
        SlackStateChanged?.Invoke();
    }

    private List<SlackSessionView> SlackViews() =>
        (_manager?.Sessions ?? []).Select((s, i) => new SlackSessionView(i + 1, s.Id, s.Title, s.StatusText, s.AgentLabel,
            Path.GetFileName(s.WorkingDirectory.TrimEnd('\\', '/')), SlackWaiting(s),
            s.Activity, s.IsRunning)).ToList();

    private async Task<string?> ScreenTailAsync(string sessionId, int lines)
    {
        if (lines <= 0) return null;
        try
        {
            // 빈 줄을 줄이고 나면 짧아지므로 넉넉히 읽는다. 자르는 것은 SlackReplies.Screen 이 한다.
            var json = await _bridge.ReadPageAsync($"window.__msm.tail({JsonSerializer.Serialize(sessionId)}, {lines * 4})");
            return JsonSerializer.Deserialize<string?>(json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>명령을 처리하다 난 예외를 삼키지 않고 기록하고, 보낸 사람에게도 알린다.</summary>
    private async Task OnSlackMessageSafeAsync(SlackMessage message)
    {
        try
        {
            // 누른 버튼은 먼저 거둔다(두 번 눌리지 않게). 받지 않을 사람이 누른 것은 건드리지 않는다.
            if (message.Button is { } button && SlackReplies.Accept(message, App.Settings.Slack.UserId) && _slackBot is { } bot)
            {
                var r = await _slackApi.UpdateAsync(bot, message.Channel, button.MessageTs, Loc.F("slack.pressed", button.Label),
                    SlackBlocks.Pressed(button.Blocks, button.Label), CancellationToken.None);
                if (!r.Ok) AppLog.Info($"Slack 버튼 거두기 실패: {r.Error}");
            }
            await OnSlackMessageAsync(message);
        }
        catch (Exception ex)
        {
            AppLog.Error("Slack 명령 처리 실패", ex);
            try { await SendSlackAsync(Loc.T("slack.failed"), message.Channel); } catch (Exception) { /* 보내기도 안 되면 기록만 */ }
        }
    }

    /// <summary>UI 스레드에서 돈다(세션 목록 · 화면을 읽는다).</summary>
    private async Task OnSlackMessageAsync(SlackMessage message)
    {
        if (!SlackReplies.Accept(message, App.Settings.Slack.UserId))
        {
            // 글은 남기지 않는다. 누가 어디서 보냈는지만.
            AppLog.Info($"Slack 메시지 무시: 보낸 사람 {message.User} · 대화 {message.ChannelType}");
            return;
        }
        var plain = SlackText.Plain(message.Text);
        var views = SlackViews();
        SlackPost reply;
        // 되물음 버튼은 그 되물음에만 듣는다. 지난 것을 누르면 지금 것을 보내지 않는다.
        if (plain.StartsWith("confirm:", StringComparison.Ordinal) || plain.StartsWith("cancel:", StringComparison.Ordinal))
        {
            var nonce = plain[(plain.IndexOf(':') + 1)..];
            if (_slackProposal is not { } current || current.Nonce != nonce)
            {
                await SendSlackAsync(Loc.T("slack.proposeStale"), message.Channel);
                return;
            }
            plain = plain.StartsWith("confirm:", StringComparison.Ordinal) ? "네" : "아니";
        }
        // 되물은 것에 대한 답이 먼저다("네" · "yes" 가 승인 명령과 겹친다).
        if (_slackProposal is { } proposal)
        {
            _slackProposal = null;
            if (DateTime.UtcNow - proposal.At <= SlackOptions.InputMaxAge && SlackIntent.IsConfirm(plain))
            {
                AppLog.Info("Slack 되물은 지시 보냄");
                reply = views.FirstOrDefault(v => v.Id == proposal.SessionId) is { } target
                    ? await SlackInputAsync(new SlackCommand(SlackCommandKind.Send, target.Number.ToString(), proposal.Text), message, views)
                    : SlackReplies.NotFound("");
                await SendSlackAsync(reply, message.Channel);
                return;
            }
            if (SlackIntent.IsCancel(plain))
            {
                await SendSlackAsync(Loc.T("slack.proposeCancelled"), message.Channel);
                return;
            }
        }
        var command = SlackCommand.Parse(plain);
        string? guessed = null;
        if (command.Kind == SlackCommandKind.Unknown && SlackIntent.Guess(plain, views) is { } guess)
        {
            AppLog.Info($"Slack 말 → {guess.Command.Kind}" + (guess.Propose ? " (되물음)" : ""));
            if (guess.Propose)
            {
                await SendSlackAsync(SlackPropose(guess), message.Channel);
                return;
            }
            command = guess.Command;
            guessed = SlackReplies.Echo(command);
        }
        AppLog.Info($"Slack 명령 {command.Kind}");
        if (command.IsBoardAction)
        {
            reply = await SlackBoardActionAsync(command, message);
            await SendSlackAsync(SlackReplies.WithGuess(reply, guessed), message.Channel);
            return;
        }
        if (command.IsInput)
        {
            reply = await SlackInputAsync(command, message, views);
            await SendSlackAsync(SlackReplies.WithGuess(reply, guessed), message.Channel);
            return;
        }
        switch (command.Kind)
        {
            case SlackCommandKind.Help:
                reply = new SlackPost(SlackReplies.Help(App.Settings.Slack.AllowInput), SlackBlocks.Help(App.Settings.Slack.AllowInput));
                break;
            case SlackCommandKind.List:
                reply = new SlackPost(SlackReplies.List(views), SlackBlocks.List(views));
                break;
            case SlackCommandKind.Show when SlackReplies.Find(views, command.Argument) is { } view:
            {
                var screen = await ScreenTailAsync(view.Id, 30);
                reply = new SlackPost(SlackReplies.Show(view, screen, 30), SlackBlocks.Show(view, screen, 30));
                break;
            }
            case SlackCommandKind.Show:
                reply = SlackReplies.NotFound(command.Argument);
                break;
            case SlackCommandKind.Board:
                reply = _taskBoard is null ? Loc.T("board.empty")
                    : SlackBoard.View(_taskBoard, App.Settings.Slack.Buttons && App.Settings.Slack.AllowInput);
                break;
            default:
                reply = SlackReplies.Unknown();
                break;
        }
        await SendSlackAsync(SlackReplies.WithGuess(reply, guessed), message.Channel);
    }

    /// <summary>
    /// 작업판 일 바꾸기(끝남으로 · 다시 맡기기). 세션 입력과 같이: 켜져 있을 때만, 방금 보낸 것만, 10분 횟수 안에서.
    /// 다시 맡기기는 맡았던 세션에 글을 넣는다.
    /// </summary>
    private async Task<SlackPost> SlackBoardActionAsync(SlackCommand command, SlackMessage message)
    {
        if (!App.Settings.Slack.AllowInput) return Loc.T("slack.inputOff");
        if (SlackAge(message.Ts) is not { } age || age > SlackOptions.InputMaxAge)
        {
            AppLog.Info("Slack 작업판 명령이 늦게 와 하지 않음");
            return Loc.T("slack.tooOld");
        }
        if (_taskBoard is null) return Loc.T("board.empty");
        if (command.Argument.Length == 0) return Loc.T("slack.boardWhich");
        var now = DateTime.UtcNow;
        while (_slackInputs.Count > 0 && now - _slackInputs.Peek() > TimeSpan.FromMinutes(10)) _slackInputs.Dequeue();
        if (_slackInputs.Count >= SlackOptions.MaxInputsPer10Minutes) return Loc.F("slack.tooMany", SlackOptions.MaxInputsPer10Minutes);
        _slackInputs.Enqueue(now);
        string text;
        bool error;
        if (command.Kind == SlackCommandKind.BoardDone)
        {
            var task = _taskBoard.Get(command.Argument);
            if (task is not null && task.Status == Delegation.BoardStatus.Done && !task.Unconfirmed)
                return Loc.F("slack.boardAlreadyDone", SlackReplies.Escape(task.Id));
            (text, error) = _taskBoard.Update(command.Argument, "done", "");
            text = error ? SlackReplies.Escape(text) : Loc.F("slack.boardMarkedDone", SlackReplies.Escape(command.Argument));
        }
        else
        {
            (text, error) = await _taskBoard.RetryAsync(command.Argument, "slack");
            text = SlackReplies.Escape(text);
        }
        AppLog.Info($"Slack 작업판 {command.Kind} {command.Argument}: {(error ? "안 됨" : "함")}");
        if (!error) SetStatus(Loc.F("slack.boardStatus", text));
        return text;
    }

    /// <summary>말로 한 지시: 바로 넣지 않고 어느 세션에 무엇을 보낼지 보여 주고 "네" 를 기다린다.</summary>
    private SlackPost SlackPropose(SlackGuess guess)
    {
        var view = guess.View!;
        if (!App.Settings.Slack.AllowInput) return Loc.T("slack.inputOff");
        var text = SlackText.ForInput(guess.Command.Text);
        if (text is null) return Loc.T("slack.sendEmpty");
        if (text.Length > SlackOptions.MaxInputChars) return Loc.F("slack.sendTooLong", SlackOptions.MaxInputChars);
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6));
        _slackProposal = (view.Id, text, DateTime.UtcNow, nonce);
        return new SlackPost(SlackReplies.Propose(view, text),
            SlackBlocks.Propose(view, text, App.Settings.Slack.Buttons ? nonce : null));
    }

    /// <summary>
    /// 입력 명령. 켜져 있을 때만, 방금 보낸 메시지만, 10분에 정해진 횟수까지 한다.
    /// 글은 기록에 남기지 않는다(명령 종류와 세션만). 앱 화면 상태줄에도 Slack 에서 넣었다고 띄운다.
    /// </summary>
    private async Task<SlackPost> SlackInputAsync(SlackCommand command, SlackMessage message, List<SlackSessionView> views)
    {
        var o = App.Settings.Slack;
        if (!o.AllowInput) return Loc.T("slack.inputOff");
        // 시각을 모르는 메시지도 하지 않는다(Slack 이 보내는 메시지에는 늘 있다).
        if (SlackAge(message.Ts) is not { } age || age > SlackOptions.InputMaxAge)
        {
            AppLog.Info("Slack 입력 명령이 늦게 와 하지 않음");
            return Loc.T("slack.tooOld");
        }
        var view = command.Kind is SlackCommandKind.Approve or SlackCommandKind.Deny or SlackCommandKind.Pick
            ? SlackReplies.FindForAnswer(views, command.Argument)
            : SlackReplies.Find(views, command.Argument);
        if (view is null)
            return command.Argument.Length == 0 ? Loc.T("slack.whichSession") : SlackReplies.NotFound(command.Argument);
        if (_manager?.Sessions.FirstOrDefault(x => x.Id == view.Id) is not { } session) return SlackReplies.NotFound(command.Argument);
        if (!session.IsRunning) return Loc.F("slack.notRunning", SlackReplies.Escape(view.Title));
        var waiting = SlackWaiting(session);

        string? key = null, text = null, what;
        switch (command.Kind)
        {
            case SlackCommandKind.Send:
                text = SlackText.ForInput(command.Text);
                if (text is null) return Loc.T("slack.sendEmpty");
                if (text.Length > SlackOptions.MaxInputChars) return Loc.F("slack.sendTooLong", SlackOptions.MaxInputChars);
                if (waiting) return Loc.F("slack.sendWhileWaiting", view.Number);
                if (session.HasPendingInput) return Loc.F("slack.sendPending", SlackReplies.Escape(view.Title));
                what = Loc.T("slack.sent");
                break;
            case SlackCommandKind.Approve:
                if (!waiting) return Loc.F("slack.notWaiting", SlackReplies.Escape(view.Title));
                key = "\r";
                what = Loc.T("slack.approved");
                break;
            case SlackCommandKind.Deny:
                if (!waiting) return Loc.F("slack.notWaiting", SlackReplies.Escape(view.Title));
                key = "\u001b";
                what = Loc.T("slack.denied");
                break;
            case SlackCommandKind.Pick:
                if (!waiting) return Loc.F("slack.notWaiting", SlackReplies.Escape(view.Title));
                if (command.Text is not { Length: 1 } digit || digit[0] is < '1' or > '9') return Loc.T("slack.pickDigit");
                key = digit;
                what = Loc.F("slack.picked", digit);
                break;
            default: // Stop
                if (session.Activity != AgentActivity.Working && !waiting) return Loc.F("slack.notWorking", SlackReplies.Escape(view.Title));
                key = "\u001b";
                what = Loc.T("slack.stopped");
                break;
        }

        var now = DateTime.UtcNow;
        while (_slackInputs.Count > 0 && now - _slackInputs.Peek() > TimeSpan.FromMinutes(10)) _slackInputs.Dequeue();
        if (_slackInputs.Count >= SlackOptions.MaxInputsPer10Minutes) return Loc.F("slack.tooMany", SlackOptions.MaxInputsPer10Minutes);
        _slackInputs.Enqueue(now);

        if (text is not null)
        {
            if (!await session.PasteAndSubmitAsync(text, TimeSpan.FromMilliseconds(400))) return Loc.F("slack.notRunning", SlackReplies.Escape(view.Title));
        }
        else session.Write(key!);
        if (command.Kind is SlackCommandKind.Approve or SlackCommandKind.Deny or SlackCommandKind.Pick or SlackCommandKind.Stop)
            _slackAsked.Remove(session.Id);
        AppLog.Info($"Slack 입력 {command.Kind} → {session.Id}");
        SetStatus(Loc.F("slack.localInput", session.Title, what));
        // 넣은 뒤 화면이 바뀔 틈을 두고 마지막 몇 줄을 함께 보낸다. 끝나면 알림이 따로 간다.
        await Task.Delay(text is null ? 1500 : 2500);
        var tail = await ScreenTailAsync(session.Id, 10);
        return new SlackPost(SlackReplies.Done(view, what, tail, 10), SlackBlocks.Done(view, what, tail, 10));
    }

    /// <summary>Slack 메시지 시각(ts)으로부터 지난 시간. 모르면 null.</summary>
    internal static TimeSpan? SlackAge(string? ts) =>
        double.TryParse(ts, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000))
            : null;

    /// <summary>OnHook 이 부른다. Windows 알림과 같은 규칙에, 보고 있을 때도 보낼지만 따로 고른다.</summary>
    private void SlackOnActivity(Session session, AgentActivity before, string? detail)
    {
        // 같은 확인 화면에 Hook 이 둘(PermissionRequest · Notification) 오며 그 사이 상태가 흔들리면 알림이 두 번 간다. 10초 안의 두 번째는 보내지 않는다.
        var askedJustNow = _slackAsked.TryGetValue(session.Id, out var asked) && DateTime.UtcNow - asked < TimeSpan.FromSeconds(10);
        if (session.Activity == AgentActivity.NeedsInput) _slackAsked[session.Id] = DateTime.UtcNow;
        else if (session.Activity is AgentActivity.Waiting or AgentActivity.Failed) _slackAsked.Remove(session.Id);
        if (_slack is not { State: SlackState.Connected }) return;
        var o = App.Settings.Slack;
        if (TrayNotice.Decide(before, session.Activity, windowActive: !o.WhenLooking && IsLooking, notify: true, o.NotifyDone) is not { } notice) return;
        if (notice == AgentActivity.NeedsInput && askedJustNow) return;
        _ = NotifySlackAsync(session, notice, detail);
    }

    private async Task NotifySlackAsync(Session session, AgentActivity notice, string? detail)
    {
        // 턴 끝 신호(Hook · 터미널 알림)가 마지막 출력보다 먼저 올 수 있다. 화면이 다 그려진 뒤에 읽는다.
        await Task.Delay(1500);
        var view = SlackViews().FirstOrDefault(v => v.Id == session.Id);
        if (view is null) return;
        var lines = App.Settings.Slack.NoticeLines;
        var answer = notice == AgentActivity.NeedsInput && App.Settings.Slack.AllowInput;
        var body = TrayNotice.Body(notice, detail);
        var screen = await ScreenTailAsync(session.Id, lines);
        // 휴대폰 알림에는 글만 보이므로 글은 짧게(첫 줄), 대화에는 블록이 보인다.
        var post = new SlackPost($"{view.Title} — {body}", SlackBlocks.Notice(view, notice, body, screen, lines, answer, App.Settings.Slack.Buttons));
        AppLog.Info($"Slack 알림 {session.Id} {notice}");
        await SendSlackAsync(post, null);
    }

    /// <summary>channel 이 없으면 정해 둔 사람과의 1:1 대화로. 한 번에 하나씩 보낸다(Slack 은 채널마다 초당 1통쯤).</summary>
    private async Task SendSlackAsync(SlackPost post, string? channel)
    {
        if (_slackBot is not { } bot) return;
        await _slackSend.WaitAsync();
        try
        {
            if (channel is null)
            {
                if (_slackDm is null)
                {
                    var open = await _slackApi.OpenDirectAsync(bot, App.Settings.Slack.UserId ?? "", CancellationToken.None);
                    if (!open.Ok || open.Get("id") is not { } id)
                    {
                        AppLog.Info($"Slack 1:1 대화를 열지 못함: {open.Error}");
                        return;
                    }
                    _slackDm = id;
                }
                channel = _slackDm;
            }
            var r = await _slackApi.PostAsync(bot, channel, post.Text, CancellationToken.None, post.Blocks);
            // 블록이 Slack 규칙에 걸리면(invalid_blocks 등) 글만 다시 보낸다.
            if (!r.Ok && post.Blocks is not null && r.Error?.Contains("block", StringComparison.OrdinalIgnoreCase) == true)
            {
                AppLog.Info($"Slack 블록을 받지 않아 글로 보냄: {r.Error}");
                r = await _slackApi.PostAsync(bot, channel, post.Text, CancellationToken.None);
            }
            if (!r.Ok) AppLog.Info($"Slack 보내기 실패: {r.Error}");
            await Task.Delay(1100);
        }
        finally
        {
            _slackSend.Release();
        }
    }

    private void OpenSlack()
    {
        var dialog = new SlackDialog(App.Settings.Slack, _slackApi, this) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (!SaveSettings()) return;
        ApplySlackSetting();
        SetStatus(App.Settings.Slack.Enabled ? Loc.T("slack.savedOn") : Loc.T("slack.savedOff"));
    }
}
