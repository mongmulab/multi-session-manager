namespace MultiSessionManager.Terminal;

/// <summary>터미널에 끌어다 놓은 파일 경로를 입력 글자로 바꾼다. Windows Terminal 처럼 빈칸이 있으면 큰따옴표로 감싼다.</summary>
public static class DropText
{
    public static string Format(IEnumerable<string> paths)
    {
        var parts = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Quote).ToList();
        // 뒤에 빈칸 하나를 붙여 이어서 글을 쓰거나 다음 파일을 놓기 쉽게 한다.
        return parts.Count == 0 ? "" : string.Join(' ', parts) + " ";
    }

    private static string Quote(string path) =>
        path.IndexOfAny([' ', '\t', '&', '(', ')', '\'', ';', ',']) >= 0 ? $"\"{path}\"" : path;
}
