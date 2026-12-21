namespace MultiSessionManager.Vault;

/// <summary>
/// AI 가 Obsidian vault 에 할 수 있는 일.
/// 끔: 연결하지 않는다. 읽기 전용: 찾기·읽기만. 받은 편지함: 정해 둔 폴더에만 쓴다. 양방향: vault 어디든 쓴다.
/// </summary>
public enum VaultMode { Off, ReadOnly, Inbox, ReadWrite }

/// <summary>vault MCP 서버 한 번 띄울 때의 값. 앱이 세션마다 시작 인자로 넘긴다.</summary>
/// <param name="Snapshot">쓰기 전후로 vault 의 git 에 커밋을 남길지(vault 가 git 저장소일 때만).</param>
/// <param name="SessionId">감사 기록에 남길 세션 ID.</param>
public sealed record VaultOptions(
    string Root,
    VaultMode Mode,
    string InboxFolder = VaultOptions.DefaultInbox,
    bool Snapshot = true,
    string? SessionId = null,
    string? AuditFile = null,
    string? BackupDirectory = null)
{
    public const string DefaultInbox = "AI-Inbox";
    public const string Flag = "--vault-mcp";

    /// <summary>값을 인자 대신 환경 변수에서 읽는 서버(agy 플러그인용). 변수가 없으면 도구를 내놓지 않는다.</summary>
    public const string EnvFlag = "--vault-mcp-env";

    /// <summary>agy 로 넘기는 vault 값. <see cref="ToArguments"/> 를 JSON 배열로 담는다.</summary>
    public const string EnvVariable = "MSM_VAULT_ARGS";

    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiSessionManager");

    public string Audit => AuditFile ?? Path.Combine(DataDirectory, "vault-audit.log");
    public string Backups => BackupDirectory ?? Path.Combine(DataDirectory, "vault-backups");

    public bool CanWrite => Mode is VaultMode.Inbox or VaultMode.ReadWrite;

    public static string ModeName(VaultMode mode) => mode switch
    {
        VaultMode.ReadOnly => "readonly",
        VaultMode.Inbox => "inbox",
        VaultMode.ReadWrite => "readwrite",
        _ => "off",
    };

    public static VaultMode ParseMode(string? value) => value?.ToLowerInvariant() switch
    {
        "readonly" => VaultMode.ReadOnly,
        "inbox" => VaultMode.Inbox,
        "readwrite" => VaultMode.ReadWrite,
        _ => VaultMode.Off,
    };

    /// <summary>앱 실행 파일 뒤에 붙일 인자. <see cref="Parse"/> 와 짝이다.</summary>
    public IReadOnlyList<string> ToArguments()
    {
        var args = new List<string> { Flag, "--vault", Root, "--mode", ModeName(Mode), "--inbox", InboxFolder };
        if (!Snapshot) args.Add("--no-snapshot");
        if (SessionId is not null) args.AddRange(["--session", SessionId]);
        if (AuditFile is not null) args.AddRange(["--audit", AuditFile]);
        if (BackupDirectory is not null) args.AddRange(["--backups", BackupDirectory]);
        return args;
    }

    public string ToEnvironment() => System.Text.Json.JsonSerializer.Serialize(ToArguments());

    /// <summary><see cref="EnvVariable"/> 값을 읽는다. 없거나 틀리면 null.</summary>
    public static VaultOptions? FromEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<string[]>(value) is { } args ? Parse(args) : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>시작 인자를 읽는다. vault 가 없거나 모드가 끔이면 null.</summary>
    public static VaultOptions? Parse(IReadOnlyList<string> args)
    {
        string? Value(string name)
        {
            for (var i = 0; i < args.Count - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }
        var root = Value("--vault");
        var mode = ParseMode(Value("--mode"));
        if (string.IsNullOrWhiteSpace(root) || mode == VaultMode.Off) return null;
        return new VaultOptions(root, mode, Value("--inbox") ?? DefaultInbox, !args.Contains("--no-snapshot"),
            Value("--session"), Value("--audit"), Value("--backups"));
    }
}
