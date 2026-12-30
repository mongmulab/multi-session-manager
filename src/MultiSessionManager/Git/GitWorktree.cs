using System.Text.RegularExpressions;

namespace MultiSessionManager.Git;

/// <summary>
/// 같은 저장소를 따로 꺼낸 폴더(git worktree)에 새 브랜치를 만든다. 여러 AI 세션이 한 저장소에서 서로의 변경을 덮지 않게.
/// 폴더는 저장소 옆 <c>&lt;저장소&gt;-worktrees\&lt;이름&gt;</c>, 브랜치는 <c>msm/&lt;이름&gt;</c>. 지우는 것은 사용자가 확인한 비교 실행 정리뿐이다(<see cref="Remove"/>).
/// </summary>
public static partial class GitWorktree
{
    public const string BranchPrefix = "msm/";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,49}$")]
    private static partial Regex NamePattern();

    /// <summary>폴더가 git 저장소(또는 그 안)면 저장소 최상위 폴더, 아니면 null.</summary>
    public static string? RepositoryRoot(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        var r = GitCli.Run(directory, TimeSpan.FromSeconds(5), "rev-parse", "--show-toplevel");
        if (!r.Ok) return null;
        var root = r.Output.Trim();
        return root.Length == 0 ? null : Path.GetFullPath(root);
    }

    public static bool IsValidName(string name) =>
        NamePattern().IsMatch(name) && !name.Contains("..") && !name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) && !name.EndsWith('.');

    public static string SuggestName(DateTime now) => "task-" + now.ToString("MMdd-HHmm");

    public static string PathFor(string root, string name)
    {
        root = Path.GetFullPath(root).TrimEnd('\\', '/');
        var parent = Path.GetDirectoryName(root) ?? root;
        return Path.Combine(parent, Path.GetFileName(root) + "-worktrees", name);
    }

    public sealed record Created(string Path, string Branch);

    /// <summary>만든다. 이름이 틀렸거나 폴더가 이미 있으면 git 을 부르기 전에 거절하고, git 이 실패하면 그 첫 줄을 돌려준다.</summary>
    /// <param name="start">새 브랜치를 시작할 곳(기본 HEAD). 작업판이 앞선 일의 브랜치에서 이어 갈 때 쓴다.</param>
    public static (Created? Worktree, string? Error) Add(string root, string name, string start = "HEAD")
    {
        if (!IsValidName(name)) return (null, "invalid-name");
        var path = PathFor(root, name);
        if (Directory.Exists(path) || File.Exists(path)) return (null, "exists");
        var branch = BranchPrefix + name;
        var r = GitCli.Run(root, TimeSpan.FromSeconds(120), "worktree", "add", "-b", branch, path, start);
        return r.Ok ? (new Created(path, branch), null) : (null, r.FirstErrorLine);
    }

    /// <summary>
    /// 이 앱이 만든 작업 트리와 그 브랜치를 지운다. 커밋하지 않은 변경 · 합치지 않은 커밋도 함께 버린다(부르는 쪽이 먼저 묻는다).
    /// 폴더가 <c>&lt;저장소&gt;-worktrees\&lt;이름&gt;</c>, 브랜치가 <c>msm/&lt;이름&gt;</c> 이고 git 이 그 작업 트리를 알 때만 지운다.
    /// 실패하면 그 첫 줄을 돌려준다. 폴더가 이미 없으면 브랜치만 지운다.
    /// </summary>
    public static string? Remove(string root, string path, string branch)
    {
        var name = Path.GetFileName(Path.GetFullPath(path).TrimEnd('\\', '/'));
        if (!IsValidName(name) || branch != BranchPrefix + name
            || !string.Equals(Path.GetFullPath(path).TrimEnd('\\', '/'), PathFor(root, name), StringComparison.OrdinalIgnoreCase))
            return "not-ours";
        if (Directory.Exists(path))
        {
            if (!Lists(root, path)) return "not-a-worktree";
            var r = GitCli.Run(root, TimeSpan.FromSeconds(120), "worktree", "remove", "--force", path);
            if (!r.Ok) return r.FirstErrorLine;
        }
        else
        {
            GitCli.Run(root, "worktree", "prune");
        }
        var exists = GitCli.Run(root, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch).Ok;
        if (!exists) return null;
        var b = GitCli.Run(root, "branch", "-D", branch);
        return b.Ok ? null : b.FirstErrorLine;
    }

    private static bool Lists(string root, string path)
    {
        var r = GitCli.Run(root, "worktree", "list", "--porcelain");
        if (!r.Ok) return false;
        var full = Path.GetFullPath(path).TrimEnd('\\', '/');
        return r.Output.Split('\n').Where(l => l.StartsWith("worktree ", StringComparison.Ordinal))
            .Any(l => string.Equals(Path.GetFullPath(l[9..].Trim()).TrimEnd('\\', '/'), full, StringComparison.OrdinalIgnoreCase));
    }
}
