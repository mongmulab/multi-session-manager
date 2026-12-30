using System.IO;
using System.Text;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Delegation;

/// <summary>
/// 작업판 결과 보고서(마크다운 한 장): 합계, 일마다 상태 · 맡은 세션 · 브랜치 · 검증 · 시간 · 토큰 표, 그리고 일마다 결과.
/// PR 본문이나 기록에 그대로 붙일 수 있게 만든다. 작업판 창의 [보고서]와 모두 끝남 때 앱이 쓴다.
/// </summary>
public static class BoardReport
{
    public const int ResultMax = 2000;

    public static string Build(IReadOnlyList<BoardTask> tasks, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(Loc.F("report.title", now.ToString("yyyy-MM-dd HH:mm"))).Append("\n\n");
        var done = tasks.Count(t => t.Status == BoardStatus.Done && !t.Unconfirmed);
        var blocked = tasks.Count(t => t.Status == BoardStatus.Blocked);
        var open = tasks.Count(t => t.Status is BoardStatus.Todo or BoardStatus.Doing);
        var unconfirmed = tasks.Count(t => t.Unconfirmed);
        sb.Append(Loc.F("report.counts", tasks.Count, done, blocked, open, unconfirmed)).Append('\n');
        var time = TimeSpan.Zero;
        Usage.TaskTokens? tokens = null;
        foreach (var t in tasks)
        {
            if (t.FinishedAt is not null && t.Elapsed(now) is { } e) time += e;
            if (t.Tokens is { } k) tokens = tokens is null ? k : tokens + k;
        }
        if (time > TimeSpan.Zero) sb.Append(Loc.F("report.time", TaskBoard.DurationText(time))).Append('\n');
        if (tokens is not null) sb.Append(Loc.F("report.tokens", TaskBoard.TokensText(tokens))).Append('\n');
        if (tasks.Count == 0) return sb.Append('\n').Append(Loc.T("board.empty")).Append('\n').ToString();

        sb.Append("\n| ").Append(string.Join(" | ", Loc.T("report.colId"), Loc.T("report.colTitle"), Loc.T("report.colStatus"), Loc.T("report.colAssignee"),
            Loc.T("report.colBranch"), Loc.T("report.colVerify"), Loc.T("report.colTime"), Loc.T("report.colTokens"))).Append(" |\n");
        sb.Append("|---|---|---|---|---|---|---|---|\n");
        foreach (var t in tasks)
        {
            sb.Append("| ").Append(string.Join(" | ",
                t.Id,
                Cell(t.Title),
                Status(t),
                Cell(t.AssigneeTitle ?? "-"),
                Branch(t),
                Cell(Verify(t)),
                t.Elapsed(now) is { } e ? TaskBoard.DurationText(e) + (t.FinishedAt is null ? " " + Loc.T("report.soFar") : "") : "-",
                t.Tokens is { } k ? $"{k.Input:N0} / {k.CacheRead:N0} / {k.Output:N0}" : "-")).Append(" |\n");
        }
        sb.Append('\n').Append(Loc.T("report.tokensNote")).Append('\n');

        foreach (var t in tasks)
        {
            sb.Append("\n## ").Append(t.Id).Append(' ').Append(t.Title.Replace('\n', ' ')).Append("\n\n");
            if (t.After.Count > 0) sb.Append(Loc.F("report.after", string.Join(", ", t.After))).Append("\n\n");
            if (t.Detail.Length > 0) sb.Append(Quote(Clip(t.Detail))).Append("\n\n");
            sb.Append("**").Append(Loc.T("report.result")).Append("**\n\n");
            sb.Append(t.Result is { Length: > 0 } r ? Fence(Clip(r)) : Loc.T("report.noResult")).Append('\n');
            if (t.VerifyNote is { Length: > 0 } note) sb.Append('\n').Append(Loc.T("board.verifyLabel")).Append(' ').Append(Fence(Clip(note))).Append('\n');
            if (t.MergeNote is { Length: > 0 } m) sb.Append('\n').Append(Loc.F("board.mergeNoteLine", m)).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>보고서를 폴더에 쓴다(<c>board-yyyyMMdd-HHmmss.md</c>). 쓴 파일 경로. 실패하면 null.</summary>
    public static string? Save(string folder, string text, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"board-{now:yyyyMMdd-HHmmss}.md");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("작업판 보고서를 쓰지 못했습니다", ex);
            return null;
        }
    }

    /// <summary>보고서 폴더: 작업판 파일 옆 reports.</summary>
    public static string Folder(string boardFile) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(boardFile)) ?? ".", "reports");

    private static string Status(BoardTask t) =>
        TaskBoard.StatusText(t.Status) + (t.Unconfirmed ? " " + Loc.T("board.unconfirmed") : "");

    private static string Branch(BoardTask t)
    {
        if (t.Branch is null) return "-";
        var b = "`" + t.Branch + "`";
        if (t.MergedInto is { } into) return b + " " + Loc.F("board.mergedLine", into);
        if (t.WorktreeRemoved) return b + " " + Loc.T("report.removed");
        return b;
    }

    private static string Verify(BoardTask t)
    {
        if (t.VerifyCommands.Count == 0) return "-";
        var first = t.VerifyNote?.Split('\n')[0];
        return first is { Length: > 0 } ? first : string.Join(" · ", t.VerifyCommands);
    }

    /// <summary>표 칸: 줄바꿈 · 세로줄을 칸 안에 맞게.</summary>
    private static string Cell(string s)
    {
        s = s.Replace("\r", "").Replace('\n', ' ').Replace("|", "\\|");
        return s.Length > 120 ? s[..120] + "…" : s;
    }

    private static string Clip(string s) => s.Length > ResultMax ? s[..ResultMax] + "\n…" : s;

    private static string Quote(string s) => "> " + s.Replace("\r", "").Replace("\n", "\n> ");

    /// <summary>코드 울타리. 글 안의 ``` 보다 길게 둘러 깨지지 않게.</summary>
    private static string Fence(string s)
    {
        var fence = "```";
        while (s.Contains(fence)) fence += "`";
        return fence + "\n" + s.Replace("\r", "").TrimEnd() + "\n" + fence;
    }
}
