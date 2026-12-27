using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Terminal;

/// <summary>
/// WebView2 안의 xterm.js 와 주고받는 메시지를 맡는다.
/// 출력은 세션별로 모았다가 16ms 마다 한 번씩 보낸다. Claude 가 화면을 다시 그릴 때
/// 조각이 수백 개씩 나오는데, 조각마다 PostWebMessage 를 부르면 UI 스레드가 밀린다.
/// WebView2 가 준비되기 전에 만들어 둘 수 있다. 그 사이의 출력과 메시지는 모아 뒀다가 페이지가 뜨면 보낸다.
/// </summary>
public sealed class TerminalBridge : IDisposable
{
    // .local 은 mDNS 조회 대상이라 쓰지 않는다. WebView2 문서가 권하는 대로 예약 TLD .example 을 쓴다.
    public const string VirtualHost = "msm.example";

    private CoreWebView2? _web;
    private readonly ConcurrentDictionary<string, StringBuilder> _pending = new();
    private readonly DispatcherTimer _flushTimer;
    private bool _ready;
    private readonly List<string> _beforeReady = [];
    private readonly HashSet<string> _firstOutputLogged = [];

    public event Action<string, string>? Input;
    public event Action<string, int, int>? Resized;
    public event Action? Ready;
    public event Action<int>? FocusRequested;
    public event Action<double, double>? RatiosChanged;
    public event Action<string>? Command;
    /// <summary>칸 머리 단추(세션 ID, restart · stop · more).</summary>
    public event Action<string, string>? PaneAction;

    public TerminalBridge()
    {
        _flushTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _flushTimer.Tick += (_, _) => Flush();
        _flushTimer.Start();
    }

    /// <summary>WebView2 가 준비되면 붙이고 페이지를 연다.</summary>
    public void Connect(CoreWebView2 web, string webRoot, string language = "ko")
    {
        _web = web;
        _web.SetVirtualHostNameToFolderMapping(VirtualHost, webRoot, CoreWebView2HostResourceAccessKind.Deny);
        _web.Settings.AreDefaultContextMenusEnabled = false;
        // F5·Ctrl+F·Ctrl+P 같은 브라우저 단축키를 끈다. 복사·붙여넣기는 이 설정과 무관하게 동작한다.
        _web.Settings.AreBrowserAcceleratorKeysEnabled = false;
        _web.Settings.IsStatusBarEnabled = false;
        _web.Settings.IsZoomControlEnabled = false;
        _web.WebMessageReceived += OnMessage;
        _web.Navigate($"https://{VirtualHost}/index.html?lang={Uri.EscapeDataString(language)}");
    }

    /// <summary>읽기 스레드에서 불러도 된다.</summary>
    public void QueueOutput(string sessionId, string text)
    {
        var sb = _pending.GetOrAdd(sessionId, _ => new StringBuilder());
        lock (sb) sb.Append(text);
    }

    public void Create(string sessionId) => Send(new { t = "create", id = sessionId });
    public void ApplyLayout(PaneLayout layout) =>
        Send(new { t = "layout", mode = layout.Mode, slots = layout.Slots, focus = layout.Focus, col = layout.ColumnRatio, row = layout.RowRatio });

    public void SetTitle(string sessionId, string title, string status, string activity = "idle", bool attention = false) =>
        Send(new { t = "title", id = sessionId, title, status, activity, attention });
    public void ShowExit(string sessionId, string text)
    {
        // 페이지가 뜨기 전에 끝난 세션도 출력이 종료 안내보다 먼저 가야 한다.
        Flush(force: true);
        Send(new { t = "exit", id = sessionId, text });
    }
    public void Remove(string sessionId)
    {
        _pending.TryRemove(sessionId, out _);
        Send(new { t = "dispose", id = sessionId });
    }

    /// <summary>시험 통로: 칸에서 친 것과 같은 길(xterm onData → Input)로 넣는다.</summary>
    public void SimulateInput(string sessionId, string data) => Input?.Invoke(sessionId, data);

    /// <summary>시험 통로: 페이지의 읽기 함수(window.__msm)를 불러 결과 JSON 을 받는다. UI 스레드에서 부른다.</summary>
    public async Task<string> ReadPageAsync(string expression)
    {
        if (_web is null || !_ready) return "null";
        Flush(force: true);
        return await _web.ExecuteScriptAsync(expression);
    }

    private void Flush(bool force = false)
    {
        if (!_ready && !force) return;
        foreach (var (id, sb) in _pending)
        {
            string text;
            lock (sb)
            {
                if (sb.Length == 0) continue;
                text = sb.ToString();
                sb.Clear();
            }
            Send(new { t = "out", id, data = text });
            // 사용자가 세션 내용을 처음 보게 되는 순간. 기동 시간은 결국 이 값으로 판단한다.
            if (_ready && _firstOutputLogged.Add(id))
                AppLog.Info($"첫 출력 표시 {id} · 프로세스 시작 후 {AppLog.SinceProcessStart.TotalMilliseconds:N0}ms");
        }
    }

    private void Send(object message)
    {
        var json = JsonSerializer.Serialize(message);
        if (!_ready)
        {
            _beforeReady.Add(json);
            return;
        }
        _web!.PostWebMessageAsJson(json);
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var root = doc.RootElement;
        switch (root.GetProperty("t").GetString())
        {
            case "ready":
                // 페이지가 스스로 잰 값: 탐색 시작부터 스크립트가 다 돌 때까지.
                if (root.TryGetProperty("ms", out var ms))
                    AppLog.Info($"페이지 스크립트 완료 · 탐색 시작 후 {ms.GetInt32()}ms");
                _ready = true;
                foreach (var json in _beforeReady)
                    _web!.PostWebMessageAsJson(json);
                _beforeReady.Clear();
                Ready?.Invoke();
                break;
            case "in":
                Input?.Invoke(root.GetProperty("id").GetString()!, root.GetProperty("data").GetString() ?? "");
                break;
            case "copy":
                // 페이지의 복사(골라 둔 글자 · CLI 의 OSC 52). 브라우저 클립보드 대신 WPF 클립보드에 넣는다.
                CopyToClipboard(root.GetProperty("text").GetString() ?? "");
                break;
            case "pasteRequest":
                var text = ReadClipboard();
                if (!string.IsNullOrEmpty(text))
                    Send(new { t = "paste", id = root.GetProperty("id").GetString(), text });
                break;
            case "drop":
                // 끌어다 놓은 파일. 페이지는 전체 경로를 모르므로 WebView2 가 함께 넘긴 파일 객체에서 읽는다.
                var paths = new List<string>();
                if (e.AdditionalObjects is { } objects)
                    foreach (var o in objects)
                        if (o is CoreWebView2File f && !string.IsNullOrEmpty(f.Path)) paths.Add(f.Path);
                if (paths.Count > 0)
                    Input?.Invoke(root.GetProperty("id").GetString()!, DropText.Format(paths));
                break;
            case "resize":
                Resized?.Invoke(root.GetProperty("id").GetString()!, root.GetProperty("cols").GetInt32(), root.GetProperty("rows").GetInt32());
                break;
            case "focus":
                FocusRequested?.Invoke(root.GetProperty("slot").GetInt32());
                break;
            case "command":
                Command?.Invoke(root.GetProperty("name").GetString() ?? "");
                break;
            case "paneAction":
                PaneAction?.Invoke(root.GetProperty("id").GetString()!, root.GetProperty("action").GetString() ?? "");
                break;
            case "ratios":
                RatiosChanged?.Invoke(root.GetProperty("col").GetDouble(), root.GetProperty("row").GetDouble());
                break;
        }
    }

    // 다른 프로그램이 클립보드를 잡고 있으면 COMException(CLIPBRD_E_CANT_OPEN) 이 난다. 잠깐씩 몇 번 다시 해 본다.
    private static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (var i = 0; i < 5; i++)
        {
            try { System.Windows.Clipboard.SetDataObject(text, true); return; }
            catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(30); }
        }
        AppLog.Info("클립보드에 넣지 못함(다른 프로그램이 잡고 있음)");
    }

    private static string ReadClipboard()
    {
        for (var i = 0; i < 5; i++)
        {
            try { return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : ""; }
            catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(30); }
        }
        return "";
    }

    public void Dispose()
    {
        _flushTimer.Stop();
        if (_web is not null)
            _web.WebMessageReceived -= OnMessage;
    }
}
