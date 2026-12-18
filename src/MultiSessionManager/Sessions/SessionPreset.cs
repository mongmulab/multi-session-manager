namespace MultiSessionManager.Sessions;

/// <summary>자주 여는 세션의 틀: 이름 · 폴더 · CLI. 새 세션 메뉴와 명령 팔레트에서 폴더를 고르지 않고 바로 연다.</summary>
public sealed class SessionPreset
{
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Agent { get; set; } = "claude";

    /// <summary>같은 폴더 · 같은 CLI 는 하나만 둔다. 이름만 바꿔 다시 저장하면 덮는다.</summary>
    public static void Upsert(List<SessionPreset> presets, SessionPreset preset)
    {
        var at = presets.FindIndex(p => p.Matches(preset.Folder, preset.Agent));
        if (at >= 0) presets[at] = preset;
        else presets.Add(preset);
    }

    public bool Matches(string folder, string agent) =>
        string.Equals(Agent, agent, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Normalize(Folder), Normalize(folder), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
