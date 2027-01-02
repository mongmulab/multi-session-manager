using System.ComponentModel;
using System.Runtime.CompilerServices;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;
using MultiSessionManager.Pty;

namespace MultiSessionManager.Sessions;

public enum SessionStatus
{
    /// <summary>앱이 막 떴거나 사용자가 멈춘 상태. 선택하면 이어서 시작한다.</summary>
    Idle,
    /// <summary>프로세스를 띄우는 중. 이 사이에 다시 시작을 누르거나 칸이 다시 보여도 두 번 띄우지 않는다.</summary>
    Starting,
    Running,
    Exited,
    Failed,
}

/// <summary>탭 하나. 저장할 정보(<see cref="Record"/>)와 실행 중인 프로세스를 함께 들고 있다.</summary>
public sealed class Session : INotifyPropertyChanged
{
    private PseudoConsoleProcess? _process;
    private SessionStatus _status = SessionStatus.Idle;
    private string _statusDetail = "";
    private AgentActivity _activity;
    private bool _needsAttention;

    public SessionRecord Record { get; }

    public Session(SessionRecord record) => Record = record;

    public string Id => Record.Id;

    public string Title
    {
        get => Record.Title;
        set
        {
            if (Record.Title == value) return;
            Record.Title = value;
            OnPropertyChanged();
        }
    }

    public string WorkingDirectory => Record.WorkingDirectory;

    /// <summary>목록에 붙이는 CLI 이름(Claude · Codex · agy).</summary>
    public string AgentLabel => AgentRouter.ShortName(Record.Agent);

    private string _vaultLabel = "";

    /// <summary>이번 실행에 붙은 vault 모드(목록 표시용). 비어 있으면 붙지 않았다.</summary>
    public string VaultLabel
    {
        get => _vaultLabel;
        set
        {
            if (_vaultLabel == value) return;
            _vaultLabel = value;
            OnPropertyChanged();
        }
    }

    /// <summary>이번 실행을 시작할 때 찍은 저장소 기준. git 저장소가 아니거나 커밋이 없으면 null.</summary>
    public Git.GitDiff.Baseline? Baseline { get; set; }

    /// <summary>변경 보기에서 달고 아직 보내지 않은 줄 메모. 앱을 끄면 사라진다.</summary>
    public System.Collections.ObjectModel.ObservableCollection<Git.DiffNote> DiffNotes { get; } = [];

    /// <summary>이 세션 폴더가 든 git 저장소의 맨 위 폴더. 저장소가 아니면 null.</summary>
    public string? RepoRoot { get; set; }

    /// <summary>이번 실행을 시작한 뒤 바뀐 파일 수(목록 표시용). 0 이면 표시하지 않는다.</summary>
    public int ChangedFiles
    {
        get => _changedFiles;
        set
        {
            if (_changedFiles == value) return;
            _changedFiles = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ChangedText));
        }
    }
    private int _changedFiles;

    private string _delegateText = "";

    /// <summary>맡기기 표시(리뷰 중 · 리뷰 3건 · 자동 1/2 등). 비어 있으면 숨긴다.</summary>
    public string DelegateText
    {
        get => _delegateText;
        set
        {
            if (_delegateText == value) return;
            _delegateText = value;
            OnPropertyChanged();
        }
    }

    public string ChangedText => _changedFiles > 0 ? Localization.Loc.F("list.changed", _changedFiles) : "";

    // 화면 읽기 프로그램이 목록 항목 이름으로 읽는 값. 없으면 형식 이름(MultiSessionManager.Sessions.Session)을 읽는다.
    public override string ToString() => $"{Title} · {AgentLabel} · {StatusText}";

    public SessionStatus Status
    {
        get => _status;
        private set
        {
            if (_status == value) return;
            _status = value;
            // 프로세스가 바뀌면 지난 알림은 의미가 없다.
            if (value != SessionStatus.Running)
            {
                _activity = AgentActivity.Unknown;
                NeedsAttention = false;
                OnPropertyChanged(nameof(Activity));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set
        {
            _statusDetail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>CLI 가 Hook 으로 알려 온 상태. 실행 중일 때만 뜻이 있다.</summary>
    public AgentActivity Activity
    {
        get => _activity;
        private set
        {
            if (_activity == value) return;
            _activity = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>보고 있지 않을 때 턴이 끝났거나 답을 기다리게 됐다. 그 세션을 보면 지운다.</summary>
    public bool NeedsAttention
    {
        get => _needsAttention;
        set
        {
            if (_needsAttention == value) return;
            _needsAttention = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Hook 알림을 반영한다. 실행 중이 아니면(끝난 뒤 늦게 온 알림) 버린다.</summary>
    public void ReportActivity(AgentActivity activity)
    {
        if (Status != SessionStatus.Running) return;
        Activity = activity;
    }

    public string StatusText => Status switch
    {
        SessionStatus.Idle => Loc.T("status.idle"),
        SessionStatus.Starting => Loc.T("status.starting"),
        SessionStatus.Running => Activity switch
        {
            AgentActivity.Working => Loc.T("status.working"),
            AgentActivity.Waiting => Loc.T("status.waiting"),
            AgentActivity.NeedsInput => Loc.T("status.needsInput"),
            AgentActivity.Failed => Loc.T("status.failed"),
            _ => Loc.T("status.running"),
        },
        SessionStatus.Exited => Loc.F("status.exited", StatusDetail).TrimEnd(),
        SessionStatus.Failed => Loc.F("status.startFailed", StatusDetail).TrimEnd(),
        _ => "",
    };

    public bool IsRunning => Status == SessionStatus.Running;
    public bool IsBusy => Status is SessionStatus.Running or SessionStatus.Starting;

    /// <summary>출력 조각. 읽기 스레드에서 불린다.</summary>
    public event Action<Session, string>? Output;

    /// <summary>터미널 알림으로 알아낸 상태(Codex). 읽기 스레드에서 불린다. Hook 과 같은 길로 반영한다.</summary>
    public event Action<Session, AgentActivity>? ActivityHint;

    private OscNotificationScanner? _notifications;
    private bool _typedSinceEnter;

    /// <summary>프로세스가 끝났을 때. 스레드풀에서 불린다.</summary>
    public event Action<Session, int>? Exited;

    /// <summary>
    /// 기록 조회와 CreateProcess 는 스레드풀에서 돈다(세션 하나에 수백 ms 걸려 UI 를 막았다).
    /// UI 스레드에서 불러야 하고, 끝나면 UI 스레드로 돌아와 상태를 바꾼다.
    /// </summary>
    /// <returns>이전 대화를 이어 갔는지. 이미 떠 있거나 띄우는 중이면 null.</returns>
    public async Task<bool?> StartAsync(IAgentAdapter adapter, ProcessJob job, int columns, int rows)
    {
        if (IsBusy) return null;
        Status = SessionStatus.Starting;
        StatusDetail = "";
        Activity = AgentActivity.Unknown;
        var scanner = adapter.ReportsByTerminalNotifications(Record) ? new OscNotificationScanner() : null;
        _notifications = scanner;
        var tracker = new CodexStateTracker();
        _typedSinceEnter = false;
        PseudoConsoleProcess? started = null;
        try
        {
            var (process, resumes) = await Task.Run(() =>
            {
                var launch = adapter.Prepare(Record, columns, rows);
                // 콜백은 띄우는 순간에 붙인다. 첫 출력을 놓치지 않기 위해서다.
                var p = PseudoConsoleProcess.Start(launch.StartInfo, job,
                    text =>
                    {
                        Output?.Invoke(this, text);
                        if (scanner is null) return;
                        foreach (var notice in scanner.FeedAll(text))
                        {
                            var hint = tracker.Next(notice);
                            // 알림은 드물다(턴마다 몇 번). 상태가 안 바뀔 때 원인을 가리려고 남긴다. 7501 은 상태 글이라 그대로 둔다.
                            AppLog.Info(notice.Code == 7501 ? $"터미널 상태 {Id} {(notice.Text.Length > 80 ? notice.Text[..80] : notice.Text)} → {hint}" : $"터미널 알림 {Id} {hint} {notice.Text.Length}자");
                            if (hint is { } h) ActivityHint?.Invoke(this, h);
                        }
                    },
                    code => OnExited(started, code));
                return (p, launch.Resumes);
            });
            int? exitedEarly;
            lock (_gate)
            {
                started = process;
                _process = process;
                exitedEarly = _pendingExit;
            }
            Record.LastStartedAt = DateTimeOffset.Now;
            Status = SessionStatus.Running;
            // 띄우는 사이에 이미 끝났으면(잘못된 폴더 등) 종료 코드만 남아 있다. 여기서 마무리한다.
            if (exitedEarly is { } code)
                OnExited(process, code);
            return resumes;
        }
        catch (Exception ex)
        {
            StatusDetail = ex.Message;
            Status = SessionStatus.Failed;
            throw;
        }
    }

    private readonly object _gate = new();
    private int? _pendingExit;

    private void OnExited(PseudoConsoleProcess? process, int code)
    {
        lock (_gate)
        {
            // StartAsync 가 아직 _process 를 채우기 전에 끝난 경우: 값만 남겨 두고 StartAsync 가 마무리한다.
            if (process is null || _process is null && Status == SessionStatus.Starting)
            {
                _pendingExit = code;
                return;
            }
            if (!ReferenceEquals(_process, process)) return;
            _pendingExit = null;
            _process = null;
        }
        StatusDetail = $"({code})";
        Status = SessionStatus.Exited;
        Exited?.Invoke(this, code);
        ThreadPool.QueueUserWorkItem(_ => process.Dispose());
    }

    /// <summary>사용자가 이 세션에 글이나 Enter 를 쳤다(포커스 보고 같은 제어 순서는 빼고). UI 스레드에서 불린다.</summary>
    public event Action<Session>? UserTyped;

    private int _pendingChars;

    /// <summary>
    /// 입력칸에 아직 보내지 않은 글이 있을 것 같은지. 친 글자 수를 세고 Enter · Esc · Ctrl+C · Ctrl+U 에서 비운다.
    /// 화면을 읽지 않고 키만 세므로 어림값이다. 맡기기가 결과를 넣어도 되는지 볼 때 쓴다(모르면 넣지 않는 쪽).
    /// </summary>
    public bool HasPendingInput => _pendingChars > 0;

    internal static int CountPending(int current, string input, bool confirming)
    {
        if (input is "\u001b" or "\u0003" or "\u0015") return 0;
        // 확인 화면에서 누른 키(1 · y 등)는 입력칸에 남지 않는다.
        if (confirming) return 0;
        if (input.StartsWith('\u001b')) return current;
        var count = current;
        foreach (var c in input)
        {
            if (c == '\r') count = 0;
            else if (c is '\u007f' or '\b') count = Math.Max(0, count - 1);
            else if (c >= ' ') count++;
        }
        return count;
    }

    /// <summary>
    /// 맡기기 결과를 입력칸에 붙여 넣고 보낸다. bracketed paste 로 감싸 여러 줄이 중간에 전송되지 않게 하고,
    /// Enter 는 붙여넣기가 자리 잡은 뒤 따로 보낸다. 사용자가 친 것이 아니므로 UserTyped 는 올리지 않는다.
    /// </summary>
    public async Task<bool> PasteAndSubmitAsync(string text, TimeSpan settle)
    {
        if (_process is null || Status != SessionStatus.Running) return false;
        _process.Write(PasteSequence(text));
        await Task.Delay(settle);
        if (_process is null) return false;
        _process.Write("\r");
        _pendingChars = 0;
        Activity = AgentActivity.Working;
        return true;
    }

    /// <summary>bracketed paste 로 감싼 글. 줄바꿈은 터미널 붙여넣기와 같이 \r 로 맞춘다(terminal.js 의 term.paste 와 같다).</summary>
    public static string PasteSequence(string text) =>
        "\u001b[200~" + text.Replace("\r\n", "\n").Replace('\n', '\r') + "\u001b[201~";

    public void Write(string text)
    {
        _process?.Write(text);
        if (Status != SessionStatus.Running) return;
        _pendingChars = CountPending(_pendingChars, text, Activity == AgentActivity.NeedsInput);
        if (!text.StartsWith('\u001b') || text == "\u001b") UserTyped?.Invoke(this);
        if (_notifications is null)
        {
            Activity = AfterInput(Activity, text);
            return;
        }
        Activity = AfterInputWithoutHooks(Activity, text, ref _typedSinceEnter);
    }

    /// <summary>
    /// Hook 없는 CLI(Codex)는 "작업 시작" 알림이 없다. 글을 치고 Enter 를 누르면 작업 중으로 본다(빈 Enter 는 무시).
    /// 승인 화면에서 답하면 Codex 는 턴을 이어 가므로 작업 중. 끝은 터미널 알림이 알려 준다.
    /// </summary>
    internal static AgentActivity AfterInputWithoutHooks(AgentActivity current, string input, ref bool typed)
    {
        if (input is "\u001b" or "\u0003")
        {
            typed = false;
            return current is AgentActivity.Working or AgentActivity.NeedsInput ? AgentActivity.Waiting : current;
        }
        if (current == AgentActivity.NeedsInput) return AgentActivity.Working;
        // 포커스 · 커서 보고 같은 제어 순서는 사람이 친 글이 아니다.
        if (input.StartsWith('\u001b')) return current;
        var enter = input.EndsWith('\r');
        if (input.Any(c => c >= ' ' && c != '\u007f')) typed = true;
        if (!enter || !typed) return current;
        typed = false;
        return AgentActivity.Working;
    }

    /// <summary>
    /// 사용자가 턴을 끊으면(Esc · Ctrl+C) Claude 는 Stop Hook 을 보내지 않는다. 권한 확인을 Esc 로 거절할 때도 같다.
    /// 그대로 두면 "작업 중" · "확인 필요" 에 머물러서, 키 입력으로 보탠다.
    /// </summary>
    internal static AgentActivity AfterInput(AgentActivity current, string input) => (current, input) switch
    {
        (AgentActivity.Working or AgentActivity.NeedsInput, "\u001b" or "\u0003") => AgentActivity.Waiting,
        // 확인 화면에 다른 답을 했다. 허락이면 곧 PostToolUse 가, 아니면 Stop 이 온다. 그때까지는 모른다.
        (AgentActivity.NeedsInput, _) => AgentActivity.Unknown,
        _ => current,
    };

    public void Resize(int columns, int rows) => _process?.Resize(columns, rows);

    /// <summary>프로세스를 끝낸다. 대화 기록은 CLI 쪽에 남아 있어 다시 시작하면 이어진다.</summary>
    public void Stop()
    {
        PseudoConsoleProcess? process;
        lock (_gate)
        {
            process = _process;
            if (process is null) return;
            _process = null;
            _pendingExit = null;
        }
        process.Dispose();
        StatusDetail = "";
        Status = SessionStatus.Idle;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
