using System.IO;
using MultiSessionManager.Git;

namespace MultiSessionManager.Delegation;

/// <summary>
/// 작업판의 끝난 일들의 작업 트리 브랜치를 저장소의 지금 브랜치에 합친다. 사람이 작업판 창에서 누르고 확인할 때만 돈다
/// (에이전트 도구로는 열지 않는다). 충돌이 나면 그 합치기만 거두고(merge --abort) 멈춘다. 되돌리기는 합치기 전 커밋으로.
/// </summary>
public static class BoardMerge
{
    public enum StepKind { Merged, AlreadyIn, Missing, Conflict, Failed }

    /// <param name="Conflicts">충돌한 파일(Conflict 일 때).</param>
    /// <param name="Error">git 이 낸 첫 줄(Failed 일 때).</param>
    public sealed record Step(BoardTask Task, StepKind Kind, IReadOnlyList<string> Conflicts, string? Error = null);

    /// <param name="Before">합치기 전 HEAD 커밋. 되돌릴 때 쓴다.</param>
    public sealed record Outcome(string Root, string Base, string Before, IReadOnlyList<Step> Steps)
    {
        public Step? Stopped => Steps.LastOrDefault(s => s.Kind is StepKind.Conflict or StepKind.Failed);
        public IReadOnlyList<BoardTask> Merged => Steps.Where(s => s.Kind == StepKind.Merged).Select(s => s.Task).ToList();
        /// <summary>합친 것과 이미 들어 있던 것: 판에 합침으로 적는다.</summary>
        public IReadOnlyList<BoardTask> In => Steps.Where(s => s.Kind is StepKind.Merged or StepKind.AlreadyIn).Select(s => s.Task).ToList();
    }

    /// <summary>합칠 수 있는 일: 끝남(확인됨) · 작업 트리 브랜치가 남아 있음 · 아직 합치지 않음. 저장소마다, after 순서대로(같으면 만든 순).</summary>
    public static IReadOnlyList<(string Root, IReadOnlyList<BoardTask> Tasks)> Candidates(IEnumerable<BoardTask> tasks)
    {
        var ready = tasks.Where(Mergeable).ToList();
        return ready.GroupBy(t => t.Root!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, Ordered(g.ToList())))
            .ToList();
    }

    public static bool Mergeable(BoardTask t) =>
        t is { Status: BoardStatus.Done, Unconfirmed: false, WorktreeRemoved: false, MergedAt: null, Root: not null, Branch: not null };

    /// <summary>앞선 일이 먼저. 같은 무리 밖의 앞선 일은 따지지 않는다. 남는 것(있을 수 없지만)은 만든 순으로 뒤에.</summary>
    private static IReadOnlyList<BoardTask> Ordered(List<BoardTask> tasks)
    {
        var left = tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        var ids = left.Select(t => t.Id).ToHashSet();
        var done = new HashSet<string>();
        var result = new List<BoardTask>();
        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(t => t.After.All(a => !ids.Contains(a) || done.Contains(a))) ?? left[0];
            left.Remove(next);
            done.Add(next.Id);
            result.Add(next);
        }
        return result;
    }

    /// <summary>합치기 전 저장소 점검. 문제가 없으면 (null, 지금 브랜치, HEAD 커밋).</summary>
    /// <returns>Error: detached · merging · dirty · 또는 git 의 첫 줄.</returns>
    public static (string? Error, string Base, string Head) Check(string root)
    {
        var b = GitCli.Run(root, TimeSpan.FromSeconds(10), "symbolic-ref", "--quiet", "--short", "HEAD");
        if (!b.Ok) return ("detached", "", "");
        var head = GitCli.Run(root, TimeSpan.FromSeconds(10), "rev-parse", "HEAD");
        if (!head.Ok) return (head.FirstErrorLine, "", "");
        if (GitCli.Run(root, TimeSpan.FromSeconds(10), "rev-parse", "-q", "--verify", "MERGE_HEAD").Ok) return ("merging", "", "");
        var status = GitCli.Run(root, TimeSpan.FromSeconds(30), "status", "--porcelain", "--untracked-files=no");
        if (!status.Ok) return (status.FirstErrorLine, "", "");
        if (status.Output.Trim().Length > 0) return ("dirty", "", "");
        return (null, b.Output.Trim(), head.Output.Trim());
    }

    /// <summary>작업 트리 폴더에 커밋하지 않은 변경(추적하는 파일)이 몇 개인지. 폴더가 없으면 0. 이 변경은 합치기에 들어가지 않는다.</summary>
    public static int Uncommitted(string? folder)
    {
        if (folder is null || !Directory.Exists(folder)) return 0;
        var r = GitCli.Run(folder, TimeSpan.FromSeconds(30), "status", "--porcelain", "--untracked-files=no");
        return r.Ok ? r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;
    }

    /// <summary>
    /// 차례로 합친다. 브랜치가 없으면 건너뛰고, 이미 들어 있으면 적기만 한다. 충돌 · 실패에서 멈추고 그 합치기는 거둔다.
    /// 먼저 <see cref="Check"/> 를 통과해야 한다.
    /// </summary>
    /// <param name="message">합치기 커밋 글(일마다).</param>
    public static Outcome Run(string root, string @base, string before, IReadOnlyList<BoardTask> tasks, Func<BoardTask, string> message)
    {
        var steps = new List<Step>();
        foreach (var t in tasks)
        {
            var branch = t.Branch!;
            if (!GitCli.Run(root, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch).Ok)
            {
                steps.Add(new Step(t, StepKind.Missing, []));
                continue;
            }
            if (GitCli.Run(root, "merge-base", "--is-ancestor", "refs/heads/" + branch, "HEAD").Ok)
            {
                steps.Add(new Step(t, StepKind.AlreadyIn, []));
                continue;
            }
            var r = GitCli.Run(root, TimeSpan.FromMinutes(5), "merge", "--no-ff", "--no-edit", "-m", message(t), "refs/heads/" + branch);
            if (r.Ok)
            {
                steps.Add(new Step(t, StepKind.Merged, []));
                continue;
            }
            var conflicts = GitCli.Run(root, "diff", "--name-only", "--diff-filter=U").Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (GitCli.Run(root, "rev-parse", "-q", "--verify", "MERGE_HEAD").Ok) GitCli.Run(root, "merge", "--abort");
            steps.Add(conflicts.Count > 0 ? new Step(t, StepKind.Conflict, conflicts) : new Step(t, StepKind.Failed, [], FailedWhy(r)));
            break;
        }
        return new Outcome(root, @base, before, steps);
    }

    /// <summary>
    /// 실패 까닭 한 줄. 추적하지 않는 파일 · 커밋하지 않은 변경이 막았으면 git 이 다음 줄들(탭으로 시작)에 적은 파일 이름을 붙인다.
    /// </summary>
    public static string FailedWhy(GitCli.Result r)
    {
        var text = r.Error.Length > 0 ? r.Error : r.Output;
        var files = text.Replace("\r", "").Split('\n').Where(l => l.StartsWith('\t')).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (files.Count == 0) return r.FirstErrorLine;
        var list = string.Join(", ", files.Take(10)) + (files.Count > 10 ? $" (+{files.Count - 10})" : "");
        return text.Contains("untracked working tree files", StringComparison.Ordinal)
            ? Localization.Loc.F("board.mergeUntracked", list)
            : r.FirstErrorLine + " " + list;
    }

    /// <summary>합치기 전 커밋으로 되돌린다. 브랜치가 그대로일 때만(사람이 그새 바꿨으면 손대지 않는다). 실패하면 그 까닭.</summary>
    public static string? Undo(string root, string @base, string before)
    {
        var b = GitCli.Run(root, TimeSpan.FromSeconds(10), "symbolic-ref", "--quiet", "--short", "HEAD");
        if (!b.Ok || b.Output.Trim() != @base) return "branch-changed";
        var r = GitCli.Run(root, TimeSpan.FromMinutes(2), "reset", "--hard", before);
        return r.Ok ? null : r.FirstErrorLine;
    }
}
