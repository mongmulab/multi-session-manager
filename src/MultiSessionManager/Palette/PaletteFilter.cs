namespace MultiSessionManager.Palette;

/// <summary>
/// 명령 팔레트·세션 찾기의 글자 맞추기. 대소문자를 가리지 않고, 이어진 글자 → 단어 머리 → 띄엄띄엄 순으로 점수를 준다.
/// 한글은 초성으로도 찾는다(ㅅㅅ → 세션).
/// </summary>
public static class PaletteFilter
{
    /// <summary>맞지 않으면 -1. 클수록 위에 둔다. 빈 검색어는 모두 0.</summary>
    public static int Score(string query, string text)
    {
        query = query.Trim();
        if (query.Length == 0) return 0;
        if (string.IsNullOrEmpty(text)) return -1;

        var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (at == 0) return 1000 - text.Length;
        if (at > 0) return (IsWordStart(text, at) ? 800 : 600) - at;

        // 공백으로 나눈 낱말이 모두 들어 있으면(순서 무관) 맞는 것으로 본다.
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && words.All(w => Score(w, text) >= 0))
            return 500 - text.Length;

        // 초성: 검색어가 모두 한글 자음이면 글자마다 초성을 뽑아 비교한다.
        if (query.All(IsJamoConsonant))
        {
            var initials = Initials(text);
            var i = initials.IndexOf(query, StringComparison.Ordinal);
            if (i >= 0) return 400 - i;
        }

        // 띄엄띄엄: 검색어 글자가 순서대로 다 나오면.
        var pos = 0;
        foreach (var ch in query)
        {
            pos = text.IndexOf(ch.ToString(), pos, StringComparison.OrdinalIgnoreCase);
            if (pos < 0) return -1;
            pos++;
        }
        return 200 - text.Length;
    }

    /// <summary>여러 칸(제목·폴더·설명) 중 가장 잘 맞는 점수.</summary>
    public static int Score(string query, params string?[] fields) =>
        fields.Where(f => f is not null).Select(f => Score(query, f!)).DefaultIfEmpty(-1).Max();

    private static bool IsWordStart(string text, int at) =>
        at == 0 || !char.IsLetterOrDigit(text[at - 1]) || (char.IsUpper(text[at]) && char.IsLower(text[at - 1]));

    // 호환 자모 ㄱ(U+3131) ~ ㅎ(U+314E)
    private static bool IsJamoConsonant(char c) => c is >= '\u3131' and <= '\u314E';

    private static readonly char[] Choseong =
        ['ㄱ', 'ㄲ', 'ㄴ', 'ㄷ', 'ㄸ', 'ㄹ', 'ㅁ', 'ㅂ', 'ㅃ', 'ㅅ', 'ㅆ', 'ㅇ', 'ㅈ', 'ㅉ', 'ㅊ', 'ㅋ', 'ㅌ', 'ㅍ', 'ㅎ'];

    /// <summary>한글 음절은 초성으로, 나머지는 그대로 둔다.</summary>
    public static string Initials(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var code = chars[i] - 0xAC00;
            if (code is >= 0 and < 11172)
                chars[i] = Choseong[code / 588];
        }
        return new string(chars);
    }
}
