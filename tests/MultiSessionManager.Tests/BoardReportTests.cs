using MultiSessionManager.Delegation;
using MultiSessionManager.Usage;

namespace MultiSessionManager.Tests;

public sealed class BoardReportTests : TempDirTest
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 0, 0, TimeSpan.FromHours(9));

    private static List<BoardTask> Sample() =>
    [
        new()
        {
            Id = "t-0001", Title = "make delta | file", Status = BoardStatus.Done, AssigneeTitle = "app · t-0001 · Claude",
            Branch = "msm/board-0001", MergedInto = "main", MergedAt = Now, WorktreeRemoved = true,
            StartedAt = Now.AddMinutes(-20), FinishedAt = Now.AddMinutes(-8), Tokens = new TaskTokens(1200, 34000, 560),
            VerifyCommand = "dotnet test", VerifyNote = "통과 (dotnet test)", Result = "made it\n```\ncode\n```",
        },
        new()
        {
            Id = "t-0002", Title = "append epsilon", Status = BoardStatus.Blocked, After = ["t-0001"], AssigneeTitle = "worker",
            StartedAt = Now.AddMinutes(-8), FinishedAt = Now.AddMinutes(-2), Result = "토큰 상한을 넘어 턴을 멈췄습니다",
            MergeNote = "main 와 충돌: a.txt",
        },
        new() { Id = "t-0003", Title = "write docs", Status = BoardStatus.Doing, StartedAt = Now.AddMinutes(-1), Detail = "line one\nline two" },
        new() { Id = "t-0004", Title = "unchecked", Status = BoardStatus.Done, Unconfirmed = true },
    ];

    [Fact]
    public void Report_has_totals_a_row_per_task_and_each_result()
    {
        var text = BoardReport.Build(Sample(), Now);

        Assert.StartsWith("# ", text);
        Assert.Contains("2026-12-30 18:00", text);
        // 끝남은 확인된 것만, 확인 전은 따로.
        Assert.Contains("일 4개: 끝남 1 · 막힘 1 · 남음 1 · 확인 전 1", text);
        Assert.Contains("18분 0초", text);
        Assert.Contains("1,200", text);
        Assert.Contains("| t-0001 | make delta \\| file |", text);
        Assert.Contains("`msm/board-0001` main 에 합침", text);
        Assert.Contains("1,200 / 34,000 / 560", text);
        Assert.Contains("통과 (dotnet test)", text);
        Assert.Contains("(지금까지)", text);
        Assert.Contains("확인 전", text);
        Assert.Contains("앞선 일: t-0001", text);
        Assert.Contains("> line one\n> line two", text);
        Assert.Contains("main 와 충돌: a.txt", text);
        // 결과 안의 ``` 때문에 울타리가 깨지지 않는다.
        Assert.Contains("````\nmade it\n```\ncode\n```\n````", text);
        Assert.Contains("(결과 없음)", text);
        // 표 줄마다 칸 수가 같다.
        var rows = text.Split('\n').Where(l => l.StartsWith("| t-")).ToList();
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal(9, r.Replace("\\|", "").Count(c => c == '|')));
    }

    [Fact]
    public void Long_results_are_clipped_and_empty_boards_say_so()
    {
        var tasks = new List<BoardTask> { new() { Id = "t-1", Title = "x", Status = BoardStatus.Done, Result = new string('a', 5000) } };
        var text = BoardReport.Build(tasks, Now);
        Assert.DoesNotContain(new string('a', BoardReport.ResultMax + 1), text);
        Assert.Contains("…", text);
        Assert.Contains(Localization.Loc.T("board.empty"), BoardReport.Build([], Now));
    }

    [Fact]
    public void Saves_next_to_the_board_file()
    {
        var folder = BoardReport.Folder(Path.Combine(Dir, "board.json"));
        Assert.Equal(Path.Combine(Dir, "reports"), folder);
        var path = BoardReport.Save(folder, "# r\n", Now);
        Assert.Equal(Path.Combine(folder, "board-20261230-180000.md"), path);
        Assert.Equal("# r\n", File.ReadAllText(path!));
    }
}
