using MultiSessionManager.Localization;

namespace MultiSessionManager.Delegation;

/// <summary>작업판 묶음 안의 일 하나. After 는 같은 묶음 안 앞선 일의 순번(0부터, 자기보다 앞만).</summary>
public sealed class BoardTemplateTask
{
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Verify { get; set; }
    public List<int> After { get; set; } = [];
}

/// <summary>
/// 자주 쓰는 일 묶음(예: 구현 → 시험 → 문서). 지금 판의 일들을 순서 · 검증 명령째로 이름을 붙여 설정에 두고,
/// 불러오면 판에 새 번호로 다시 올린다. 맡기기는 하지 않는다(나눠 맡기기 목표로 넘긴다).
/// </summary>
public sealed class BoardTemplate
{
    public const int MaxTemplates = 20;
    public const int MaxNameChars = 40;

    public string Name { get; set; } = "";
    public List<BoardTemplateTask> Tasks { get; set; } = [];

    /// <summary>판의 일들로 묶음을 만든다. 앞선 일 가운데 이 목록에 없는 것은 뺀다.</summary>
    public static BoardTemplate From(string name, IReadOnlyList<BoardTask> tasks)
    {
        var index = tasks.Select((t, i) => (t.Id, i)).ToDictionary(p => p.Id, p => p.i);
        return new BoardTemplate
        {
            Name = name.Trim(),
            Tasks = tasks.Take(TaskBoard.MaxTasks).Select((t, i) => new BoardTemplateTask
            {
                Title = t.Title,
                Detail = t.Detail,
                Verify = t.Verify,
                After = t.After.Where(index.ContainsKey).Select(a => index[a]).Where(a => a < i).Distinct().ToList(),
            }).ToList(),
        };
    }

    /// <summary>설정 파일에서 읽은 값을 다듬는다: 빈 이름 · 빈 일 · 앞이 아닌 순번 · 넘치는 길이를 버린다.</summary>
    public static List<BoardTemplate> Normalize(IEnumerable<BoardTemplate>? templates)
    {
        var result = new List<BoardTemplate>();
        foreach (var t in templates ?? [])
        {
            var name = (t.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > MaxNameChars || result.Any(r => r.Name == name)) continue;
            var tasks = (t.Tasks ?? []).Where(x => !string.IsNullOrWhiteSpace(x.Title)).Take(TaskBoard.MaxTasks).ToList();
            for (var i = 0; i < tasks.Count; i++)
            {
                var x = tasks[i];
                x.Title = x.Title.Trim().Replace('\n', ' ');
                if (x.Title.Length > TaskBoard.MaxTitleChars) x.Title = x.Title[..TaskBoard.MaxTitleChars];
                x.Detail ??= "";
                if (x.Detail.Length > TaskBoard.MaxDetailChars) x.Detail = x.Detail[..TaskBoard.MaxDetailChars];
                if (x.Verify is { Length: > TaskBoard.MaxVerifyChars }) x.Verify = null;
                x.After = (x.After ?? []).Where(a => a >= 0 && a < i).Distinct().ToList();
            }
            if (tasks.Count == 0) continue;
            result.Add(new BoardTemplate { Name = name, Tasks = tasks });
            if (result.Count >= MaxTemplates) break;
        }
        return result;
    }

    /// <summary>목록에 보일 한 줄: "이름 (일 3개)".</summary>
    public string Label => Loc.F("board.templateLabel", Name, Tasks.Count);

    /// <summary>불러온 일들을 나눠 맡기기 목표로 넘길 글.</summary>
    public static string Goal(IReadOnlyList<string> ids) => Loc.F("board.templateGoal", string.Join(", ", ids));
}
