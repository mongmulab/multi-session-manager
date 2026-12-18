namespace MultiSessionManager.Learn;

/// <summary>
/// 배우기 창의 바깥 링크. 앱은 아무것도 보내지 않는다. 만든 사람의 사이트로 가는 링크에만 utm 표시를 붙여,
/// 그 사이트의 방문 통계에서 "이 앱에서 왔다" 만 보이게 한다(누가 · 어떤 PC 인지는 붙이지 않는다).
/// </summary>
public static class LearnLinks
{
    public const string AuthorSite = "https://calmingx2.com/";

    public sealed record Link(string Id, string TitleKey, string Url, bool Tracked);

    public static IReadOnlyList<Link> Docs { get; } =
    [
        new("readme", "learn.link.readme", FeedbackReport.RepoUrl + "#readme", false),
        new("releases", "learn.link.releases", FeedbackReport.RepoUrl + "/releases", false),
        new("issues", "learn.link.issues", FeedbackReport.RepoUrl + "/issues", false),
        new("contributing", "learn.link.contributing", FeedbackReport.RepoUrl + "/blob/main/CONTRIBUTING.md", false),
    ];

    public static IReadOnlyList<Link> Author { get; } =
    [
        new("author", "learn.link.author", AuthorSite, true),
    ];

    /// <summary>열 주소. Tracked 면 utm_source=msm · utm_medium=app · utm_campaign=learn · utm_content=링크 ID 를 붙인다.</summary>
    public static string Resolve(Link link) => link.Tracked ? Tag(link.Url, link.Id) : link.Url;

    internal static string Tag(string url, string content)
    {
        var fragment = "";
        var hash = url.IndexOf('#');
        if (hash >= 0)
        {
            fragment = url[hash..];
            url = url[..hash];
        }
        var tags = $"utm_source=msm&utm_medium=app&utm_campaign=learn&utm_content={Uri.EscapeDataString(content)}";
        return url + (url.Contains('?') ? "&" : "?") + tags + fragment;
    }
}
