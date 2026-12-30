using System.Text.RegularExpressions;

namespace MultiSessionManager.Messaging;

/// <summary>
/// Slack 연결 설정. 토큰은 여기 두지 않는다(Windows 자격 증명 관리자, <see cref="CredentialStore"/>).
/// 알림과 조회(목록 · 보기)는 늘 하고, 세션에 글 · 키를 넣는 일(보내기 · 승인 · 거절 · 선택 · 중지)은 AllowInput 을 켰을 때만 한다.
/// </summary>
public sealed partial class SlackOptions
{
    public const string AppTokenKey = "slack-app-token";
    public const string BotTokenKey = "slack-bot-token";

    public bool Enabled { get; set; }

    /// <summary>명령을 받아들일 단 한 사람의 Slack 멤버 ID(U…). 알림도 이 사람과의 1:1 대화로 보낸다.</summary>
    public string? UserId { get; set; }

    /// <summary>턴을 마쳤을 때도 알린다. 확인 필요 · 오류는 늘 알린다.</summary>
    public bool NotifyDone { get; set; } = true;

    /// <summary>작업판 일이 끝나거나 막히거나 다시 맡겨지거나 예약대로 맡겨지면 알린다. 열린 일이 다 끝나면 한 번 더.</summary>
    public bool NotifyBoard { get; set; } = true;

    /// <summary>앱 창을 보고 있을 때도 보낸다. 기본은 자리를 비웠을 때만(Windows 알림과 같은 때).</summary>
    public bool WhenLooking { get; set; }

    /// <summary>
    /// Slack 에서 세션에 글을 보내고 확인 화면에 답하게 한다. 기본은 꺼짐.
    /// 켜면 Slack 계정을 가진 사람이 이 PC 의 AI CLI 에 일을 시킬 수 있게 되므로 따로 켠다.
    /// </summary>
    public bool AllowInput { get; set; }

    /// <summary>확인 알림 · 되물음에 버튼을 붙인다. Slack 앱에 Interactivity 가 켜져 있어야 눌린다(0.17 매니페스트부터).</summary>
    public bool Buttons { get; set; } = true;

    /// <summary>입력 명령은 10분에 이만큼까지(실수 · 반복 전송 막기).</summary>
    public const int MaxInputsPer10Minutes = 30;

    /// <summary>이보다 오래된 메시지의 입력 명령은 하지 않는다(연결이 끊겼다 붙으며 늦게 온 것).</summary>
    public static readonly TimeSpan InputMaxAge = TimeSpan.FromMinutes(2);

    /// <summary>보내기 한 번에 넣을 글 길이 상한.</summary>
    public const int MaxInputChars = 4000;

    /// <summary>알림에 붙일 마지막 화면 줄 수(0 이면 붙이지 않는다).</summary>
    public int NoticeLines { get; set; } = 15;

    public void Normalize()
    {
        UserId = UserId?.Trim();
        if (string.IsNullOrEmpty(UserId)) UserId = null;
        NoticeLines = Math.Clamp(NoticeLines, 0, 40);
    }

    [GeneratedRegex("^[UW][A-Z0-9]{6,20}$")]
    private static partial Regex UserIdPattern();

    public static bool IsUserId(string? value) => value is not null && UserIdPattern().IsMatch(value.Trim());

    public static bool IsAppToken(string? value) => value?.Trim().StartsWith("xapp-", StringComparison.Ordinal) == true && value.Trim().Length > 20;

    public static bool IsBotToken(string? value) => value?.Trim().StartsWith("xoxb-", StringComparison.Ordinal) == true && value.Trim().Length > 20;

    /// <summary>
    /// Slack 앱 매니페스트: 봇 · 1:1 메시지 · Socket Mode. 권한은 1:1 대화를 열고 읽고 쓰는 셋뿐이다.
    /// 앱 수준 토큰(connections:write)은 매니페스트로 만들 수 없어 사용자가 따로 만든다.
    /// </summary>
    public const string Manifest = """
        {
          "display_information": { "name": "Session Manager", "description": "AI CLI multi-session manager notifications" },
          "features": {
            "app_home": { "home_tab_enabled": false, "messages_tab_enabled": true, "messages_tab_read_only_enabled": false },
            "bot_user": { "display_name": "Session Manager", "always_online": false }
          },
          "oauth_config": { "scopes": { "bot": ["chat:write", "im:history", "im:write"] } },
          "settings": {
            "event_subscriptions": { "bot_events": ["message.im"] },
            "interactivity": { "is_enabled": true },
            "org_deploy_enabled": false,
            "socket_mode_enabled": true,
            "token_rotation_enabled": false
          }
        }
        """;
}
