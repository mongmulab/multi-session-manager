using System.IO;
using System.Windows;
using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>비교 실행: 작업 트리 · 세션 만들기, 끝 지켜보기, 교차 리뷰, 고르기.</summary>
public partial class MainWindow
{
    private Contest? _contest;
    private ContestBoard? _board;
    private ContestChecker? _contestChecker;

    private ContestChecker ContestChecks
    {
        get
        {
            if (_contestChecker is not null) return _contestChecker;
            _contestChecker = new ContestChecker((folder, command, ct) =>
                VerifyRunner.RunAsync(folder, command, TimeSpan.FromMinutes(App.Settings.Delegate.BoardVerifyTimeoutMinutes), ct));
            _contestChecker.Changed += c =>
            {
                if (c.CheckResult is { } r) AppLog.Info($"비교 실행 검증 {c.Kind} {(r.Passed ? "통과" : r.TimedOut ? "시간 초과" : "실패 " + r.ExitCode)}");
                _board?.Refresh();
            };
            return _contestChecker;
        }
    }

    private void OnContest(object? sender, RoutedEventArgs? e) => _ = StartContestAsync();

    private async Task StartContestAsync()
    {
        if (_manager is null) return;
        if (_contest is { AllFinished: false })
        {
            ShowBoard();
            return;
        }
        if (Selected is not { } source)
        {
            SetStatus(Loc.T("contest.pickSession"));
            return;
        }
        var root = await Task.Run(() => Git.GitWorktree.RepositoryRoot(source.WorkingDirectory));
        if (root is null)
        {
            SetStatus(Loc.T("worktree.notRepo"));
            return;
        }
        // 작업 트리는 저장소 맨 위에서 만든다(worktree 세션에서 열었으면 원본 저장소로).
        root = Git.GitDiff.MainRepository(root) ?? root;
        var dialog = new ContestDialog(root, _router.Kinds.ToList(), Contest.SuggestName(DateTime.Now),
            kind => UsageLimitFor(kind) is { } l ? Usage.UsageGuard.Note(l, DateTimeOffset.Now) : null,
            App.Settings.Delegate.VerifyCommandFor(root)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var contest = new Contest { Name = dialog.ContestName, Task = dialog.Task, Root = root, VerifyCommand = dialog.VerifyCommand };
        // 지난 비교 실행의 검증이 아직 돌고 있으면 멈춘다.
        if (_contest is { } previous)
            foreach (var old in previous.Contestants) await ContestChecks.StopAsync(old);
        var kinds = dialog.Kinds;
        SetStatus(Loc.T("worktree.creating"));
        foreach (var kind in kinds)
        {
            var name = Contest.WorktreeName(contest.Name, kind);
            var (created, error) = await Task.Run(() => Git.GitWorktree.Add(root, name));
            if (created is null)
            {
                AppLog.Info($"비교 실행 작업 트리 실패 {root} {name}: {error}");
                SetStatus(Loc.F("worktree.failed", error ?? ""));
                if (contest.Contestants.Count == 0) return;
                break;
            }
            var session = AddSession(created.Path, $"{Path.GetFileName(root)} · {contest.Name} · {AgentRouter.DisplayName(kind)}", kind,
                initialPrompt: Contest.Prompt(contest.Task, kinds.Count, contest.VerifyCommand));
            contest.Contestants.Add(new Contestant { Kind = kind, SessionId = session.Id, Folder = created.Path, Branch = created.Branch });
        }
        _contest = contest;
        AppLog.Info($"비교 실행 시작 {contest.Id} {string.Join(",", contest.Contestants.Select(c => c.Kind))} {contest.Task.Length}자");
        // 참가자를 나란히 보이게 칸을 나누고, 화면에 없어도 바로 띄운다.
        SetLayoutMode(contest.Contestants.Count <= 2 ? 2 : 4);
        foreach (var c in contest.Contestants)
            if (Find(c.SessionId) is { } s)
            {
                Layout.Show(s.Id);
                if (s.Status == SessionStatus.Idle && _autoStarted.Add(s.Id)) StartSession(s);
            }
        PushLayout();
        SetStatus(Loc.F("contest.started", contest.Contestants.Count, contest.Name));
        UpdateContestStatus();
        ShowBoard();
    }

    private void ShowBoard()
    {
        if (_contest is null) return;
        if (_board is { } open && open.Contest == _contest)
        {
            open.Refresh();
            open.Activate();
            return;
        }
        _board?.Close();
        var board = new ContestBoard(_contest, Find) { Owner = this };
        board.GoTo += c => { if (Find(c.SessionId) is { } s) GoTo(s); };
        board.ShowDiff += c => { if (Find(c.SessionId) is { } s) ShowDiffFor(s); };
        board.Pick += c => PickContestant(c);
        board.CrossReview += () => _ = CrossReviewAsync();
        board.Verify += command => _ = VerifyContestAsync(command);
        board.Cleanup += () => _ = CleanupContestAsync();
        board.Closed += (_, _) => { if (_board == board) _board = null; };
        _board = board;
        board.Show();
    }

    /// <summary>
    /// 고르지 않은 참가자의 작업 트리 폴더와 브랜치를 지운다. 커밋하지 않은 변경도 버리므로 목록을 보여 주고 묻는다.
    /// 그 세션이 아직 열려 있으면 먼저 닫는다. 고른 참가자는 건드리지 않는다.
    /// </summary>
    private async Task CleanupContestAsync()
    {
        if (_contest is not { } contest) return;
        var leftovers = contest.Leftovers;
        if (leftovers.Count == 0) return;
        var list = string.Join("\n", leftovers.Select(c =>
        {
            var changed = Find(c.SessionId) is { ChangedFiles: > 0 } s ? " · " + Loc.F("list.changed", s.ChangedFiles) : "";
            return $"{AgentRouter.DisplayName(c.Kind)}{changed}\n  {c.Folder}\n  {c.Branch}";
        }));
        if (!ConfirmDialog.Ask(this, Loc.T("contest.cleanupTitle"), Loc.F("contest.cleanupHeading", leftovers.Count),
                Loc.F("contest.cleanupBody", list), Loc.T("contest.cleanupOk")))
            return;
        var failed = new List<string>();
        foreach (var c in leftovers)
        {
            if (Find(c.SessionId) is { } open) RemoveSession(open);
            await ContestChecks.StopAsync(c);
            var error = await Task.Run(() => Git.GitWorktree.Remove(contest.Root, c.Folder, c.Branch));
            if (error is null) c.Removed = true;
            else
            {
                AppLog.Info($"비교 실행 정리 실패 {contest.Id} {c.Folder}: {error}");
                failed.Add($"{AgentRouter.DisplayName(c.Kind)}: {error}");
            }
        }
        AppLog.Info($"비교 실행 정리 {contest.Id} 지움 {leftovers.Count - failed.Count} 실패 {failed.Count}");
        SetStatus(failed.Count == 0 ? Loc.F("contest.cleanedStatus", leftovers.Count)
            : Loc.F("contest.cleanupFailed", string.Join(" · ", failed)));
        UpdateContestStatus();
        _board?.Refresh();
    }

    private void OnContestStatus(object sender, RoutedEventArgs e) => ShowBoard();

    /// <summary>OnHook 이 부른다.</summary>
    private void ContestActivity(Session session)
    {
        if (_contest is not { } contest || !contest.OnActivity(session.Id, session.Activity, DateTimeOffset.Now)) return;
        ContestChanged(contest);
        if (contest.For(session.Id) is { Finished: true } c) _ = SettleContestantAsync(contest, c, session);
    }

    private void ContestGone(Session session)
    {
        if (_contest is { } contest && contest.OnGone(session.Id, DateTimeOffset.Now))
        {
            ContestChanged(contest);
            AnnounceContest(contest);
        }
    }

    /// <summary>참가자가 끝났다: 바뀐 줄과 토큰을 세고, 검증 명령이 있으면 돌린 뒤 모두 끝났는지 본다.</summary>
    private async Task SettleContestantAsync(Contest contest, Contestant c, Session session)
    {
        _settling.Add(c);
        try
        {
            // 검증이 만드는 파일이 섞이지 않게 줄 수를 먼저 센다.
            if (session is { RepoRoot: { } root, Baseline: { } baseline })
                c.Lines = await Task.Run(() => Git.GitDiff.LineCounts(root, baseline));
            // CLI 는 턴 끝을 알린 뒤에 마지막 기록을 쓰기도 한다.
            await Task.Delay(TimeSpan.FromSeconds(2));
            var to = DateTimeOffset.Now;
            c.Tokens = await Task.Run(() => _router.Tokens(session.Record, contest.StartedAt, to));
            _board?.Refresh();
            if (contest.PickedSessionId is null) await ContestChecks.CheckAsync(c, contest.VerifyCommand);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Info($"비교 실행 결과 세기 실패 {contest.Id} {c.Kind}: {ex.Message}");
        }
        finally
        {
            _settling.Remove(c);
        }
        _board?.Refresh();
        AnnounceContest(contest);
    }

    private readonly HashSet<Contestant> _settling = [];

    /// <summary>판의 [검증]: 끝난 참가자를 고친 명령으로 다시 검증한다. 아직 일하는 참가자도 끝나면 이 명령으로 검증한다.</summary>
    private async Task VerifyContestAsync(string command)
    {
        if (_contest is not { } contest) return;
        contest.VerifyCommand = command;
        await Task.WhenAll(contest.Contestants.Where(Contest.CanCheck).Select(c => ContestChecks.CheckAsync(c, command)).ToList());
        if (contest.CheckSummary() is { Length: > 0 } checks) SetStatus(Loc.F("contest.summaryChecks", checks));
    }

    private void ContestChanged(Contest contest)
    {
        _board?.Refresh();
        UpdateContestStatus();
    }

    /// <summary>모두 끝나고 검증까지 마쳤으면 한 번 알린다.</summary>
    private void AnnounceContest(Contest contest)
    {
        if (contest.Announced || contest != _contest || !contest.AllFinished || contest.PickedSessionId is not null
            || contest.Contestants.Any(_settling.Contains)) return;
        contest.Announced = true;
        AppLog.Info($"비교 실행 모두 끝남 {contest.Id} " + string.Join(",", contest.Contestants.Select(c => $"{c.Kind}:{c.State}:{c.Check}")));
        var text = Loc.F("contest.allDone", contest.Name) + (contest.CheckSummary() is { Length: > 0 } checks ? ". " + Loc.F("contest.summaryChecks", checks) : "");
        SetStatus(text);
        if (!IsLooking) _tray?.Notify(Loc.T("contest.title"), text, null);
    }

    private void UpdateContestStatus()
    {
        var c = _contest;
        // 고른 뒤에도 지우지 않은 작업 트리가 있으면 판을 다시 열 수 있게 남긴다.
        ContestStatus.Visibility = c is not null && (c.PickedSessionId is null || c.Leftovers.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        if (c is not null)
            ContestStatus.Content = c.PickedSessionId is null ? Loc.F("contest.status", c.FinishedCount, c.Contestants.Count)
                : Loc.F("contest.statusCleanup", c.Leftovers.Count);
    }

    private void ShowDiffFor(Session session)
    {
        if (OpenDiff(session.WorkingDirectory, session) is { } open)
        {
            open.Activate();
            return;
        }
        try
        {
            NewDiff(session.WorkingDirectory, session).Show();
        }
        catch (Exception ex)
        {
            AppLog.Error($"변경 보기 창을 못 엶 {session.WorkingDirectory}", ex);
            SetStatus(Loc.F("diff.failed", ex.Message));
        }
    }

    /// <summary>
    /// 참가자마다 나머지 참가자의 CLI 가 읽기 전용으로 리뷰한다. 결과는 각 세션의 리뷰 표시(목록 · 판)로 본다.
    /// 외부 전송 허락이 없으면 한 번 묻고, 비밀값으로 보이는 줄이 있는 참가자는 건너뛴다.
    /// </summary>
    private async Task CrossReviewAsync()
    {
        if (_contest is not { } contest || _delegator is null || _delegateJob is null) return;
        var started = 0;
        var skipped = new List<string>();
        var asked = false;
        foreach (var c in contest.Contestants.Where(c => c.State == ContestantState.Done))
        {
            if (Find(c.SessionId) is not { } session || _delegator.IsRunning(session)) continue;
            var kinds = contest.ReviewersFor(c);
            if (Reviewers.NameFor(kinds) is not { } name) continue;
            var prep = await _delegator.PrepareAsync(session);
            if (prep.Error is not null || !prep.HasChanges)
            {
                skipped.Add(Loc.F("contest.skipNoChanges", AgentRouter.DisplayName(c.Kind)));
                continue;
            }
            if (prep.Secrets.Count > 0)
            {
                skipped.Add(Loc.F("contest.skipSecrets", AgentRouter.DisplayName(c.Kind), prep.Secrets.Count));
                continue;
            }
            if (prep.Allowed is null)
            {
                if (asked) continue;
                asked = true;
                if (!ConfirmDialog.Ask(this, Loc.T("contest.allowTitle"), Loc.F("contest.allowHeading", Path.GetFileName(contest.Root)),
                        Loc.T("contest.allowBody"), Loc.T("contest.allowOk")))
                    return;
                prep = AllowRepo(prep);
            }
            var runner = Reviewers.Create(name, App.Settings, _delegateJob);
            if (!runner.Available)
            {
                skipped.Add(Loc.F("contest.skipNoRunner", runner.DisplayName));
                continue;
            }
            if (_delegator.Start(session, prep, DelegateMode.Manual, Loc.T("contest.reviewNote"), reviewer: runner)) started++;
        }
        AppLog.Info($"비교 실행 교차 리뷰 {contest.Id} 시작 {started} 건너뜀 {skipped.Count}");
        SetStatus(Loc.F("contest.reviewStarted", started) + (skipped.Count > 0 ? " " + string.Join(" ", skipped) : ""));
        _board?.Refresh();
    }

    /// <summary>하나를 고른다: 나머지 세션을 닫고, 합치는 명령을 클립보드에 넣는다. 작업 트리 · 브랜치는 지우지 않는다.</summary>
    private void PickContestant(Contestant picked)
    {
        if (_contest is not { } contest) return;
        var others = contest.Contestants.Where(c => c != picked).Select(c => Find(c.SessionId)).OfType<Session>().ToList();
        var command = contest.MergeCommand(picked);
        if (!ConfirmDialog.Ask(this, Loc.T("contest.pickTitle"), Loc.F("contest.pickHeading", AgentRouter.DisplayName(picked.Kind)),
                Loc.F("contest.pickBody", others.Count, picked.Folder, command), Loc.T("contest.pickOk")))
            return;
        foreach (var s in others) RemoveSession(s);
        contest.PickedSessionId = picked.SessionId;
        foreach (var c in contest.Contestants.Where(c => c != picked)) _ = ContestChecks.StopAsync(c);
        var copied = true;
        try
        {
            Clipboard.SetText(command);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            // 다른 프로그램이 클립보드를 잡고 있으면 넣지 못한다. 상태줄에 명령을 그대로 보인다.
            copied = false;
            AppLog.Info($"비교 실행 합치는 명령을 클립보드에 넣지 못함: {ex.Message}");
        }
        AppLog.Info($"비교 실행 고름 {contest.Id} {picked.Kind} 닫음 {others.Count}");
        SetStatus(copied ? Loc.F("contest.pickedStatus", AgentRouter.DisplayName(picked.Kind)) : Loc.F("contest.pickedNoClip", command));
        UpdateContestStatus();
        _board?.Refresh();
        if (Find(picked.SessionId) is { } winner) GoTo(winner);
    }
}
