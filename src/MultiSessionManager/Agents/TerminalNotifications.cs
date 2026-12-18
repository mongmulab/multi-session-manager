namespace MultiSessionManager.Agents;

/// <summary>
/// 터미널 알림(OSC 9: <c>ESC ] 9 ; 글 BEL</c>)을 출력에서 골라낸다. Hook 이 없는 CLI(Codex)가 턴을 끝내거나
/// 승인을 물을 때 이 알림을 보내게 하고, 앱은 그 글로 상태를 정한다. 알림은 출력 조각 사이에 걸쳐 올 수 있어 남은 부분을 들고 있는다.
/// </summary>
public sealed class OscNotificationScanner
{
    private const string Start = "\u001b]9;";
    private const int MaxPending = 8192;
    private string _carry = "";

    public IReadOnlyList<string> Feed(string chunk)
    {
        var text = _carry + chunk;
        _carry = "";
        List<string>? found = null;
        var at = 0;
        while (true)
        {
            var start = text.IndexOf(Start, at, StringComparison.Ordinal);
            if (start < 0)
            {
                _carry = PartialStart(text, at);
                break;
            }
            var body = start + Start.Length;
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
            if (!IsSubCommand(payload)) (found ??= []).Add(payload);
            at = end + (end == bel ? 1 : 2);
        }
        return found ?? (IReadOnlyList<string>)[];
    }

    // 조각 끝이 "ESC", "ESC ]", "ESC ] 9" 처럼 시작 표시의 앞부분이면 다음 조각과 이어 본다.
    private static string PartialStart(string text, int from)
    {
        for (var n = Math.Min(Start.Length - 1, text.Length - from); n > 0; n--)
            if (string.CompareOrdinal(text, text.Length - n, Start, 0, n) == 0)
                return text[^n..];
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
}
