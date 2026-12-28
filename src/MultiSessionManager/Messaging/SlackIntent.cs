using System.Text.RegularExpressions;

namespace MultiSessionManager.Messaging;

/// <summary>
/// 명령 꼴이 아닌 말을 명령으로 옮긴 것. <see cref="Propose"/> 면 바로 하지 않고 "보낼까요?" 로 되묻는다.
/// </summary>
public sealed record SlackGuess(SlackCommand Command, SlackSessionView? View, bool Propose = false);

/// <summary>
/// "게임개발의 작업 상황을 알려줘" · "3번 승인해줘" · "planner 에 테스트 돌려 달라고 해" 같은 말을 명령으로 옮긴다.
/// AI 를 부르지 않고 낱말과 세션 이름만 본다. 보기 · 목록은 바로 하고, 글을 넣는 것은 되묻는다.
/// </summary>
public static partial class SlackIntent
{
    [GeneratedRegex(@"(\d+)\s*번|#\s*(\d+)|(?i:session)\s*(\d+)")]
    private static partial Regex NumberMention();

    // 세션 이름 뒤에 붙는 조사 · 구두점. 이름을 떼어 낸 뒤 글 앞에서 지운다.
    [GeneratedRegex(@"^\s*(?:(에게|에서|한테|으로|로|에|의|은|는|이|가|을|를|님|아|야)(?=[\s,:：]|$))?\s*[,:：]?\s*")]
    private static partial Regex Particle();

    private static readonly string[] ShowWords =
        ["상황", "상태", "진행", "화면", "보여", "어때", "어떻", "어디까지", "뭐 해", "뭐해", "뭐 하", "뭐하", "알려", "확인해 줘", "봐 줘", "봐줘",
         "status", "progress", "screen", "how is", "how's", "what is", "what's"];
    private static readonly string[] ListWords = ["목록", "세션들", "전체", "모든 세션", "다 보여", "sessions"];
    private static readonly string[] HelpWords = ["도움", "사용법", "뭘 할 수", "뭐 할 수", "명령어", "how to use", "commands"];
    private static readonly string[] ApproveWords = ["승인", "허용", "허락", "approve", "allow"];
    private static readonly string[] DenyWords = ["거절", "거부", "deny", "reject"];
    private static readonly string[] StopWords = ["중지", "멈춰", "멈추", "그만", "stop", "halt"];
    private static readonly string[] ConfirmWords = ["네", "넹", "예", "응", "ㅇㅇ", "ㅇ", "그래", "좋아", "보내", "보내줘", "보내 줘", "yes", "y", "ok", "okay", "send"];
    private static readonly string[] CancelWords = ["아니", "아니요", "아뇨", "ㄴㄴ", "취소", "됐어", "no", "n", "cancel"];

    /// <summary>되물은 것에 "네" 라고 답했는지. 문장 끝의 마침표 · 느낌표는 무시한다.</summary>
    public static bool IsConfirm(string text) => ConfirmWords.Contains(Short(text));

    public static bool IsCancel(string text) => CancelWords.Contains(Short(text));

    private static string Short(string text) => text.Trim().TrimEnd('.', '!', '~', '?').Trim().ToLowerInvariant();

    /// <summary>알아듣지 못하면 null.</summary>
    public static SlackGuess? Guess(string text, IReadOnlyList<SlackSessionView> sessions)
    {
        var t = text.Trim();
        if (t.Length == 0) return null;
        var lower = t.ToLowerInvariant();
        var (view, mention, ambiguous) = FindMention(t, sessions);
        // 짧은 말일 때만 승인 · 거절 · 중지로 본다. 긴 글 속의 "승인" 은 세션에 보낼 내용일 수 있다.
        var shortText = t.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries).Length <= 4 && t.Length <= 40;
        var target = view?.Number.ToString() ?? "";

        if (shortText && Has(lower, DenyWords)) return new(new(SlackCommandKind.Deny, target), view);
        if (shortText && Has(lower, ApproveWords)) return new(new(SlackCommandKind.Approve, target), view);
        if (shortText && view is not null && Has(lower, StopWords)) return new(new(SlackCommandKind.Stop, target), view);

        if (view is null)
        {
            if (ambiguous) return null;
            if (Has(lower, HelpWords)) return new(new(SlackCommandKind.Help, ""), null);
            // 세션을 짚지 않은 "상황 알려줘" · "다들 뭐 해?" 는 목록으로.
            if (Has(lower, ListWords) || Has(lower, ShowWords)) return new(new(SlackCommandKind.List, ""), null);
            return null;
        }

        var body = Body(t, mention!);
        // 이름만 보냈거나 상황을 묻는 짧은 말이면 화면 보기. 보기는 아무것도 바꾸지 않으니 잘못 알아들어도 괜찮다.
        var others = Regex.Replace(t, Regex.Escape(mention!), "", RegexOptions.IgnoreCase).Trim();
        if (body.Length == 0 || (Has(lower, ShowWords) && others.Length <= 15)) return new(new(SlackCommandKind.Show, target), view);
        return new(new(SlackCommandKind.Send, target, body), view, Propose: true);
    }

    /// <summary>"3번" 이나 세션 이름(가장 긴 것)이 글 속에 있으면 그 세션. 길이가 같은 이름이 여럿이면 ambiguous.</summary>
    private static (SlackSessionView? View, string? Mention, bool Ambiguous) FindMention(string text, IReadOnlyList<SlackSessionView> sessions)
    {
        if (NumberMention().Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value, out var n)
            && sessions.FirstOrDefault(s => s.Number == n) is { } byNumber)
            return (byNumber, m.Value, false);
        var hits = sessions
            .Select(s => (s, name: Longest(text, s)))
            .Where(x => x.name is not null)
            .OrderByDescending(x => x.name!.Length)
            .ToList();
        if (hits.Count == 0) return (null, null, false);
        if (hits.Count > 1 && hits[1].name!.Length == hits[0].name!.Length && hits[1].s.Id != hits[0].s.Id) return (null, null, true);
        return (hits[0].s, hits[0].name, false);
    }

    /// <summary>세션 이름 · 폴더 이름 중 글에 들어 있는 것(두 글자 이상). 없으면 null.</summary>
    private static string? Longest(string text, SlackSessionView s)
    {
        string? best = null;
        foreach (var name in new[] { s.Title, s.Folder })
            if (name.Trim().Length >= 2 && text.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase)
                && (best is null || name.Trim().Length > best.Length))
                best = name.Trim();
        return best;
    }

    /// <summary>세션에 보낼 글: 맨 앞의 세션 이름과 조사를 뗀다. 이름이 글 가운데 있으면 글을 그대로 둔다.</summary>
    internal static string Body(string text, string mention)
    {
        var at = text.IndexOf(mention, StringComparison.OrdinalIgnoreCase);
        if (at != 0) return text.Trim();
        var rest = text[mention.Length..];
        return Particle().Replace(rest, "", 1).Trim();
    }

    private static bool Has(string lower, string[] words) => words.Any(w => Contains(lower, w));

    /// <summary>영어 낱말은 낱말 단위로(“all” 이 “install” 에 맞지 않게), 한글은 글 속 어디든.</summary>
    private static bool Contains(string lower, string word)
    {
        if (!word.All(c => c is >= 'a' and <= 'z' or ' ' or '\'')) return lower.Contains(word);
        return Regex.IsMatch(lower, $@"(^|[^a-z]){Regex.Escape(word)}($|[^a-z])");
    }
}
