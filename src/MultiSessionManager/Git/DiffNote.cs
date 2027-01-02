using System.Text;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Git;

/// <summary>
/// 변경 보기에서 줄에 단 메모. 줄 번호는 메모를 단 때의 것이고(지운 줄이면 옛 파일 기준),
/// 그 뒤에 파일이 바뀌어도 찾을 수 있게 그 줄의 글을 함께 둔다.
/// </summary>
public sealed record DiffNote(string Path, int Line, int EndLine, bool Removed, IReadOnlyList<string> Code, string Text)
{
    public const int MaxTextChars = 1000;
    private const int QuotedLines = 6;
    private const int QuotedChars = 200;

    /// <summary>"src/a.cs:12-14". 지운 줄이면 그렇다고 붙인다.</summary>
    public string Where => Path + ":" + Line + (EndLine > Line ? "-" + EndLine : "") + (Removed ? " " + Loc.T("note.removed") : "");

    /// <summary>
    /// 고른 줄로 메모 자리를 만든다. 지금 파일에 있는 줄이 하나라도 있으면 그 번호를, 지운 줄만 골랐으면 옛 번호를 쓴다.
    /// 번호가 없는 줄(@@ · 머리)만 골랐으면 null.
    /// </summary>
    public static DiffNote? At(string path, IEnumerable<(string OldNo, string NewNo, string Text)> picked)
    {
        var lines = picked.Where(p => p.OldNo.Length > 0 || p.NewNo.Length > 0).ToList();
        if (lines.Count == 0) return null;
        var now = lines.Where(p => p.NewNo.Length > 0).Select(p => int.Parse(p.NewNo)).ToList();
        var numbers = now.Count > 0 ? now : lines.Select(p => int.Parse(p.OldNo)).ToList();
        return new DiffNote(path, numbers.Min(), numbers.Max(), now.Count == 0, lines.Select(p => p.Text).ToList(), "");
    }

    /// <summary>이 메모가 그 줄을 가리키는지(화면 표시용).</summary>
    public bool Covers(string oldNo, string newNo) =>
        int.TryParse(Removed ? oldNo : newNo, out var n) && n >= Line && n <= EndLine && (!Removed || newNo.Length == 0);

    /// <summary>세션에 넣을 글. 메모마다 자리 · 그 줄의 글 · 메모를 적는다.</summary>
    public static string Compose(IReadOnlyList<DiffNote> notes)
    {
        var sb = new StringBuilder(Loc.T("note.head"));
        for (var i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            sb.Append("\n\n").Append(i + 1).Append(". ").Append(n.Where);
            foreach (var line in n.Code.Take(QuotedLines))
                sb.Append("\n> ").Append(line.Length > QuotedChars ? line[..QuotedChars] + "…" : line);
            if (n.Code.Count > QuotedLines) sb.Append("\n> …");
            sb.Append('\n').Append(Loc.F("note.line", n.Text.Trim()));
        }
        return sb.ToString();
    }
}
