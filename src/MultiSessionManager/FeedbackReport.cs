using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>
/// 피드백 본문을 만든다. 무엇이 들어가는지는 사용자가 미리 보기로 다 본 뒤에 보낸다.
/// 앱이 직접 어디로 보내지 않는다. GitHub 이슈 작성 화면을 브라우저로 열 뿐이다.
/// </summary>
public static class FeedbackReport
{
    public const string RepoUrl = "https://github.com/mongmulab/multi-session-manager";
    public const int LogLines = 40;

    // 브라우저·GitHub 가 받아 주는 주소 길이에 여유를 둔 값.
    public const int MaxUrlLength = 7000;

    public sealed record Input(bool IsBug, string Title, string Description, string? Environment, string? Log);

    public static string Title(Input input) => (input.IsBug ? "[bug] " : "[idea] ") + input.Title.Trim();

    public static string Body(Input input)
    {
        var sb = new StringBuilder();
        sb.Append("### ").AppendLine(Loc.T("feedback.sectionDescription"));
        sb.AppendLine(input.Description.Trim());
        if (input.Environment is { } env)
        {
            sb.AppendLine().Append("### ").AppendLine(Loc.T("feedback.sectionEnvironment"));
            sb.AppendLine(env.TrimEnd());
        }
        if (input.Log is { } log)
        {
            sb.AppendLine().Append("### ").AppendLine(Loc.T("feedback.sectionLog"));
            sb.AppendLine("```").AppendLine(log.TrimEnd()).AppendLine("```");
        }
        return sb.ToString();
    }

    public static string Environment(string appVersion, IEnumerable<CliInfo> clis)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"- {Loc.T("feedback.app")}: {appVersion}");
        sb.AppendLine($"- {Loc.T("feedback.os")}: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"- {Loc.T("feedback.runtime")}: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"- {Loc.T("feedback.language")}: {Loc.Language}");
        foreach (var cli in clis)
            sb.AppendLine($"- {cli.Name}: {(cli.Found ? cli.Version ?? "?" : "-")}");
        return sb.ToString();
    }

    /// <summary>오늘 실행 기록의 마지막 줄들. 없으면 null.</summary>
    public static string? TailLog(string file, int lines)
    {
        try
        {
            if (!File.Exists(file)) return null;
            // 앱이 같은 파일에 쓰는 중이어도 읽을 수 있게 공유 모드로 연다.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var all = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'));
            return string.Join("\n", all.TakeLast(lines));
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>사용자 폴더·사용자 이름·PC 이름과 열쇠처럼 보이는 글자를 가린다.</summary>
    public static string Redact(string text, string userProfile, string userName, string machineName)
    {
        if (userProfile.Length > 0)
            text = text.Replace(userProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        // PC 이름을 먼저 가린다. 사용자 이름이 PC 이름의 일부(ALICE-PC)인 경우가 흔하다.
        // 두 글자 이하 이름은 낱말 곳곳에 걸리므로 손대지 않는다.
        if (machineName.Length > 2)
            text = Regex.Replace(text, $@"(?<![\w-]){Regex.Escape(machineName)}(?![\w-])", "<pc>", RegexOptions.IgnoreCase);
        if (userName.Length > 2)
            text = Regex.Replace(text, $@"(?<![\w]){Regex.Escape(userName)}(?![\w])", "<user>", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\b(sk-[A-Za-z0-9_\-]{12,}|gh[pousr]_[A-Za-z0-9]{20,})", "<secret>");
        text = Regex.Replace(text, @"/hook/[0-9a-f]{16,}/", "/hook/<token>/");
        return text;
    }

    public static string Redact(string text) =>
        Redact(text, System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), System.Environment.UserName, System.Environment.MachineName);

    /// <summary>
    /// GitHub 새 이슈 주소. 너무 길면 본문 앞부분만 넣고 안내를 붙인다(전체는 클립보드로 넘긴다).
    /// </summary>
    public static (Uri Url, bool Truncated) IssueUrl(string title, string body, int maxLength = MaxUrlLength)
    {
        string Build(string b) => $"{RepoUrl}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(b)}";

        var url = Build(body);
        if (url.Length <= maxLength) return (new Uri(url), false);

        var note = "\n\n" + Loc.T("feedback.truncated");
        var keep = body.Length;
        while (keep > 0)
        {
            keep = keep * 3 / 4;
            url = Build(body[..keep] + note);
            if (url.Length <= maxLength) break;
        }
        return (new Uri(url), true);
    }
}
