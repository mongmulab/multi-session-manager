using MultiSessionManager.Pty;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Agents;

/// <summary>
/// CLI 마다 다른 시작 인자·재개 방식을 감춘다. Claude Code · Codex · agy 가 하나씩 구현하고,
/// <see cref="AgentRouter"/> 가 세션의 <see cref="SessionRecord.Agent"/> 를 보고 골라 준다.
/// </summary>
public interface IAgentAdapter
{
    string Kind { get; }

    /// <summary>새 세션을 만들 때 CLI 에 맞게 기록을 채운다. 대화 ID 를 미리 정할 수 없는 CLI 는 비워 둔다.</summary>
    void Initialize(SessionRecord session) { }

    /// <summary>이 세션을 띄울 명령. 처음이면 새 대화, 기록이 있으면 이어 가기. 디스크를 보므로 UI 스레드 밖에서 부른다.</summary>
    AgentLaunch Prepare(SessionRecord session, int columns, int rows);

    /// <summary>재개할 대화 기록이 디스크에 남아 있는지.</summary>
    bool HasConversation(SessionRecord session);

    /// <summary>대화 ID 를 띄운 뒤에야 알 수 있는 CLI(Codex)에서, 아직 ID 를 모르는지.</summary>
    bool NeedsBinding(SessionRecord session) => false;

    /// <summary>
    /// CLI 가 Hook 으로 알려 온 대화 ID 로 이미 묶인 대화도 바꿔 따라가는가.
    /// Claude 는 세션 안에서 /resume · /clear 를 하면 대화 ID 가 바뀌어, 따라가지 않으면 다음에 엉뚱한(빈) 대화로 연다.
    /// </summary>
    bool FollowsReportedConversation => false;

    /// <summary>
    /// 이 세션의 CLI 가 Hook 대신 터미널 알림(OSC 9)으로 턴 끝 · 승인 요청을 알리는지. 그러면 세션이 출력에서 알림을 읽는다.
    /// 세션을 받는 까닭: 앱은 <see cref="AgentRouter"/> 를 거쳐 부르므로, 세션의 CLI 를 보고 답해야 한다.
    /// </summary>
    bool ReportsByTerminalNotifications(SessionRecord session) => false;

    /// <summary>
    /// CLI 가 남긴 기록에서 이 세션의 대화 ID 를 찾아 넣는다. 바꿨으면 true.
    /// <paramref name="claimed"/> 는 다른 세션이 이미 가진 ID 라 고르지 않는다. 디스크를 본다.
    /// </summary>
    bool Bind(SessionRecord session, IReadOnlySet<string> claimed) => false;

    /// <summary>이 세션의 대화 기록에서 그 시간 구간에 쓴 토큰. 기록에 토큰이 없는 CLI(agy)나 기록을 못 찾으면 null. 디스크를 본다.</summary>
    Usage.TaskTokens? Tokens(SessionRecord session, DateTimeOffset from, DateTimeOffset to) => null;

    /// <summary>지난 대화를 골라 이어 열 수 있는지.</summary>
    bool CanListConversations => false;

    /// <summary>이 폴더에서 했던 지난 대화, 새 것부터. 디스크를 보고 CLI 를 부를 수도 있어 UI 스레드 밖에서 부른다.</summary>
    IReadOnlyList<PastConversation> ListConversations(string workingDirectory) => [];
}

/// <param name="Resumes">이전 대화를 이어 가는지.</param>
public sealed record AgentLaunch(PtyStartInfo StartInfo, bool Resumes);
