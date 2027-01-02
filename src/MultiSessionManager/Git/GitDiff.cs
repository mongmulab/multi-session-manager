using System.Text;

namespace MultiSessionManager.Git;

/// <summary>세션 폴더의 바뀐 파일과 파일별 diff 를 읽는다. 읽기만 하고 저장소를 바꾸지 않는다.</summary>
public static class GitDiff
{
    /// <summary>diff 한 번에 보여 줄 최대 크기. 넘으면 자르고 그 사실을 끝에 적는다.</summary>
    public const int MaxChars = 400_000;

    public sealed record FileChange(string Status, string Path, string? OldPath)
    {
        public bool Untracked => Status == "??";

        /// <summary>목록에 보일 한 글자(추가 A · 수정 M · 삭제 D · 이름 바꿈 R · 새 파일 ?).</summary>
        public string Letter => Untracked ? "?" : Status.Trim() is { Length: > 0 } s ? s[..1] : "M";

        public string Display => OldPath is null ? Path : $"{OldPath} → {Path}";
    }

    public enum LineKind { Context, Added, Removed, Hunk, Header, Note }

    public sealed record Line(LineKind Kind, string Text);

    /// <summary><c>git status --porcelain=v1 -z</c> 출력을 읽는다. 이름 바꿈은 새 이름 뒤에 옛 이름이 온다.</summary>
    public static IReadOnlyList<FileChange> ParseStatus(string porcelainZ)
    {
        var parts = porcelainZ.Split('\0');
        var list = new List<FileChange>();
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            if (entry.Length < 4) continue;
            var status = entry[..2];
            var path = entry[3..];
            string? old = null;
            if ((status[0] is 'R' or 'C' || status[1] is 'R' or 'C') && i + 1 < parts.Length)
                old = parts[++i];
            list.Add(new FileChange(status, path, old));
        }
        return list;
    }

    /// <summary>
    /// 비교 기준. Rev 는 커밋(세션 시작 때 찍은 작업 트리 사진이거나 기본 브랜치와 갈라진 곳)이고,
    /// Untracked 는 그때 이미 있던 추적 안 하는 파일의 크기 · 고친 시각이다. 그대로인 것은 바뀐 것으로 치지 않는다.
    /// </summary>
    public sealed record Baseline(string Rev, IReadOnlyDictionary<string, (long Size, DateTime Written)> Untracked)
    {
        public static Baseline Of(string rev) => new(rev, new Dictionary<string, (long, DateTime)>());
    }

    /// <summary>마지막 커밋 대비(스테이지 여부 무관)와 새 파일.</summary>
    public static (IReadOnlyList<FileChange> Changes, string? Error) Changes(string root) => Changes(root, null);

    /// <summary>기준이 있으면 기준 커밋과 지금 작업 트리를 비교한다. 없으면 마지막 커밋 대비.</summary>
    public static (IReadOnlyList<FileChange> Changes, string? Error) Changes(string root, Baseline? baseline)
    {
        var r = GitCli.Run(root, TimeSpan.FromSeconds(20), "-c", "core.quotepath=false", "status", "--porcelain=v1", "-z", "--untracked-files=all");
        if (!r.Ok) return (Array.Empty<FileChange>(), r.FirstErrorLine);
        var status = ParseStatus(r.Output);
        if (baseline is null) return (status, null);

        var d = GitCli.Run(root, TimeSpan.FromSeconds(20), "-c", "core.quotepath=false", "diff", "--name-status", "-z", "--no-renames", baseline.Rev, "--");
        if (!d.Ok) return (Array.Empty<FileChange>(), d.FirstErrorLine);
        var list = ParseNameStatus(d.Output).ToList();
        foreach (var u in status.Where(c => c.Untracked))
            if (!UnchangedSince(root, u.Path, baseline)) list.Add(u);
        return (list, null);
    }

    /// <summary><c>git diff --name-status -z --no-renames</c> 출력: 상태 글자와 경로가 번갈아 온다.</summary>
    public static IReadOnlyList<FileChange> ParseNameStatus(string nameStatusZ)
    {
        var parts = nameStatusZ.Split('\0');
        var list = new List<FileChange>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if (parts[i].Length == 0) break;
            list.Add(new FileChange(parts[i][..1] + " ", parts[i + 1], null));
        }
        return list;
    }

    private static bool UnchangedSince(string root, string relative, Baseline baseline)
    {
        if (!baseline.Untracked.TryGetValue(relative, out var then)) return false;
        var info = new FileInfo(Path.Combine(root, relative));
        return info.Exists && info.Length == then.Size && info.LastWriteTimeUtc == then.Written;
    }

    /// <summary>
    /// 지금 작업 트리를 기준으로 찍는다(세션 시작 때). <c>git stash create</c> 는 커밋 객체만 만들고
    /// 작업 트리 · 스테이지 · 스태시 목록은 건드리지 않는다. 바뀐 것이 없으면 HEAD 를 쓴다. 커밋이 없는 저장소면 null.
    /// </summary>
    public static Baseline? Snapshot(string root)
    {
        var stash = GitCli.Run(root, TimeSpan.FromSeconds(20), "stash", "create");
        var rev = stash.Ok ? stash.Output.Trim() : "";
        if (rev.Length == 0)
        {
            var head = GitCli.Run(root, TimeSpan.FromSeconds(5), "rev-parse", "--verify", "-q", "HEAD");
            if (!head.Ok || head.Output.Trim().Length == 0) return null;
            rev = head.Output.Trim();
        }
        var untracked = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        var (changes, error) = Changes(root);
        if (error is null)
            foreach (var c in changes.Where(c => c.Untracked))
            {
                var info = new FileInfo(Path.Combine(root, c.Path));
                if (info.Exists) untracked[c.Path] = (info.Length, info.LastWriteTimeUtc);
            }
        return new Baseline(rev, untracked);
    }

    /// <summary>기본 브랜치(origin/HEAD · main · master)와 갈라진 커밋. 지금 그 브랜치에 있거나 찾지 못하면 null.</summary>
    public static (Baseline? Base, string Branch) BranchBase(string root)
    {
        var candidates = new List<string>();
        var origin = GitCli.Run(root, TimeSpan.FromSeconds(5), "symbolic-ref", "-q", "--short", "refs/remotes/origin/HEAD");
        if (origin.Ok && origin.Output.Trim().Length > 0) candidates.Add(origin.Output.Trim());
        candidates.AddRange(["main", "master", "origin/main", "origin/master"]);
        var current = Branch(root);
        foreach (var name in candidates)
        {
            if (name == current) return (null, name);
            var mb = GitCli.Run(root, TimeSpan.FromSeconds(5), "merge-base", "HEAD", name);
            if (mb.Ok && mb.Output.Trim().Length > 0) return (Baseline.Of(mb.Output.Trim()), name);
        }
        return (null, "");
    }

    /// <summary>지금 브랜치 이름. 분리된 HEAD 면 짧은 커밋, 커밋이 없으면 빈 글.</summary>
    public static string Branch(string root)
    {
        var r = GitCli.Run(root, TimeSpan.FromSeconds(5), "rev-parse", "--abbrev-ref", "HEAD");
        var name = r.Ok ? r.Output.Trim() : "";
        if (name != "HEAD") return name;
        var sha = GitCli.Run(root, TimeSpan.FromSeconds(5), "rev-parse", "--short", "HEAD");
        return sha.Ok ? sha.Output.Trim() : "";
    }

    /// <summary>파일 하나의 diff(마지막 커밋 대비, 스테이지 여부 무관). 새 파일은 내용 전체를 추가로 보여 준다.</summary>
    public static IReadOnlyList<Line> DiffFor(string root, FileChange change) => DiffFor(root, change, null);

    /// <summary>파일 하나의 diff. 기준이 있으면 기준 커밋 대비.</summary>
    public static IReadOnlyList<Line> DiffFor(string root, FileChange change, Baseline? baseline)
    {
        if (change.Untracked) return NewFile(root, change.Path);
        var args = new List<string> { "-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", baseline?.Rev ?? "HEAD", "--" };
        if (change.OldPath is not null) args.Add(change.OldPath);
        args.Add(change.Path);
        var r = GitCli.Run(root, TimeSpan.FromSeconds(30), [.. args]);
        if (!r.Ok)
        {
            // 커밋이 하나도 없는 저장소: 스테이지된 것과 비교한다.
            var staged = GitCli.Run(root, TimeSpan.FromSeconds(30), "-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--cached", "--", change.Path);
            if (!staged.Ok) return [new Line(LineKind.Note, r.FirstErrorLine)];
            r = staged;
        }
        return r.Output.Length == 0 ? [new Line(LineKind.Note, "")] : Classify(r.Output);
    }

    /// <summary>
    /// 기준 대비 전체 변경을 unified diff 한 덩어리로 만든다(맡기기에서 리뷰어에게 보낸다).
    /// 새 파일은 내용 전체를 추가로 붙이고, 이진 파일은 이름만 적는다. 상한을 넘으면 자르고 truncated 를 켠다.
    /// </summary>
    public static (string Text, int Files, bool Truncated, string? Error) UnifiedText(string root, Baseline? baseline, int maxChars = MaxChars)
    {
        var (changes, error) = Changes(root, baseline);
        if (error is not null) return ("", 0, false, error);
        if (changes.Count == 0) return ("", 0, false, null);
        var sb = new StringBuilder();
        var tracked = changes.Where(c => !c.Untracked).ToList();
        if (tracked.Count > 0)
        {
            var args = new List<string> { "-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--no-renames", baseline?.Rev ?? "HEAD", "--" };
            args.AddRange(tracked.Select(c => c.Path));
            var r = GitCli.Run(root, TimeSpan.FromSeconds(60), [.. args]);
            if (!r.Ok) return ("", 0, false, r.FirstErrorLine);
            sb.Append(r.Output);
        }
        foreach (var u in changes.Where(c => c.Untracked))
        {
            if (sb.Length > maxChars) break;
            var path = u.Path.Replace('\\', '/');
            var lines = NewFile(root, u.Path);
            sb.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n');
            sb.Append("new file\n--- /dev/null\n+++ b/").Append(path).Append('\n');
            if (lines is [{ Kind: LineKind.Note, Text: "binary" }]) { sb.Append("Binary file\n"); continue; }
            var added = lines.Where(l => l.Kind == LineKind.Added).ToList();
            sb.Append("@@ -0,0 +1,").Append(added.Count).Append(" @@\n");
            foreach (var l in added) sb.Append(l.Text).Append('\n');
        }
        var text = sb.ToString();
        var truncated = text.Length > maxChars;
        if (truncated) text = text[..maxChars];
        return (text, changes.Count, truncated, null);
    }

    /// <summary>
    /// 기준 대비 바뀐 파일 수와 더한 · 뺀 줄 수. 새 파일은 모든 줄을 더한 것으로 세고, 이진 파일은 파일 수에만 든다.
    /// git 이 실패하면 null.
    /// </summary>
    public static (int Files, int Added, int Removed)? LineCounts(string root, Baseline? baseline)
    {
        var (changes, error) = Changes(root, baseline);
        if (error is not null) return null;
        var r = GitCli.Run(root, TimeSpan.FromSeconds(30), "-c", "core.quotepath=false", "diff", "--numstat", "--no-ext-diff", "--no-renames", baseline?.Rev ?? "HEAD", "--");
        if (!r.Ok) return null;
        int added = 0, removed = 0;
        foreach (var line in r.Output.Split('\n'))
        {
            // "더한 줄<탭>뺀 줄<탭>경로". 이진 파일은 숫자 대신 - 다.
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (int.TryParse(parts[0], out var a)) added += a;
            if (int.TryParse(parts[1], out var d)) removed += d;
        }
        foreach (var u in changes.Where(c => c.Untracked)) added += NewFile(root, u.Path).Count(l => l.Kind == LineKind.Added);
        return (changes.Count, added, removed);
    }

    /// <summary>원본 저장소의 맨 위 폴더. worktree 안이어도 원본을 돌려준다. 저장소가 아니면 null.</summary>
    public static string? MainRepository(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        var r = GitCli.Run(directory, TimeSpan.FromSeconds(5), "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (!r.Ok || r.Output.Trim().Length == 0) return null;
        return Delegation.DelegatePolicy.RepoKeyFromCommonDir(r.Output.Trim());
    }

    public static IReadOnlyList<Line> Classify(string diff)
    {
        var truncated = diff.Length > MaxChars;
        if (truncated) diff = diff[..MaxChars];
        var lines = new List<Line>();
        var inHeader = true;
        foreach (var raw in diff.Split('\n'))
        {
            var text = raw.TrimEnd('\r');
            if (text.StartsWith("diff --git ", StringComparison.Ordinal)) inHeader = true;
            if (text.StartsWith("@@", StringComparison.Ordinal))
            {
                inHeader = false;
                lines.Add(new Line(LineKind.Hunk, text));
            }
            else if (inHeader) lines.Add(new Line(LineKind.Header, text));
            else if (text.StartsWith('+')) lines.Add(new Line(LineKind.Added, text));
            else if (text.StartsWith('-')) lines.Add(new Line(LineKind.Removed, text));
            else if (text.StartsWith('\\')) lines.Add(new Line(LineKind.Note, text));
            else lines.Add(new Line(LineKind.Context, text));
        }
        if (lines.Count > 0 && lines[^1].Text.Length == 0 && lines[^1].Kind is LineKind.Context or LineKind.Header) lines.RemoveAt(lines.Count - 1);
        if (truncated) lines.Add(new Line(LineKind.Note, "…"));
        return lines;
    }

    private static IReadOnlyList<Line> NewFile(string root, string relative)
    {
        var inside = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(inside, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            return [new Line(LineKind.Note, "")];
        var buffer = new byte[Math.Min(new FileInfo(full).Length, MaxChars)];
        using (var stream = File.OpenRead(full)) stream.ReadExactly(buffer);
        if (Array.IndexOf(buffer, (byte)0) >= 0) return [new Line(LineKind.Note, "binary")];
        var text = Encoding.UTF8.GetString(buffer);
        var lines = new List<Line> { new(LineKind.Header, "+++ " + relative.Replace('\\', '/')) };
        foreach (var line in text.Split('\n'))
            lines.Add(new Line(LineKind.Added, "+" + line.TrimEnd('\r')));
        if (text.EndsWith('\n')) lines.RemoveAt(lines.Count - 1);
        if (new FileInfo(full).Length > MaxChars) lines.Add(new Line(LineKind.Note, "…"));
        return lines;
    }
}
