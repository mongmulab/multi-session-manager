using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiSessionManager.Testing;

/// <summary>
/// E2E 시험이 세션 칸에 글을 넣고 화면을 읽는 통로. 평소에는 열리지 않는다.
/// 환경 변수 MSM_TEST_CONTROL_PORT(포트)와 MSM_TEST_CONTROL_TOKEN(32자 이상)이 둘 다 있을 때만
/// 127.0.0.1 에서 POST /test/&lt;토큰&gt;/&lt;명령&gt; 을 받는다. 명령은 처리기가 정한 것만 듣는다.
/// WebView2 원격 디버깅 포트를 쓰지 않는 까닭: 런타임에 따라 포트가 열리지 않는다(150 이후 보고가 여럿).
/// </summary>
public sealed class TestControl : IDisposable
{
    public const string PortVariable = "MSM_TEST_CONTROL_PORT";
    public const string TokenVariable = "MSM_TEST_CONTROL_TOKEN";
    private const int MinTokenLength = 32;
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 256 * 1024;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _token;
    private readonly Func<string, JsonElement, Task<string>> _handler;

    public int Port { get; }

    private TestControl(int port, string token, Func<string, JsonElement, Task<string>> handler)
    {
        _token = Encoding.ASCII.GetBytes(token);
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoop();
    }

    /// <summary>환경 변수가 둘 다 맞게 있으면 연다. 아니면 null(평소 실행).</summary>
    public static TestControl? FromEnvironment(Func<string, JsonElement, Task<string>> handler)
    {
        var (port, token) = Read(Environment.GetEnvironmentVariable(PortVariable), Environment.GetEnvironmentVariable(TokenVariable));
        // 세션에서 띄우는 CLI 가 토큰을 물려받지 않게 앱 프로세스의 환경에서 지운다.
        Environment.SetEnvironmentVariable(TokenVariable, null);
        Environment.SetEnvironmentVariable(PortVariable, null);
        return port is { } p && token is not null ? new TestControl(p, token, handler) : null;
    }

    /// <summary>환경 변수 값을 검사한다. 하나라도 맞지 않으면 둘 다 null.</summary>
    public static (int? Port, string? Token) Read(string? port, string? token)
    {
        if (!int.TryParse(port, out var p) || p is < 1024 or > 65535) return (null, null);
        if (token is null || token.Length < MinTokenLength || !token.All(char.IsAsciiLetterOrDigit)) return (null, null);
        return (p, token);
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            _ = Handle(client);
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var stream = client.GetStream();
                var (status, answer) = await Serve(stream, timeout.Token);
                var bytes = Encoding.UTF8.GetBytes(answer);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, timeout.Token);
                await stream.WriteAsync(bytes, timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
        }
    }

    private async Task<(string Status, string Body)> Serve(NetworkStream stream, CancellationToken ct)
    {
        var header = await ReadHeader(stream, ct);
        if (header is null) return ("400 Bad Request", "{}");
        var lines = header.Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length < 2 || request[0] != "POST") return ("405 Method Not Allowed", "{}");
        long length = 0;
        foreach (var line in lines.Skip(1))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                long.TryParse(line["Content-Length:".Length..].Trim(), out length);
        if (length < 0 || length > MaxBodyBytes) return ("413 Payload Too Large", "{}");
        // 본문을 다 읽은 뒤에 답한다. 읽지 않고 닫으면 보낸 쪽은 답 대신 연결 끊김을 받는다.
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);

        var parts = request[1].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != "test" || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[1]), _token))
            return ("403 Forbidden", "{}");
        try
        {
            using var doc = JsonDocument.Parse(length == 0 ? "{}"u8.ToArray() : body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return ("400 Bad Request", "{}");
            return ("200 OK", await _handler(parts[2], doc.RootElement.Clone()));
        }
        catch (JsonException) { return ("400 Bad Request", "{}"); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ("500 Internal Server Error", JsonSerializer.Serialize(new { error = ex.Message }));
        }
    }

    private static async Task<string?> ReadHeader(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new List<byte>(512);
        var one = new byte[1];
        while (buffer.Count < MaxHeaderBytes)
        {
            if (await stream.ReadAsync(one, ct) == 0) return null;
            buffer.Add(one[0]);
            var c = buffer.Count;
            if (c >= 4 && buffer[c - 4] == '\r' && buffer[c - 3] == '\n' && buffer[c - 2] == '\r' && buffer[c - 1] == '\n')
                return Encoding.ASCII.GetString(buffer.ToArray(), 0, c - 4);
        }
        return null;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
