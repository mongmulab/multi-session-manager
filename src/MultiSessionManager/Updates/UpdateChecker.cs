using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MultiSessionManager.Updates;

/// <summary>
/// 새 버전 확인. GitHub 에 "가장 최근 릴리스" 만 묻고, 있으면 릴리스 페이지를 열게 한다.
/// 내려받거나 설치하지 않는다(서명하지 않은 실행 파일을 몰래 바꾸지 않는다). 사용자 · PC 정보는 보내지 않는다.
/// </summary>
public static class UpdateChecker
{
    public const string LatestApi = "https://api.github.com/repos/mongmulab/multi-session-manager/releases/latest";

    public sealed record Release(Version Version, string Tag, string Url);

    /// <summary>현재보다 새 릴리스가 있으면 돌려준다. 없거나 확인하지 못하면 null.</summary>
    public static async Task<Release?> CheckAsync(Version current, HttpMessageHandler? handler = null, CancellationToken cancel = default)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(10);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestApi);
        // GitHub API 는 User-Agent 가 필요하다. 앱 이름과 버전만 적는다.
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("MultiSessionManager", current.ToString(3)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        var json = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        return Newer(Parse(json), current);
    }

    /// <summary>releases/latest 응답에서 태그와 페이지 주소를 읽는다. 초안 · 미리보기 · 알 수 없는 태그는 null.</summary>
    public static Release? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Flag(root, "draft") || Flag(root, "prerelease")) return null;
            var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var url = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (tag is null || ParseVersion(tag) is not { } version) return null;
            // 열 주소는 이 저장소의 릴리스 페이지로만 둔다.
            if (url is null || !url.StartsWith(FeedbackReport.RepoUrl + "/releases/", StringComparison.Ordinal))
                url = FeedbackReport.RepoUrl + "/releases/tag/" + Uri.EscapeDataString(tag);
            return new Release(version, tag, url);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public static Release? Newer(Release? release, Version current) =>
        release is not null && release.Version > Normalize(current) ? release : null;

    /// <summary>"v0.5.0" · "0.5" · "v1.2.3" 를 읽는다. 꼬리표(-beta 등)가 있으면 미리보기로 보고 null.</summary>
    public static Version? ParseVersion(string tag)
    {
        var s = tag.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        if (s.Contains('-') || s.Contains('+')) return null;
        return Version.TryParse(s, out var v) ? Normalize(v) : null;
    }

    // 0.5 와 0.5.0 을 같게 본다(Version 은 빈 자리를 -1 로 두어 비교가 어긋난다).
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
}
