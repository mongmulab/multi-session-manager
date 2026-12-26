using System.IO;
using System.Windows;
using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>같은 과제 겨루기: 작업 트리 · 세션 만들기, 끝 지켜보기, 교차 리뷰, 고르기.</summary>
public partial class MainWindow
{
    private Contest? _contest;
    private ContestBoard? _board;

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
        var dialog = new ContestDialog(root, _router.Kinds.ToList(), Contest.SuggestName(DateTime.Now)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var contest = new Contest { Name = dialog.ContestName, Task = dialog.Task, Root = root };
        var kinds = dialog.Kinds;
        SetStatus(Loc.T("worktree.creating"));
        foreach (var kind in kinds)
        {
            var name = Contest.WorktreeName(contest.Name, kind);
            var (created, error) = await Task.Run(() => Git.GitWorktree.Add(root, name));
            if (created is null)
            {
                AppLog.Info($"겨루기 작업 트리 실패 {root} {name}: {error}");
                SetStatus(Loc.F("worktree.failed", error ?? ""));
                if (contest.Contestants.Count == 0) return;
                break;
            }
            var session = AddSession(created.Path, $"{Path.GetFileName(root)} · {contest.Name} · {AgentRouter.DisplayName(kind)}", kind,
                initialPrompt: Contest.Prompt(contest.Task, kinds.Count));
            contest.Contestants.Add(new Contestant { Kind = kind, SessionId = session.Id, Folder = created.Path, Branch = created.Branch });
        }
        _contest = contest;
        AppLog.Info($"겨루기 시작 {contest.Id} {string.Join(",", contest.Contestants.Select(c => c.Kind))} {contest.Task.Length}자");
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
        board.Closed += (_, _) => { if (_board == board) _board = null; };
        _board = board;
        board.Show();
    }

    private void OnContestStatus(object sender, RoutedEventArgs e) => ShowBoard();

    /// <summary>OnHook 이 부른다.</summary>
    private void ContestActivity(Session session)
    {
        if (_contest is not { } contest || !contest.OnActivity(session.Id, session.Activity, DateTimeOffset.Now)) return;
        ContestChanged(contest);
    }

    private void ContestGone(Session session)
    {
        if (_contest is { } contest && contest.OnGone(session.Id, DateTimeOffset.Now)) ContestChanged(contest);
    }

    private void ContestChanged(Contest contest)
    {
        _board?.Refresh();
        UpdateContestStatus();
        if (!contest.AllFinished || contest.PickedSessionId is not null) return;
        AppLog.Info($"겨루기 모두 끝남 {contest.Id} " + string.Join(",", contest.Contestants.Select(c => $"{c.Kind}:{c.State}")));
        SetStatus(Loc.F("contest.allDone", contest.Name));
        if (!IsLooking) _tray?.Notify(Loc.T("contest.title"), Loc.F("contest.allDone", contest.Name), null);
    }

    private void UpdateContestStatus()
    {
        var c = _contest;
        ContestStatus.Visibility = c is not null && c.PickedSessionId is null ? Visibility.Visible : Visibility.Collapsed;
        if (c is not null) ContestStatus.Content = Loc.F("contest.status", c.FinishedCount, c.Contestants.Count);
    }

    private void ShowDiffFor(Session session)
    {
        if (OwnedWindows.OfType<DiffDialog>().FirstOrDefault(d => string.Equals(d.Tag as string, session.WorkingDirectory, StringComparison.OrdinalIgnoreCase)) is { } open)
        {
            open.Activate();
            return;
        }
        try
        {
            new DiffDialog(session.WorkingDirectory, session.Title, session) { Owner = this, Tag = session.WorkingDirectory }.Show();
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
        AppLog.Info($"겨루기 교차 리뷰 {contest.Id} 시작 {started} 건너뜀 {skipped.Count}");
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
        try
        {
            Clipboard.SetText(command);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // 다른 프로그램이 클립보드를 잡고 있으면 넣지 못한다. 명령은 창에 이미 보였다.
        }
        AppLog.Info($"겨루기 고름 {contest.Id} {picked.Kind} 닫음 {others.Count}");
        SetStatus(Loc.F("contest.pickedStatus", AgentRouter.DisplayName(picked.Kind)));
        UpdateContestStatus();
        _board?.Refresh();
        if (Find(picked.SessionId) is { } winner) GoTo(winner);
    }
}
