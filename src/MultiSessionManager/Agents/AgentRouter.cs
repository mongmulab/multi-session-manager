using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Agents;

/// <summary>
/// 세션마다 <see cref="SessionRecord.Agent"/> 에 맞는 어댑터로 넘긴다. 이 PC 에 없는 CLI 의 세션은
/// 목록에 그대로 두되, 띄우려 하면 무엇이 없는지 알려 주며 실패한다.
/// </summary>
public sealed class AgentRouter : IAgentAdapter
{
    private readonly List<IAgentAdapter> _adapters;

    public AgentRouter(IEnumerable<IAgentAdapter> adapters) => _adapters = adapters.ToList();

    public string Kind => "router";

    /// <summary>쓸 수 있는 CLI, 넣은 순서대로.</summary>
    public IReadOnlyList<string> Kinds => _adapters.Select(a => a.Kind).ToList();

    public bool IsEmpty => _adapters.Count == 0;

    public IAgentAdapter? For(string kind) =>
        _adapters.FirstOrDefault(a => string.Equals(a.Kind, kind, StringComparison.OrdinalIgnoreCase));

    private IAgentAdapter Require(SessionRecord session) =>
        For(session.Agent) ?? throw new InvalidOperationException(Loc.F("main.agentMissing", DisplayName(session.Agent)));

    public void Initialize(SessionRecord session) => Require(session).Initialize(session);

    public AgentLaunch Prepare(SessionRecord session, int columns, int rows) => Require(session).Prepare(session, columns, rows);

    public bool HasConversation(SessionRecord session) => For(session.Agent)?.HasConversation(session) ?? false;

    public bool NeedsBinding(SessionRecord session) => For(session.Agent)?.NeedsBinding(session) ?? false;

    public Usage.TaskTokens? Tokens(SessionRecord session, DateTimeOffset from, DateTimeOffset to) => For(session.Agent)?.Tokens(session, from, to);
    public bool FollowsReported(SessionRecord session) => For(session.Agent)?.FollowsReportedConversation ?? false;

    public bool Bind(SessionRecord session, IReadOnlySet<string> claimed) => For(session.Agent)?.Bind(session, claimed) ?? false;

    // 넘기지 않으면 인터페이스 기본값(false)이 쓰여 Codex 의 턴 끝 · 승인 알림을 하나도 읽지 않는다(0.14.1 까지 그랬다).
    public bool ReportsByTerminalNotifications(SessionRecord session) => For(session.Agent)?.ReportsByTerminalNotifications(session) ?? false;

    /// <summary>지난 대화를 골라 열 수 있는 CLI, 넣은 순서대로.</summary>
    public IReadOnlyList<string> ResumableKinds => _adapters.Where(a => a.CanListConversations).Select(a => a.Kind).ToList();

    public IReadOnlyList<PastConversation> ListConversations(string kind, string workingDirectory) =>
        For(kind)?.ListConversations(workingDirectory) ?? [];

    /// <summary>화면에 쓰는 이름. 모르는 값은 그대로 보여 준다.</summary>
    public static string DisplayName(string kind) =>
        CliProbe.All.FirstOrDefault(k => string.Equals(k.Kind, kind, StringComparison.OrdinalIgnoreCase))?.Name ?? kind;

    /// <summary>목록에 붙이는 짧은 이름.</summary>
    public static string ShortName(string kind) => kind.ToLowerInvariant() switch
    {
        "claude" => "Claude",
        "codex" => "Codex",
        "agy" => "agy",
        _ => kind,
    };

    /// <summary>설정의 경로(없으면 PATH)로 찾을 수 있는 CLI 만 담는다. Claude 는 따로 돌려줘 Hook 을 붙인다.</summary>
    public static (AgentRouter Router, ClaudeAdapter? Claude) FromSettings(AppSettings settings)
    {
        // vault 는 띄울 때마다 설정을 다시 읽는다. 설정을 바꾸면 다음에 띄우는 세션부터 적용된다.
        Func<SessionRecord, Vault.VaultOptions?> vault = session => Vault.VaultLaunch.ForSession(settings, session);
        var claude = ClaudeAdapter.TryCreate(settings.PathFor("claude"));
        var list = new List<IAgentAdapter>();
        if (claude is not null)
        {
            claude.Vault = vault;
            list.Add(claude);
        }
        if (CodexAdapter.TryCreate(settings.PathFor("codex")) is { } codex)
        {
            codex.Vault = vault;
            list.Add(codex);
        }
        if (AgyAdapter.TryCreate(settings.PathFor("agy")) is { } agy)
        {
            agy.Vault = vault;
            list.Add(agy);
        }
        return (new AgentRouter(list), claude);
    }
}
