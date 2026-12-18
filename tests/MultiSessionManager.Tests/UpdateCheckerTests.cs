using System.Net;
using System.Net.Http;
using MultiSessionManager.Updates;

namespace MultiSessionManager.Tests;

public sealed class UpdateCheckerTests
{
    private const string Url = "https://github.com/mongmulab/multi-session-manager/releases/tag/v0.5.0";

    [Theory]
    [InlineData("v0.5.0", "0.5.0")]
    [InlineData("0.5", "0.5.0")]
    [InlineData("V1.2.3", "1.2.3")]
    [InlineData("v0.5.0-beta", null)]
    [InlineData("release", null)]
    public void ParseVersion(string tag, string? expected) =>
        Assert.Equal(expected is null ? null : Version.Parse(expected), UpdateChecker.ParseVersion(tag));

    [Fact]
    public void Parse_reads_tag_and_keeps_the_url_on_this_repository()
    {
        var r = UpdateChecker.Parse($$"""{"tag_name":"v0.5.0","html_url":"{{Url}}","draft":false,"prerelease":false}""")!;
        Assert.Equal(new Version(0, 5, 0), r.Version);
        Assert.Equal(Url, r.Url);

        var odd = UpdateChecker.Parse("""{"tag_name":"v0.5.0","html_url":"https://evil.example/x"}""")!;
        Assert.Equal(Url, odd.Url);

        Assert.Null(UpdateChecker.Parse("""{"tag_name":"v0.6.0","prerelease":true}"""));
        Assert.Null(UpdateChecker.Parse("""{"tag_name":"v0.6.0","draft":true}"""));
        Assert.Null(UpdateChecker.Parse("""{"message":"Not Found"}"""));
        Assert.Null(UpdateChecker.Parse("not json"));
        Assert.Null(UpdateChecker.Parse("[]"));
    }

    [Theory]
    [InlineData("v0.5.0", "0.4.1.0", true)]
    [InlineData("v0.5.0", "0.5.0.0", false)]
    [InlineData("v0.5", "0.5.0", false)]
    [InlineData("v0.4.9", "0.5.0", false)]
    public void Newer_compares_three_parts(string tag, string current, bool newer) =>
        Assert.Equal(newer, UpdateChecker.Newer(UpdateChecker.Parse($$"""{"tag_name":"{{tag}}"}"""), Version.Parse(current)) is not null);

    private sealed class Stub(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Seen = request;
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task CheckAsync_sends_only_app_name_and_version()
    {
        var stub = new Stub(HttpStatusCode.OK, $$"""{"tag_name":"v9.0.0","html_url":"{{Url}}"}""");
        var r = await UpdateChecker.CheckAsync(new Version(0, 4, 1), stub);
        Assert.Equal("v9.0.0", r!.Tag);
        Assert.Equal(UpdateChecker.LatestApi, stub.Seen!.RequestUri!.ToString());
        Assert.Equal("MultiSessionManager/0.4.1", stub.Seen.Headers.UserAgent.ToString());
        Assert.Null(stub.Seen.Headers.Authorization);
        Assert.DoesNotContain(stub.Seen.Headers, h => h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CheckAsync_returns_null_on_error_status()
    {
        Assert.Null(await UpdateChecker.CheckAsync(new Version(0, 4, 1), new Stub(HttpStatusCode.Forbidden, "{}")));
        Assert.Null(await UpdateChecker.CheckAsync(new Version(9, 0, 0), new Stub(HttpStatusCode.OK, """{"tag_name":"v0.5.0"}""")));
    }
}
