namespace MultiSessionManager.Sessions;

/// <summary>디스크에 남기는 세션 한 건. 실행 중인 프로세스 정보는 여기 넣지 않는다.</summary>
public sealed class SessionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string Agent { get; set; } = "claude";

    /// <summary>CLI 쪽 대화 ID. Claude Code 는 UUID 여야 한다.</summary>
    public string AgentSessionId { get; set; } = Guid.NewGuid().ToString();

    /// <summary>이 세션에는 vault 를 붙이지 않는다(설정이 켜져 있어도).</summary>
    public bool VaultDisabled { get; set; }

    /// <summary>이 세션의 맡기기 수준(off · manual · semi · auto). 비어 있으면 설정의 기본값을 따른다.</summary>
    public string? DelegateMode { get; set; }

    /// <summary>다음에 띄울 때 한 번만 넘길 첫 지시(같은 과제 겨루기). 저장하지 않고, 띄우면 비운다.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? InitialPrompt { get; set; }

    /// <summary>첫 지시를 꺼내고 비운다. 옵션으로 읽히지 않게 '-' 로 시작하면 앞에 빈칸을 둔다.</summary>
    public string? TakeInitialPrompt()
    {
        var p = InitialPrompt?.Trim();
        InitialPrompt = null;
        if (string.IsNullOrEmpty(p)) return null;
        return p.StartsWith('-') ? " " + p : p;
    }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastStartedAt { get; set; }
}

public sealed class AppState
{
    public int Version { get; set; } = 1;
    public List<SessionRecord> Sessions { get; set; } = [];
    public string? ActiveSessionId { get; set; }
    public PaneLayout? Layout { get; set; }
    public WindowBounds? Window { get; set; }
}
