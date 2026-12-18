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

    public static (IReadOnlyList<FileChange> Changes, string? Error) Changes(string root)
    {
        var r = GitCli.Run(root, TimeSpan.FromSeconds(20), "-c", "core.quotepath=false", "status", "--porcelain=v1", "-z", "--untracked-files=all");
        return r.Ok ? (ParseStatus(r.Output), null) : (Array.Empty<FileChange>(), r.FirstErrorLine);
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
    public static IReadOnlyList<Line> DiffFor(string root, FileChange change)
    {
        if (change.Untracked) return NewFile(root, change.Path);
        var args = new List<string> { "-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "HEAD", "--" };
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
