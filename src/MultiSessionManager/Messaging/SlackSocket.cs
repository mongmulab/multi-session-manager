using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MultiSessionManager.Messaging;

/// <summary>사용자가 봇에게 보낸 메시지 하나.</summary>
/// <summary>Ts 는 Slack 메시지 시각(유닉스 초, "1700000000.000100").</summary>
public sealed record SlackMessage(string User, string Channel, string ChannelType, string Text, string? EventId, string? Ts = null,
    SlackButton? Button = null);

/// <summary>눌린 버튼. 원래 메시지(MessageTs · Blocks)를 고쳐 버튼을 거두는 데 쓴다.</summary>
public sealed record SlackButton(string Label, string MessageTs, JsonArray? Blocks);

/// <summary>Socket Mode 로 받은 봉투 하나. 받았다는 답(ack)은 envelope_id 로 한다.</summary>
public sealed record SlackEnvelope(string Type, string? EnvelopeId, SlackMessage? Message, string? Reason)
{
    /// <summary>
    /// 사람이 쓴 메시지만 꺼낸다. 봇이 쓴 것(bot_id) · 고친 것 · 지운 것(subtype) 은 빼서 제 글에 답하는 일이 없게 한다.
    /// </summary>
    public static SlackEnvelope? Parse(string json)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
        if (root is null) return null;
        var type = Str(root, "type") ?? "";
        var envelope = Str(root, "envelope_id");
        SlackMessage? message = null;
        if (type == "events_api" && root["payload"] is JsonObject payload && payload["event"] is JsonObject ev
            && Str(ev, "type") == "message" && Str(ev, "subtype") is null && ev["bot_id"] is null
            && Str(ev, "user") is { } user && Str(ev, "channel") is { } channel)
            message = new SlackMessage(user, channel, Str(ev, "channel_type") ?? "", Str(ev, "text") ?? "", Str(payload, "event_id"), Str(ev, "ts"));
        else if (type == "interactive" && root["payload"] is JsonObject p && Str(p, "type") == "block_actions")
            message = Button(p);
        return new SlackEnvelope(type, envelope, message, Str(root, "reason"));
    }

    /// <summary>
    /// 버튼 누름을 메시지처럼 바꾼다. 글은 버튼 값(명령), 시각은 누른 때. 1:1 대화(D…)에서 누른 것만 "im" 이라
    /// 메시지와 같은 규칙(정해 둔 사람 · 1:1 · 방금)으로 거른다.
    /// </summary>
    private static SlackMessage? Button(JsonObject p)
    {
        if (p["actions"] is not JsonArray { Count: > 0 } actions || actions[0] is not JsonObject action) return null;
        if (p["user"] is not JsonObject u || Str(u, "id") is not { } user) return null;
        var channel = (p["channel"] as JsonObject is { } ch ? Str(ch, "id") : null)
            ?? (p["container"] as JsonObject is { } c ? Str(c, "channel_id") : null);
        if (channel is null || Str(action, "value") is not { } value) return null;
        var actionTs = Str(action, "action_ts");
        var messageTs = (p["container"] as JsonObject is { } con ? Str(con, "message_ts") : null)
            ?? (p["message"] as JsonObject is { } m ? Str(m, "ts") : null) ?? "";
        var label = action["text"] is JsonObject t ? Str(t, "text") ?? "" : "";
        var blocks = (p["message"] as JsonObject)?["blocks"] as JsonArray;
        return new SlackMessage(user, channel, channel.StartsWith('D') ? "im" : "button", value,
            "act:" + Str(action, "action_id") + ":" + actionTs, actionTs,
            new SlackButton(label, messageTs, blocks?.DeepClone() as JsonArray));
    }

    private static string? Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

public enum SlackState { Off, Connecting, Connected, Retrying, Failed }

/// <summary>
/// Slack Socket Mode 연결. 이 PC 가 Slack 쪽으로 WebSocket 을 열어 두고 이벤트를 받는다(밖에서 들어오는 포트가 필요 없다).
/// 끊기면 간격을 늘려 가며 다시 붙고, 토큰이 틀렸으면 멈춘다. 받은 봉투는 곧바로 ack 한다(3초 안).
/// </summary>
public sealed class SlackSocket : IDisposable
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
    // 토큰이 틀렸거나 앱 설정이 빠진 경우: 다시 붙어도 안 된다.
    private static readonly HashSet<string> Fatal = ["invalid_auth", "not_authed", "account_inactive", "token_revoked", "not_allowed_token_type", "missing_scope"];

    private readonly SlackApi _api;
    private readonly string _appToken;
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<string> _recentEvents = new();
    private Task? _loop;

    public SlackSocket(SlackApi api, string appToken)
    {
        _api = api;
        _appToken = appToken;
    }

    public event Action<SlackMessage>? Received;
    public event Action<SlackState, string?>? StateChanged;

    public SlackState State { get; private set; } = SlackState.Off;
    public string? LastError { get; private set; }

    /// <summary>시험용: 다시 붙기 전 기다림을 줄인다.</summary>
    public TimeSpan BackoffScale { get; init; } = TimeSpan.FromSeconds(1);

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    private void Set(SlackState state, string? error = null)
    {
        State = state;
        LastError = error;
        StateChanged?.Invoke(state, error);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            Set(attempt == 0 ? SlackState.Connecting : SlackState.Retrying, LastError);
            var open = await _api.OpenConnectionAsync(_appToken, ct);
            if (ct.IsCancellationRequested) break;
            if (!open.Ok || open.Get("url") is not { } url)
            {
                AppLog.Info($"Slack 연결 주소 받기 실패: {open.Error}");
                if (open.Error is { } e && Fatal.Contains(e))
                {
                    Set(SlackState.Failed, e);
                    return;
                }
                LastError = open.Error;
                if (!await WaitAsync(attempt++, ct)) break;
                continue;
            }
            try
            {
                var helloSeen = await ReceiveAsync(new Uri(url), ct);
                if (helloSeen) attempt = 0;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                AppLog.Info($"Slack 연결 끊김: {ex.GetType().Name} {ex.Message}");
                LastError = ex.Message;
            }
            if (ct.IsCancellationRequested) break;
            if (!await WaitAsync(attempt++, ct)) break;
        }
        Set(SlackState.Off);
    }

    private async Task<bool> WaitAsync(int attempt, CancellationToken ct)
    {
        var delay = Backoff[Math.Min(attempt, Backoff.Length - 1)] * BackoffScale.TotalSeconds;
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>한 번의 연결. hello 를 받았으면 true(그 뒤에 끊긴 것은 정상 재연결이다).</summary>
    private async Task<bool> ReceiveAsync(Uri url, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        await ws.ConnectAsync(url, ct);
        var hello = false;
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return hello;
                message.Write(buffer, 0, result.Count);
                if (message.Length > 1024 * 1024) throw new IOException("message too large");
            } while (!result.EndOfMessage);
            var envelope = SlackEnvelope.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
            if (envelope is null) continue;
            if (envelope.EnvelopeId is { } id)
                await ws.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["envelope_id"] = id }.ToJsonString()), WebSocketMessageType.Text, true, ct);
            switch (envelope.Type)
            {
                case "hello":
                    hello = true;
                    Set(SlackState.Connected);
                    AppLog.Info("Slack 연결됨");
                    break;
                case "disconnect":
                    // Slack 이 연결을 바꾸라고 알린다(몇 시간마다). 새 주소로 다시 붙는다.
                    AppLog.Info($"Slack 이 다시 연결을 요청함: {envelope.Reason}");
                    try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "reconnect", ct); } catch (WebSocketException) { }
                    return hello;
                default:
                    if (envelope.Message is { } m && IsNew(m.EventId))
                    {
                        try { Received?.Invoke(m); }
                        catch (Exception ex) { AppLog.Error("Slack 메시지 처리 실패", ex); }
                    }
                    break;
            }
        }
        return hello;
    }

    // Slack 은 ack 가 늦으면 같은 이벤트를 다시 보낸다. 최근 것만 기억해 거른다.
    private bool IsNew(string? eventId)
    {
        if (eventId is null) return true;
        lock (_recentEvents)
        {
            if (_recentEvents.Contains(eventId)) return false;
            _recentEvents.Enqueue(eventId);
            while (_recentEvents.Count > 200) _recentEvents.Dequeue();
            return true;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        _stop.Dispose();
    }
}
