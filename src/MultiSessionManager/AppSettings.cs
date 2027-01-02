using System.Text.Json;

namespace MultiSessionManager;

/// <summary>
/// 앱 설정. %LOCALAPPDATA%\MultiSessionManager\settings.json (MSM_SETTINGS_FILE 이 있으면 그 파일).
/// 세션 목록(sessions.json)과는 따로 둔다. 목록은 옮겨 다닐 수 있지만 설정은 이 PC 에 붙는다.
/// 파일이 없거나 깨져 있으면 기본값으로 뜬다. 설정 때문에 앱이 안 뜨는 일은 없게 한다.
/// </summary>
public sealed class AppSettings
{
    /// <summary>auto · ko · en</summary>
    public string Language { get; set; } = Localization.Loc.Auto;

    /// <summary>비어 있으면 PATH 에서 claude 를 찾는다.</summary>
    public string? ClaudePath { get; set; }

    /// <summary>비어 있으면 PATH 에서 codex 를 찾는다.</summary>
    public string? CodexPath { get; set; }

    /// <summary>비어 있으면 PATH, 그다음 %LOCALAPPDATA%\agy\bin 에서 agy 를 찾는다.</summary>
    public string? AgyPath { get; set; }

    /// <summary>agy 에 이 앱의 플러그인(상태 알림 Hook · vault 서버)을 깔아 두는지. agy 전역 폴더에 이 앱 몫의 폴더를 하나 만든다.</summary>
    public bool AgyPlugin { get; set; }

    /// <summary>하단 상태줄에 CLI 별 사용 한도(5시간 · 주간)를 보이는지. 켜면 Claude 세션은 상태줄 중계를 거친다.</summary>
    public bool ShowUsage { get; set; }

    /// <summary>
    /// 일을 넘길 때(작업 사슬 · 일 넘기기 · 리뷰 · 비교 실행) 받을 CLI 가 이 비율(%) 이상 한도를 썼으면 피한다. 0 은 끔.
    /// 사용량 표시가 모은 값을 쓰므로 <see cref="ShowUsage"/> 가 켜져 있어야 동작한다.
    /// </summary>
    public int UsageLimitPercent { get; set; } = 90;

    /// <summary>창을 최소화하면 작업 표시줄 대신 알림 영역(트레이)으로 숨긴다.</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>닫기(X)도 트레이로 숨긴다. 끝내기는 트레이 메뉴의 종료로 한다.</summary>
    public bool CloseToTray { get; set; }

    /// <summary>창을 안 보고 있을 때 세션이 답을 기다리거나 오류가 나면 Windows 알림을 띄운다.</summary>
    public bool Notify { get; set; } = true;

    /// <summary>턴을 마쳤을 때도 알린다(세션이 많으면 잦을 수 있다).</summary>
    public bool NotifyDone { get; set; } = true;

    /// <summary>다른 에이전트에게 리뷰 맡기기(수동 · 반자동 · 자동)와 외부 전송을 허락한 저장소.</summary>
    public Delegation.DelegateOptions Delegate { get; set; } = new();

    /// <summary>플러그인을 넣을지 한 번 물었는지(agy 세션을 처음 만들 때).</summary>
    public bool AgyPluginAsked { get; set; }

    /// <summary>마지막으로 새 세션을 연 CLI. 새 세션 메뉴에서 맨 위에 둔다.</summary>
    public string? LastAgent { get; set; }

    /// <summary>AI 세션에 붙일 Obsidian vault 폴더. 비어 있으면 붙이지 않는다.</summary>
    public string? VaultPath { get; set; }

    /// <summary>off · readonly · inbox · readwrite. 새로 띄우는 세션부터 적용된다.</summary>
    public string VaultMode { get; set; } = "off";

    /// <summary>받은 편지함 모드에서 AI 가 쓸 수 있는 폴더(vault 안 상대 경로).</summary>
    public string? VaultInbox { get; set; }

    /// <summary>vault 가 git 저장소면 AI 가 쓸 때마다 커밋을 남긴다.</summary>
    public bool VaultSnapshot { get; set; } = true;

    /// <summary>켤 때 새 버전이 있는지 GitHub 에 묻는다. 기본은 끔(묻는 것도 바깥으로 나가는 요청이라 사용자가 켠다).</summary>
    public bool CheckForUpdates { get; set; }

    /// <summary>Slack 으로 알림 · 조회. 토큰은 Windows 자격 증명 관리자에 따로 둔다.</summary>
    public Messaging.SlackOptions Slack { get; set; } = new();

    /// <summary>자주 여는 세션(이름 · 폴더 · CLI).</summary>
    public List<Sessions.SessionPreset> Presets { get; set; } = [];

    /// <summary>저장해 둔 작업 사슬(단계마다 세션 · 지시).</summary>
    public List<Delegation.ChainPreset> Chains { get; set; } = [];

    /// <summary>예약 실행(정한 시각에 세션에 넣을 지시).</summary>
    public List<Delegation.ScheduledRun> Schedules { get; set; } = [];

    public string? PathFor(string kind) => kind switch
    {
        "claude" => ClaudePath,
        "codex" => CodexPath,
        "agy" => AgyPath,
        _ => null,
    };

    public void SetPath(string kind, string? path)
    {
        switch (kind)
        {
            case "claude": ClaudePath = path; break;
            case "codex": CodexPath = path; break;
            case "agy": AgyPath = path; break;
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <summary>첫 실행 안내(환경 점검)를 한 번 보여 줬는지.</summary>
    public bool WelcomeShown { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultFile =>
        Environment.GetEnvironmentVariable("MSM_SETTINGS_FILE") is { Length: > 0 } file
            ? file
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiSessionManager", "settings.json");

    public static AppSettings Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file)) ?? new AppSettings();
            settings.MigrateGemini();
            settings.Delegate ??= new Delegation.DelegateOptions();
            settings.Delegate.Normalize();
            settings.Chains ??= [];
            settings.Slack ??= new Messaging.SlackOptions();
            settings.Slack.Normalize();
            settings.Chains.RemoveAll(c => c is null);
            foreach (var c in settings.Chains) c.Normalize();
            settings.Schedules ??= [];
            settings.Schedules.RemoveAll(s => s is null || !s.Normalize());
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Error($"설정 파일을 읽지 못해 기본값으로 뜹니다 {file}", ex);
            return new AppSettings();
        }
    }

    /// <summary>
    /// 0.9 에서 Gemini CLI 연결을 빼고 Antigravity CLI(agy)로 대신했다. 예전 설정의 gemini 는 agy 로 읽는다.
    /// </summary>
    internal void MigrateGemini()
    {
        if (Sessions.SessionStore.IsRetiredGemini(LastAgent)) LastAgent = "agy";
        foreach (var preset in Presets.Where(p => Sessions.SessionStore.IsRetiredGemini(p.Agent)))
            preset.Agent = "agy";
    }

    /// <summary>임시 파일에 쓴 뒤 바꿔 끼운다. 쓰다 끊겨도 앞 설정이 남는다.</summary>
    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, file, overwrite: true);
    }

    /// <summary>경로 설정이 비어 있으면 null. 앞뒤 공백·따옴표는 떼어 낸다(탐색기에서 "경로 복사" 하면 따옴표가 붙는다).</summary>
    public static string? NormalizePath(string? path)
    {
        var trimmed = path?.Trim().Trim('"').Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
