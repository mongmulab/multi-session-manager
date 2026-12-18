using System.Text.RegularExpressions;

namespace MultiSessionManager.Git;

/// <summary>
/// 같은 저장소를 따로 꺼낸 폴더(git worktree)에 새 브랜치를 만든다. 여러 AI 세션이 한 저장소에서 서로의 변경을 덮지 않게.
/// 폴더는 저장소 옆 <c>&lt;저장소&gt;-worktrees\&lt;이름&gt;</c>, 브랜치는 <c>msm/&lt;이름&gt;</c>. 지우는 일은 하지 않는다(사용자가 git worktree remove).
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
    public static (Created? Worktree, string? Error) Add(string root, string name)
    {
        if (!IsValidName(name)) return (null, "invalid-name");
        var path = PathFor(root, name);
        if (Directory.Exists(path) || File.Exists(path)) return (null, "exists");
        var branch = BranchPrefix + name;
        var r = GitCli.Run(root, TimeSpan.FromSeconds(120), "worktree", "add", "-b", branch, path, "HEAD");
        return r.Ok ? (new Created(path, branch), null) : (null, r.FirstErrorLine);
    }
}
