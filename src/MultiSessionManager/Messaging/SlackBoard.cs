using System.Text.Json.Nodes;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Messaging;

/// <summary>작업판 알림 한 통의 모양. 휴대폰 알림에는 첫 줄 글이, 대화에는 블록이 보인다.</summary>
public static class SlackBoard
{
    private const int ResultMax = 600;

    public static string Icon(BoardEventKind kind) => kind switch
    {
        BoardEventKind.Done => ":white_check_mark:",
        BoardEventKind.Blocked => ":no_entry:",
        BoardEventKind.Retry => ":repeat:",
        BoardEventKind.AutoAssigned => ":arrow_forward:",
        _ => ":checkered_flag:",
    };

    /// <summary>알림 머리 한 줄(Windows 알림에도 쓴다).</summary>
    public static string Line(BoardEvent e) => e.Kind switch
    {
        BoardEventKind.AllDone => Loc.F("board.event.allDone", e.Done, e.Blocked),
        BoardEventKind.Done => Loc.F("board.event.done", e.Task.Id, e.Task.Title),
        BoardEventKind.Blocked => Loc.F("board.event.blocked", e.Task.Id, e.Task.Title),
        BoardEventKind.Retry => Loc.F("board.event.retry", e.Task.Id, e.Task.Title, e.Task.Retries),
        _ => Loc.F("board.event.autoAssigned", e.Task.Id, e.Task.Title, e.Task.AssigneeTitle ?? ""),
    };

    /// <summary>머리 아래에 붙일 내용(결과 · 검증 · 브랜치). 없으면 빈 글.</summary>
    public static string Body(BoardEvent e)
    {
        if (e.Kind == BoardEventKind.AllDone)
            return Loc.F("board.event.totals", TaskBoard.DurationText(e.Time)) + (e.Tokens is { } sum ? " · " + Loc.T("board.tokens") + " " + TaskBoard.TokensText(sum) : "");
        if (e.Kind == BoardEventKind.AutoAssigned) return "";
        var t = e.Task;
        var parts = new List<string>();
        var text = e.Kind == BoardEventKind.Done ? t.Result : t.VerifyNote ?? t.Result;
        // 끝남은 답의 앞이, 막힘 · 다시 맡김은 실패 출력의 끝이 중요하다.
        if (text is { Length: > 0 })
            parts.Add(text.Length <= ResultMax ? text : e.Kind == BoardEventKind.Done ? text[..ResultMax] + "…" : "…" + text[^ResultMax..]);
        if (e.Kind == BoardEventKind.Done && t.VerifyNote is { Length: > 0 } note) parts.Add(Loc.T("board.verifyLabel") + " " + note);
        if (e.Kind is BoardEventKind.Done or BoardEventKind.Blocked && TaskBoard.UsageLine(t, DateTimeOffset.Now) is { } usage) parts.Add(usage);
        return string.Join("\n", parts);
    }

    public static SlackPost Post(BoardEvent e)
    {
        var line = Line(e);
        var t = e.Task;
        var blocks = new JsonArray(SlackBlocks.Section($"{Icon(e.Kind)} *{SlackReplies.Escape(line)}*"));
        if (Body(e) is { Length: > 0 } body) blocks.Add(SlackBlocks.Section("```\n" + SlackReplies.Escape(body) + "\n```"));
        var meta = new List<string>();
        if (e.Kind != BoardEventKind.AllDone && t.AssigneeTitle is { } who) meta.Add(Loc.F("board.assignee", SlackReplies.Escape(who)));
        if (e.Kind != BoardEventKind.AllDone && t.Branch is { } branch) meta.Add($"`{SlackReplies.Escape(branch)}`");
        meta.Add(Loc.T("board.event.tail"));
        blocks.Add(SlackBlocks.Context(string.Join(" · ", meta)));
        return new SlackPost(line, blocks);
    }
}
