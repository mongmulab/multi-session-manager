namespace MultiSessionManager.Agents;

/// <summary>터미널 알림 하나: OSC 번호(9 · 7501)와 그 글.</summary>
public readonly record struct TerminalNotice(int Code, string Text);

/// <summary>
/// 터미널 알림을 출력에서 골라낸다. Hook 이 없는 CLI(Codex)가 턴을 끝내거나 승인을 물을 때 보내는 것이다.
/// OSC 9(<c>ESC ] 9 ; 글 BEL</c>)는 알림 글, OSC 7501(<c>ESC ] 7501 ; state=done:app=codex BEL</c>, Codex 0.180~)은 상태다.
/// 알림은 출력 조각 사이에 걸쳐 올 수 있어 남은 부분을 들고 있는다.
/// </summary>
public sealed class OscNotificationScanner
{
    private const string Esc = "\u001b]";
    private const int MaxPending = 8192;
    private string _carry = "";

    /// <summary>OSC 9 알림 글만.</summary>
    public IReadOnlyList<string> Feed(string chunk) => FeedAll(chunk).Where(n => n.Code == 9).Select(n => n.Text).ToList();

    public IReadOnlyList<TerminalNotice> FeedAll(string chunk)
    {
        var text = _carry + chunk;
        _carry = "";
        List<TerminalNotice>? found = null;
        var at = 0;
        while (true)
        {
            var start = text.IndexOf(Esc, at, StringComparison.Ordinal);
            if (start < 0)
            {
                _carry = PartialStart(text, at);
                break;
            }
            var digits = start + Esc.Length;
            var semi = digits;
            while (semi < text.Length && semi - digits <= 4 && char.IsAsciiDigit(text[semi])) semi++;
            if (semi >= text.Length)
            {
                // "ESC ] 75" 처럼 번호가 끝나기 전에 조각이 끊겼다.
                _carry = text[start..];
                break;
            }
            var code = text[semi] == ';' && semi > digits && int.TryParse(text.AsSpan(digits, semi - digits), out var n) ? n : -1;
            if (code is not (9 or 7501))
            {
                at = digits;
                continue;
            }
            var body = semi + 1;
            var bel = text.IndexOf('\u0007', body);
            var st = text.IndexOf("\u001b\\", body, StringComparison.Ordinal);
            var end = bel < 0 ? st : st < 0 ? bel : Math.Min(bel, st);
            if (end < 0)
            {
                // 끝이 아직 안 왔다. 너무 길면(깨진 출력) 버린다.
                var rest = text[start..];
                _carry = rest.Length <= MaxPending ? rest : "";
                break;
            }
            var payload = text[body..end];
            // ConEmu 식 "9;4;..." (진행 표시) 같은 숫자 하위 명령은 알림이 아니다.
            if (code == 7501 || !IsSubCommand(payload)) (found ??= []).Add(new TerminalNotice(code, payload));
            at = end + (end == bel ? 1 : 2);
        }
        return found ?? (IReadOnlyList<TerminalNotice>)[];
    }

    // 조각 끝이 "ESC", "ESC ]" 처럼 시작 표시의 앞부분이면 다음 조각과 이어 본다.
    private static string PartialStart(string text, int from)
    {
        if (text.Length > from && text[^1] == '\u001b') return "\u001b";
        return "";
    }

    private static bool IsSubCommand(string payload)
    {
        var semi = payload.IndexOf(';');
        return semi > 0 && payload[..semi].All(char.IsAsciiDigit);
    }
}

/// <summary>Codex TUI 알림 글 → 상태. 글은 Codex 0.174 기준("Approval requested: …", "Question: …", 그 밖은 턴 끝).</summary>
public static class CodexNotifications
{
    /// <summary>Codex 가 이 알림을 터미널로 보내게 하는 설정. 하위 명령(resume) 앞에 둔다.</summary>
    public static IReadOnlyList<string> Arguments { get; } =
    [
        "-c", "tui.notifications=true",
        "-c", "tui.notification_method=\"osc9\"",
        // 기본(unfocused)은 터미널이 포커스를 알려 줘야 판단한다. 앱이 보고 있는지는 앱이 따로 가린다.
        "-c", "tui.notification_condition=\"always\"",
    ];

    public static AgentActivity Classify(string message)
    {
        var m = message.TrimStart();
        if (m.StartsWith("Approval requested", StringComparison.OrdinalIgnoreCase) ||
            m.StartsWith("Question", StringComparison.OrdinalIgnoreCase) ||
            m.StartsWith("Plan mode prompt", StringComparison.OrdinalIgnoreCase))
            return AgentActivity.NeedsInput;
        return AgentActivity.Waiting;
    }

    /// <summary>
    /// OSC 7501 상태 글 → 상태. <c>working</c> 일 시작, <c>done</c> 턴 끝, <c>blocked</c> 승인 · 질문 대기.
    /// <c>idle</c>(첫 화면) · <c>clear</c>(막힘 풀림)는 일을 했다는 뜻이 아니라 상태를 바꾸지 않는다(null).
    /// </summary>
    public static AgentActivity? ClassifyState(string payload)
    {
        foreach (var part in payload.Split(':'))
        {
            if (!part.StartsWith("state=", StringComparison.Ordinal)) continue;
            return part[6..] switch
            {
                "working" => AgentActivity.Working,
                "done" => AgentActivity.Waiting,
                "blocked" => AgentActivity.NeedsInput,
                _ => null,
            };
        }
        return null;
    }

    /// <summary>알림 하나 → 상태. 바꿀 것이 없으면 null.</summary>
    public static AgentActivity? Classify(TerminalNotice notice) =>
        notice.Code == 7501 ? ClassifyState(notice.Text) : Classify(notice.Text);
}

/// <summary>
/// 세션 하나의 Codex 알림을 차례로 받아 상태를 정한다. OSC 7501 <c>idle</c> 은 첫 화면에도 오지만,
/// <c>working</c> 뒤에 오면 턴이 끊긴 것이다(승인 거절 · Esc 는 <c>done</c> 없이 <c>idle</c> 로 끝난다).
/// 첫 화면의 확인(<c>id=startup/…</c>)이 풀리면(<c>clear</c>) 확인 필요 표시를 거둔다.
/// </summary>
public sealed class CodexStateTracker
{
    private bool _busy;
    private bool _startupBlocked;

    public AgentActivity? Next(TerminalNotice notice)
    {
        var hint = CodexNotifications.Classify(notice);
        if (notice.Code == 7501)
        {
            var parts = notice.Text.Split(':');
            if (hint is null && _busy && parts.Contains("state=idle")) hint = AgentActivity.Waiting;
            else if (hint is null && _startupBlocked && parts.Contains("state=clear")) hint = AgentActivity.Unknown;
            _startupBlocked = hint == AgentActivity.NeedsInput && !_busy && parts.Any(p => p.StartsWith("id=startup/", StringComparison.Ordinal))
                || (_startupBlocked && hint is null);
        }
        if (hint == AgentActivity.Working) _busy = true;
        else if (hint == AgentActivity.Waiting) _busy = false;
        return hint;
    }
}
