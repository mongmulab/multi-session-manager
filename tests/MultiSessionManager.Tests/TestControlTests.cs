using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using MultiSessionManager.Testing;

namespace MultiSessionManager.Tests;

// 환경 변수를 만지므로 같은 변수를 쓰는 시험과 함께 돌지 않게 묶는다.
[Collection("TestControlEnvironment")]
public sealed class TestControlTests
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private const string Token = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(null, Token)]
    [InlineData("9400", null)]
    [InlineData("80", Token)]
    [InlineData("abc", Token)]
    [InlineData("9400", "short")]
    [InlineData("9400", "0123456789abcdef0123456789abcde!")]
    public void Closed_unless_both_variables_are_valid(string? port, string? token) =>
        Assert.Equal((null, null), TestControl.Read(port, token));

    [Fact]
    public void Normal_run_does_not_open_it()
    {
        Environment.SetEnvironmentVariable(TestControl.PortVariable, null);
        Environment.SetEnvironmentVariable(TestControl.TokenVariable, null);
        Assert.Null(TestControl.FromEnvironment((_, _) => Task.FromResult("{}")));
    }

    [Fact]
    public async Task Only_the_right_token_reaches_the_handler_and_the_token_is_not_inherited()
    {
        var port = FreePort();
        Environment.SetEnvironmentVariable(TestControl.PortVariable, port.ToString());
        Environment.SetEnvironmentVariable(TestControl.TokenVariable, Token);
        var calls = new List<string>();
        using var control = TestControl.FromEnvironment((op, body) =>
        {
            calls.Add(op + ":" + body.GetProperty("id").GetString());
            return Task.FromResult("""{"ok":true}""");
        });
        Assert.NotNull(control);
        // 세션 CLI 가 물려받지 않게 앱 환경에서 지운다.
        Assert.Null(Environment.GetEnvironmentVariable(TestControl.TokenVariable));

        var wrong = await Http.PostAsync($"http://127.0.0.1:{port}/test/ffffffffffffffffffffffffffffffff/input", Json("""{"id":"s0"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        var get = await Http.GetAsync($"http://127.0.0.1:{port}/test/{Token}/input");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Empty(calls);

        var right = await Http.PostAsync($"http://127.0.0.1:{port}/test/{Token}/input", Json("""{"id":"s0"}"""));
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.Equal("""{"ok":true}""", await right.Content.ReadAsStringAsync());
        Assert.Equal(["input:s0"], calls);
    }

    private static StringContent Json(string s) => new(s, Encoding.UTF8, "application/json");

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
