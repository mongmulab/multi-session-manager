using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MultiSessionManager.Messaging;

/// <summary>Slack Web API 호출 결과. ok 가 false 면 Error 에 Slack 이 준 사유(invalid_auth 등).</summary>
public sealed record SlackResult(bool Ok, string? Error, JsonObject? Body)
{
    public string? Get(string name) => Body?[name]?.GetValue<string>();
}

/// <summary>
/// 이 앱이 쓰는 Slack Web API 몇 개. 토큰은 부를 때마다 받고 들고 있지 않는다.
/// 주소를 바꿀 수 있어 시험은 로컬 가짜 서버로 돌린다.
/// </summary>
public sealed class SlackApi(HttpClient http, string baseUrl = "https://slack.com/api/")
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Socket Mode 연결 주소를 받는다(앱 토큰 xapp-).</summary>
    public Task<SlackResult> OpenConnectionAsync(string appToken, CancellationToken ct) =>
        CallAsync("apps.connections.open", appToken, new JsonObject(), ct);

    /// <summary>봇 토큰이 맞는지, 어느 워크스페이스 · 봇인지.</summary>
    public Task<SlackResult> AuthTestAsync(string botToken, CancellationToken ct) =>
        CallAsync("auth.test", botToken, new JsonObject(), ct);

    /// <summary>사용자와의 1:1 대화 채널(D…)을 연다. 이미 있으면 그것을 준다.</summary>
    public async Task<SlackResult> OpenDirectAsync(string botToken, string userId, CancellationToken ct)
    {
        var r = await CallAsync("conversations.open", botToken, new JsonObject { ["users"] = userId }, ct);
        return r.Ok ? r with { Body = r.Body?["channel"] as JsonObject } : r;
    }

    /// <summary>text 는 알림 · 미리보기에 쓰이는 글, blocks 가 있으면 대화에는 그것이 보인다(Block Kit).</summary>
    public Task<SlackResult> PostAsync(string botToken, string channel, string text, CancellationToken ct, JsonArray? blocks = null)
    {
        var body = new JsonObject { ["channel"] = channel, ["text"] = text, ["unfurl_links"] = false, ["unfurl_media"] = false };
        if (blocks is { Count: > 0 }) body["blocks"] = blocks.DeepClone();
        return CallAsync("chat.postMessage", botToken, body, ct);
    }

    /// <summary>보낸 메시지를 고친다(눌린 버튼을 거둘 때).</summary>
    public Task<SlackResult> UpdateAsync(string botToken, string channel, string ts, string text, JsonArray? blocks, CancellationToken ct)
    {
        var body = new JsonObject { ["channel"] = channel, ["ts"] = ts, ["text"] = text };
        if (blocks is not null) body["blocks"] = blocks.DeepClone();
        return CallAsync("chat.update", botToken, body, ct);
    }

    private async Task<SlackResult> CallAsync(string method, string token, JsonObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + method)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            using var response = await http.SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode) return new SlackResult(false, "http_" + (int)response.StatusCode, null);
            var json = JsonNode.Parse(text) as JsonObject;
            var ok = json?["ok"]?.GetValue<bool>() == true;
            return new SlackResult(ok, ok ? null : json?["error"]?.GetValue<string>() ?? "unknown", json);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SlackResult(false, "timeout", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            return new SlackResult(false, "network: " + ex.Message, null);
        }
    }
}
