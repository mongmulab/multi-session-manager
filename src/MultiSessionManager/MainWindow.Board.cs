using System.IO;
using System.Windows;
using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>작업판: 일마다 작업 트리 · 새 세션 만들기와 창의 작업 트리 동작(변경 보기 · 합치는 명령 · 지우기).</summary>
public partial class MainWindow
{
    /// <summary>
    /// board_assign 의 new_session. 맡기는 세션의 저장소에 <c>board-&lt;번호&gt;</c> 작업 트리와 브랜치를 만들고 그 CLI 세션을 연다.
    /// 첫 입력(요청)은 세션을 만든 바로 그 자리에서 정한다: 칸이 뜨며 세션이 시작되기 전에.
    /// </summary>
    private async Task<(BoardSpawn? Spawn, string? Error)> SpawnBoardWorktreeAsync(Session from, BoardTask task, string agent, string message,
        Func<Session, string, string?> promptFor)
    {
        var o = App.Settings.Delegate;
        if (!o.BoardWorktrees || _manager is null || _taskBoard is null) return (null, Loc.T("board.worktreeOff"));
        var kind = _router.Kinds.FirstOrDefault(k => string.Equals(k, agent, StringComparison.OrdinalIgnoreCase)
            || string.Equals(AgentRouter.DisplayName(k), agent, StringComparison.OrdinalIgnoreCase));
        if (kind is null) return (null, Loc.F("board.badAgent", agent, string.Join(", ", _router.Kinds)));
        if (UsageLimitFor(kind) is { } limit)
            return (null, Loc.F("board.agentLimited", AgentRouter.DisplayName(kind), Usage.UsageGuard.Note(limit, DateTimeOffset.Now)));
        if (_taskBoard.OpenWorktrees >= DelegateOptions.BoardMaxWorktrees) return (null, Loc.F("board.worktreeMax", DelegateOptions.BoardMaxWorktrees));
        var found = await Task.Run(() => Git.GitWorktree.RepositoryRoot(from.WorkingDirectory));
        if (found is null) return (null, Loc.F("board.notRepo", from.WorkingDirectory));
        var root = Git.GitDiff.MainRepository(found) ?? found;
        var name = FreeWorktreeName(root, "board-" + task.Id[2..]);
        var path = Git.GitWorktree.PathFor(root, name);
        var branch = Git.GitWorktree.BranchPrefix + name;
        // 앞선 일의 브랜치에서 시작한다. 같은 저장소에 그 브랜치가 있을 때만.
        if (task.StartBranch is { } start && !await Task.Run(() => Git.GitCli.Run(root, "rev-parse", "--verify", "--quiet", "refs/heads/" + start).Ok))
            task.StartBranch = null;
        // 예약할 때 이미 물었다(앞선 일을 기다린 맡기기).
        var approved = task.Queue is { Approved: true };
        if (o.SessionToolConfirm && !approved && !await ConfirmBoardSpawnAsync(from, kind, path, branch, message)) return (null, Loc.T("relay.declined"));
        var startAt = task.StartBranch ?? "HEAD";
        var (created, error) = await Task.Run(() => Git.GitWorktree.Add(root, name, startAt));
        if (created is null)
        {
            AppLog.Info($"작업판 작업 트리 실패 {root} {name}: {error}");
            return (null, Loc.F("worktree.failed", error ?? ""));
        }
        var session = AddSession(created.Path, $"{Path.GetFileName(root)} · {task.Id} · {AgentRouter.DisplayName(kind)}", kind);
        // 여기와 InitialPrompt 사이에 await 가 없어야 한다. 칸이 뜨면(다음 메시지) 세션이 시작되며 첫 입력을 가져간다.
        if (promptFor(session, created.Branch) is not { } prompt)
        {
            RemoveSession(session);
            await Task.Run(() => Git.GitWorktree.Remove(root, created.Path, created.Branch));
            return (null, null);
        }
        session.Record.InitialPrompt = prompt;
        // 칸에 안 보이면(칸이 다 찼다) 지금 띄운다. 보이면 칸이 크기를 잰 뒤 저절로 띄운다.
        if (!Layout.IsVisible(session.Id) && session.Status == SessionStatus.Idle && _autoStarted.Add(session.Id)) StartSession(session);
        SetStatus(Loc.F("board.spawned", task.Id, session.Title, created.Branch));
        return (new BoardSpawn(session, root, created.Path, created.Branch), null);
    }

    /// <summary>폴더가 든 저장소의 맨 위(작업 트리라면 원본 저장소). 저장소가 아니면 null.</summary>
    private static string? BoardRepoRoot(string folder)
    {
        var found = Git.GitWorktree.RepositoryRoot(folder);
        return found is null ? null : Git.GitDiff.MainRepository(found) ?? found;
    }

    /// <summary>작업판 검증: 저장소 기본 명령 · 돌리기 · 다시 맡길 횟수를 설정에 잇는다.</summary>
    private void WireBoardVerify(TaskBoard board)
    {
        board.RepoVerify = async folder => App.Settings.Delegate.BoardVerify.Count > 0 && await Task.Run(() => BoardRepoRoot(folder)) is { } root
            ? App.Settings.Delegate.VerifyCommandFor(root) : null;
        board.RunVerify = (folder, command) => VerifyRunner.RunAsync(folder, command, TimeSpan.FromMinutes(App.Settings.Delegate.BoardVerifyTimeoutMinutes));
        board.VerifyRetries = () => App.Settings.Delegate.BoardVerifyRetries;
    }

    /// <summary>작업판 맡기기 예약: 앞선 일을 기다리는 new_session 확인 창과, 몇 초마다 예약을 살피는 시계.</summary>
    private void WireBoardQueue(TaskBoard board)
    {
        board.ConfirmQueuedSpawn = (from, task, agent, message) =>
        {
            var kind = _router.Kinds.FirstOrDefault(k => string.Equals(k, agent, StringComparison.OrdinalIgnoreCase)
                || string.Equals(AgentRouter.DisplayName(k), agent, StringComparison.OrdinalIgnoreCase)) ?? agent;
            return ConfirmBoardSpawnAsync(from, kind, Loc.T("board.queuePathLater"), Loc.T("board.queuePathLater"), message + "\n\n" + Loc.T("board.queueConfirmTail"));
        };
        _boardQueueTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _boardQueueTimer.Tick += async (_, _) =>
        {
            if (board.HasQueued) await board.PumpAsync();
        };
        _boardQueueTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _boardQueueTimer;

    /// <summary>작업판 토큰 세기: 맡은 세션의 CLI 대화 기록에서 그 구간을 센다(디스크를 보므로 UI 스레드 밖에서).</summary>
    private void WireBoardTokens(TaskBoard board)
    {
        board.MeasureTokens = (task, from, to) =>
            task.AssigneeId is { } id && Find(id) is { } session
                ? Task.Run(() => _router.Tokens(session.Record, from, to))
                : Task.FromResult<Usage.TaskTokens?>(null);
        board.TokenLimit = () => App.Settings.Delegate.BoardTokenLimit;
        board.StopTurn = id =>
        {
            if (Find(id) is not { IsRunning: true } session) return;
            session.Write("\u001b");
            SetStatus(Loc.F("board.tokenLimitStopped", session.Title));
        };
        // 진행 중인 일의 토큰을 1분마다 센다(지금까지 쓴 양을 판에 보이고, 상한을 넘으면 멈춘다).
        _boardTokenTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _boardTokenTimer.Tick += async (_, _) =>
        {
            if (board.Tasks.Any(t => t.Status == Delegation.BoardStatus.Doing)) await board.CheckTokensAsync();
        };
        _boardTokenTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _boardTokenTimer;

    /// <summary>
    /// 작업판 알림. Slack 은 설정(작업판 알림 · 보고 있을 때도)대로 모든 종류를, Windows 알림은 자리를 비웠을 때 막힘과 모두 끝남만 보낸다
    /// (끝남 하나하나는 세션의 턴 끝 알림과 겹친다).
    /// </summary>
    private void OnBoardEvent(BoardEvent e)
    {
        AppLog.Info($"작업판 알림 {e.Kind} {e.Task.Id}");
        // 열린 일이 다 끝나면 보고서를 남긴다(클립보드는 건드리지 않는다).
        if (e.Kind == BoardEventKind.AllDone && SaveBoardReport(clipboard: false) is { } report) SetStatus(Loc.F("board.reportAuto", report));
        var slack = App.Settings.Slack;
        if (_slack is { State: Messaging.SlackState.Connected } && slack.NotifyBoard && (slack.WhenLooking || !IsLooking))
            _ = SendSlackAsync(Messaging.SlackBoard.Post(e, slack.Buttons && slack.AllowInput), null);
        if (_tray is not null && App.Settings.Notify && !IsLooking && e.Kind is BoardEventKind.Blocked or BoardEventKind.AllDone)
            _tray.Notify(Loc.T("board.title"), Messaging.SlackBoard.Line(e), e);
    }

    /// <summary>작업판 결과 보고서를 쓴다. 손으로 누르면 클립보드에도 넣는다. 쓴 파일 경로.</summary>
    private string? SaveBoardReport(bool clipboard)
    {
        if (_taskBoard is not { Tasks.Count: > 0 } board) return null;
        var now = DateTimeOffset.Now;
        var text = BoardReport.Build(board.Tasks, now);
        var path = BoardReport.Save(BoardReport.Folder(board.FilePath ?? TaskBoard.DefaultFile()), text, now);
        AppLog.Info($"작업판 보고서 {(path ?? "쓰지 못함")} {text.Length}자");
        if (!clipboard) return path;
        var copied = true;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { copied = false; }
        var info = path is null ? Loc.T(copied ? "board.reportCopiedOnly" : "board.reportFailed")
            : Loc.F(copied ? "board.reportSaved" : "board.reportSavedNoClip", path);
        SetStatus(info);
        _boardWindow?.ShowInfo(info, path is null && !copied);
        return path;
    }

    private void BoardReportNow() => SaveBoardReport(clipboard: true);

    private static string FreeWorktreeName(string root, string name)
    {
        var candidate = name;
        for (var n = 2; Directory.Exists(Git.GitWorktree.PathFor(root, candidate)) || Git.GitCli.Run(root, "rev-parse", "--verify", "--quiet", "refs/heads/" + Git.GitWorktree.BranchPrefix + candidate).Ok; n++)
            candidate = $"{name}-{n}";
        return candidate;
    }

    private async Task<bool> ConfirmBoardSpawnAsync(Session from, string kind, string path, string branch, string message)
    {
        if (!IsLooking) _tray?.Notify(from.Title, Loc.F("board.notifySpawn", AgentRouter.DisplayName(kind)), from.Id);
        if (!IsVisible || WindowState == WindowState.Minimized) ShowFromTray();
        await System.Windows.Threading.Dispatcher.Yield();
        var shown = message.Length > 1500 ? message[..1500] + "\n…" : message;
        return ConfirmDialog.Ask(_boardWindow is { IsVisible: true } ? _boardWindow : this, Loc.T("board.spawnTitle"),
            Loc.F("board.spawnHeading", from.Title, from.AgentLabel, AgentRouter.DisplayName(kind)),
            Loc.F("board.spawnBody", path, branch, shown), Loc.T("board.spawnOk"));
    }

    // ── 작업판 창의 작업 트리 동작 ──

    private void BoardGoTo(BoardTask task)
    {
        if (task.AssigneeId is { } id && Find(id) is { } s) GoTo(s);
    }

    private void BoardDiff(BoardTask task)
    {
        if (task.AssigneeId is { } id && Find(id) is { } s) ShowDiffFor(s);
    }

    private void BoardCopyMerge(BoardTask task)
    {
        if (task.MergeCommand is not { } command) return;
        try
        {
            Clipboard.SetText(command);
            SetStatus(Loc.F("board.mergeCopied", command));
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            SetStatus(command);
        }
    }

    /// <summary>이 일의 작업 트리 폴더와 브랜치를 지운다. 커밋하지 않은 변경 · 합치지 않은 커밋도 버리므로 묻는다. 세션이 열려 있으면 닫는다.</summary>
    private async Task BoardRemoveWorktreeAsync(BoardTask task)
    {
        if (!task.HasWorktree || task.Root is null || task.Folder is null || task.Branch is null || _taskBoard is null) return;
        var open = task.AssigneeId is { } id ? Find(id) : null;
        var changed = open is { ChangedFiles: > 0 } ? Loc.F("list.changed", open.ChangedFiles) : "";
        var owner = _boardWindow is { IsVisible: true } ? (Window)_boardWindow : this;
        if (!ConfirmDialog.Ask(owner, Loc.T("board.cleanTitle"), Loc.F("board.cleanHeading", task.Id),
                Loc.F("board.cleanBody", task.Folder, task.Branch, changed, task.Status == Delegation.BoardStatus.Doing ? Loc.T("board.cleanDoing") : ""), Loc.T("board.cleanOk")))
            return;
        if (open is not null) RemoveSession(open);
        var error = await Task.Run(() => Git.GitWorktree.Remove(task.Root, task.Folder, task.Branch));
        if (error is null)
        {
            _taskBoard.MarkWorktreeRemoved(task.Id);
            SetStatus(Loc.F("board.cleaned", task.Branch));
        }
        else
        {
            AppLog.Info($"작업판 작업 트리 지우기 실패 {task.Id} {task.Folder}: {error}");
            SetStatus(Loc.F("board.cleanFailed", error));
        }
    }
}
