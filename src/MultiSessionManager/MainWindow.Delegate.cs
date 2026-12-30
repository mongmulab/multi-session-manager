using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>다른 에이전트에게 리뷰 맡기기: 세션 메뉴 · 결과 창 · 상태줄 · 알림.</summary>
public partial class MainWindow
{
    private bool DelegateEnabled => _delegator is not null && DelegatePolicy.Parse(App.Settings.Delegate.Mode) != DelegateMode.Off;

    private void UpdateDelegateMenu(ContextMenu menu, bool inRepo)
    {
        var session = Selected;
        var show = DelegateEnabled && session is not null && inRepo;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "delegate":
                    item.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    item.IsEnabled = show && session!.IsRunning && !_delegator!.IsRunning(session) && _delegator.Runner.Available;
                    item.Header = _delegator?.Runner.Available == false ? Loc.T("delegate.menuNoRunner") : Loc.T("delegate.menu");
                    break;
                case "delegateResult":
                    item.Visibility = show && _delegator!.Latest(session!) is not null ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "delegateCancel":
                    item.Visibility = show && (_delegator!.IsRunning(session!) || _delegator.IsAuto(session!)) ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "delegateMode":
                    item.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    if (session is null) break;
                    var current = session.Record.DelegateMode ?? "";
                    foreach (var sub in item.Items.OfType<MenuItem>())
                        sub.IsChecked = string.Equals(sub.Tag as string, current, StringComparison.Ordinal);
                    break;
            }
        }
    }

    private void OnDelegate(object? sender, RoutedEventArgs? e)
    {
        if (Selected is { } session) _ = DelegateAsync(session);
    }

    /// <summary>수동 맡기기: 변경분을 모으고, 확인 창에서 허락받은 뒤 시작한다.</summary>
    private async Task DelegateAsync(Session session)
    {
        if (_delegator is null || _delegator.IsRunning(session)) return;
        SetStatus(Loc.T("delegate.preparing"));
        var prep = await _delegator.PrepareAsync(session);
        if (prep.Error is not null)
        {
            SetStatus(prep.Error == "not-git" ? Loc.T("worktree.notRepo") : Loc.F("delegate.prepareFailed", prep.Error));
            return;
        }
        if (!prep.HasChanges)
        {
            SetStatus(Loc.T("delegate.noChanges"));
            return;
        }
        var options = App.Settings.Delegate;
        var dialog = new DelegateDialog(session.Title, _delegator.Runner.DisplayName, prep, options.ExtraInstructions) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.AllowedNow) prep = AllowRepo(prep);
        // 메뉴에서 직접 맡긴 것은 수준과 상관없이 수동 작업이다(결과는 사용자가 돌려보낸다).
        if (!_delegator.Start(session, prep, DelegateMode.Manual, dialog.ExtraInstructions)) return;
        var skipped = Delegation.Reviewers.Kinds(options.Reviewer).Except(Delegation.Reviewers.Kinds(_delegator.ReviewerFilter(options.Reviewer)))
            .Select(k => UsageLimitFor(k) is { } l ? Usage.UsageGuard.Note(l, DateTimeOffset.Now) : k).ToList();
        SetStatus(Loc.F("delegate.started", _delegator.Runner.DisplayName, session.Title)
            + (skipped.Count == 0 ? "" : " · " + Loc.F("usage.limit.reviewSkipped", string.Join(", ", skipped))));
    }

    /// <summary>외부 전송 허락을 설정에 넣는다. 수동 맡기기와 에이전트 요청이 같이 쓴다.</summary>
    private Preparation AllowRepo(Preparation prep)
    {
        if (prep.RepoKey is not { } key) return prep;
        var repo = new DelegateRepo { Path = key, MaxMode = "auto" };
        App.Settings.Delegate.Repos.Add(repo);
        SaveSettings();
        AppLog.Info($"외부 전송 허락 {key}");
        return prep with { Allowed = repo };
    }

    // ── 세션 안의 에이전트가 MCP 도구로 맡기기 ──

    /// <summary>Hook 수신기가 부른다(수신 스레드). UI 스레드로 넘겨 처리하고 답 JSON 을 돌려준다.</summary>
    private Task<string> OnAgentDelegateRequest(string sessionId, string body) =>
        Dispatcher.InvokeAsync(() => HandleAgentDelegateAsync(sessionId, body)).Task.Unwrap();

    private async Task<string> HandleAgentDelegateAsync(string sessionId, string body)
    {
        if (Find(sessionId) is not { } from) return Delegator.AgentAnswer(Loc.T("agent.noSession"), true);
        if (Delegator.ParseAgentRequest(body) is not var (tool, arguments)) return Delegator.AgentAnswer("Bad request", true);
        if (TaskBoard.Handles(tool))
        {
            if (_taskBoard is null || !App.Settings.Delegate.SessionTool) return Delegator.AgentAnswer(Loc.T("relay.off"), true);
            var (answer, failed) = await _taskBoard.HandleAsync(from, tool, arguments, ConfirmRelayAsync);
            AppLog.Info($"작업판 요청 {from.Id} {tool} {(failed ? "거절" : "처리")} {answer.Length}자");
            return Delegator.AgentAnswer(answer, failed);
        }
        if (SessionRelay.Handles(tool))
        {
            if (_relay is null) return Delegator.AgentAnswer(Loc.T("relay.off"), true);
            var (answer, failed) = await _relay.HandleAsync(from, tool, arguments, ConfirmRelayAsync);
            AppLog.Info($"세션 넘기기 요청 {from.Id} {tool} {(failed ? "거절" : "처리")} {answer.Length}자");
            return Delegator.AgentAnswer(answer, failed);
        }
        if (_delegator is null) return Delegator.AgentAnswer(Loc.T("agent.noSession"), true);
        var session = from;
        var (text, isError) = await _delegator.HandleAgentAsync(session, tool, arguments, ConfirmAgentAsync);
        AppLog.Info($"에이전트 맡기기 요청 {session.Id} {tool} {(isError ? "거절" : "처리")} {text.Length}자");
        if (tool == Delegation.DelegateMcpServer.RequestTool && !isError) SetStatus(Loc.F("agent.statusStarted", session.Title, _delegator.Runner.DisplayName));
        return Delegator.AgentAnswer(text, isError);
    }

    // 에이전트의 요청을 사람이 확인한다. 트레이에 숨어 있으면 창을 다시 띄운다(확인 창이 안 보이면 요청이 멈춘 채로 남는다).
    private async Task<string?> ConfirmAgentAsync(Session session, Preparation prep, string extra)
    {
        if (_delegator is null) return null;
        if (!IsLooking) _tray?.Notify(session.Title, Loc.T("agent.notifyAsk"), session.Id);
        if (!IsVisible || WindowState == WindowState.Minimized) ShowFromTray();
        await System.Windows.Threading.Dispatcher.Yield();
        var dialog = new DelegateDialog(session.Title, _delegator.Runner.DisplayName, prep, extra, byAgent: true) { Owner = this };
        if (dialog.ShowDialog() != true) return null;
        if (dialog.AllowedNow) AllowRepo(prep);
        return dialog.ExtraInstructions;
    }

    // 다른 세션에 넣기 전에 사람이 확인한다. 받는 세션에 무엇이 들어갈지 그대로 보여 준다.
    private async Task<bool> ConfirmRelayAsync(Session from, Session to, string message)
    {
        if (!IsLooking) _tray?.Notify(from.Title, Loc.F("relay.notifyAsk", to.Title), from.Id);
        if (!IsVisible || WindowState == WindowState.Minimized) ShowFromTray();
        await System.Windows.Threading.Dispatcher.Yield();
        var shown = message.Length > 1500 ? message[..1500] + "\n…" : message;
        return ConfirmDialog.Ask(this, Loc.T("relay.confirmTitle"), Loc.F("relay.confirmHeading", from.Title, from.AgentLabel, to.Title, to.AgentLabel),
            shown, Loc.T("relay.confirmOk"));
    }

    // ── 작업 사슬 ──

    private void OpenChains()
    {
        if (_chains is null || _manager is null) return;
        var dialog = new ChainDialog(App.Settings.Chains, _manager.Sessions.ToList(), _chains.IsRunning) { Owner = this };
        var started = dialog.ShowDialog() == true;
        if (dialog.SavedChanged) SaveSettings();
        if (!started || dialog.ToStart is not { } preset) return;
        if (_chains.Start(preset) is { } run)
        {
            AppLog.Info($"작업 사슬 시작 {run.Id} 단계 {run.Preset.Steps.Count}");
            UpdateChainStatus();
        }
    }

    private void OnChainStop(object sender, RoutedEventArgs e) => _chains?.Stop();

    private void OnChainStep(ChainRun run, int index, Session session)
    {
        SetStatus(Loc.F("chain.step", run.Preset.Name, index + 1, run.Preset.Steps.Count, session.Title));
        UpdateChainStatus();
    }

    private void OnChainFinished(ChainRun run)
    {
        var text = ChainRunner.EndText(run);
        SetStatus(text);
        UpdateChainStatus();
        if (run.End != ChainEnd.UserStopped && !IsLooking) _tray?.Notify(Loc.T("chain.title"), text, null);
    }

    private void UpdateChainStatus()
    {
        var run = _chains?.Current;
        ChainStatus.Visibility = run?.Running == true ? Visibility.Visible : Visibility.Collapsed;
        if (run is { Running: true }) ChainStatus.Content = Loc.F("chain.status", run.Current + 1, run.Preset.Steps.Count);
    }

    // ── 작업판 · 나눠 맡기기 ──

    private BoardWindow? _boardWindow;

    private void OpenBoard()
    {
        if (_taskBoard is null || _manager is null) return;
        if (_boardWindow is { IsLoaded: true })
        {
            _boardWindow.Activate();
            return;
        }
        var manager = _manager;
        _boardWindow = new BoardWindow(_taskBoard, () => manager.Sessions.ToList(), SplitAsync, () => App.Settings.Delegate.SessionTool,
            () => App.Settings.Delegate.SessionTool && App.Settings.Delegate.BoardWorktrees) { Owner = this };
        _boardWindow.GoTo += BoardGoTo;
        _boardWindow.Diff += BoardDiff;
        _boardWindow.Merge += BoardCopyMerge;
        _boardWindow.MergeAll += () => _ = BoardMergeAllAsync();
        _boardWindow.Report += BoardReportNow;
        _boardWindow.Templates = () => App.Settings.Delegate.BoardTemplates;
        _boardWindow.SaveTemplate = template =>
        {
            var list = App.Settings.Delegate.BoardTemplates;
            list.RemoveAll(t => t.Name == template.Name);
            list.Add(template);
            App.Settings.Delegate.BoardTemplates = Delegation.BoardTemplate.Normalize(list);
            SaveSettings();
            AppLog.Info($"작업판 묶음 저장 '{template.Name}' 일 {template.Tasks.Count}개");
        };
        _boardWindow.DeleteTemplate = name =>
        {
            App.Settings.Delegate.BoardTemplates.RemoveAll(t => t.Name == name);
            SaveSettings();
            AppLog.Info($"작업판 묶음 지움 '{name}'");
        };
        _boardWindow.Clean += t => _ = BoardRemoveWorktreeAsync(t);
        _boardWindow.LoadVerify = async s =>
        {
            var root = await Task.Run(() => BoardRepoRoot(s.WorkingDirectory));
            return (root, root is null ? null : App.Settings.Delegate.VerifyCommandFor(root));
        };
        _boardWindow.SaveVerify = (root, command) =>
        {
            App.Settings.Delegate.SetVerifyCommand(root, command);
            SaveSettings();
            AppLog.Info($"작업판 검증 명령 {(command.Length == 0 ? "지움" : "저장")} {root}");
        };
        _boardWindow.Closed += (_, _) => _boardWindow = null;
        _boardWindow.Show();
    }

    private void OnBoardStatus(object sender, RoutedEventArgs e) => OpenBoard();

    private void UpdateBoardStatus()
    {
        var open = _taskBoard?.Open ?? 0;
        BoardStatus.Visibility = open > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (open > 0) BoardStatus.Content = Loc.F("board.status", open);
    }

    /// <summary>
    /// 나눠 맡기기: 고른 세션에 목표와 할 방법(작업판에 나눠 올리고 · 다른 세션에 맡기고 · 모아 정리)을 넣는다.
    /// 세션이 새로 뜬 것이어야 작업판 도구가 붙어 있다(설정을 켠 뒤 띄운 세션).
    /// </summary>
    private async Task<string?> SplitAsync(Session planner, string goal, bool worktrees)
    {
        if (!App.Settings.Delegate.SessionTool) return Loc.T("board.toolsOff");
        if (!planner.IsRunning) return Loc.F("relay.notRunning", planner.Title);
        if (!Delegator.CanReturn(planner) || _delegator?.IsAuto(planner) == true) return Loc.F("board.plannerBusy", planner.Title);
        // 작업 트리를 쓰면 새 세션을 만들어 맡기므로 다른 세션이 없어도 된다.
        var others = (_manager?.Sessions ?? []).Count(s => s.Id != planner.Id && s.IsRunning);
        if (others == 0 && !worktrees) return Loc.T("board.noOthers");
        var text = Loc.F("board.splitPrompt", SessionRelay.Clean(goal));
        if (worktrees) text += "\n" + Loc.F("board.splitWorktreeLine", DelegateOptions.BoardMaxWorktrees, string.Join(" · ", _router.Kinds));
        if (!await planner.PasteAndSubmitAsync(text, TimeSpan.FromMilliseconds(400))) return Loc.F("board.plannerBusy", planner.Title);
        AppLog.Info($"나눠 맡기기 시작 {planner.Id} {goal.Length}자");
        SetStatus(Loc.F("board.splitStarted", planner.Title));
        return null;
    }

    private void OnDelegateResult(object? sender, RoutedEventArgs? e)
    {
        if (Selected is { } session && _delegator?.Latest(session) is { } job) _ = ShowReviewResultAsync(session, job, fromAuto: false);
    }

    private void OnDelegateBadgeClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Session session }) return;
        SessionList.SelectedItem = session;
        if (_delegator?.Latest(session) is { } job && !_delegator.IsRunning(session)) _ = ShowReviewResultAsync(session, job, fromAuto: false);
        e.Handled = true;
    }

    private void OnDelegateCancel(object? sender, RoutedEventArgs? e)
    {
        if (Selected is { } session) _delegator?.Cancel(session);
    }

    private void OnDelegateMode(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } session || sender is not MenuItem { Tag: string tag }) return;
        var value = tag.Length == 0 ? null : tag;
        if (value == "auto")
        {
            var o = App.Settings.Delegate;
            if (!ConfirmDialog.Ask(this, Loc.T("delegate.autoTitle"), Loc.F("delegate.autoHeading", session.Title),
                    Loc.F("delegate.autoBody", o.AutoMaxRounds, o.AutoTimeLimitMinutes), Loc.T("delegate.autoOk")))
                return;
        }
        if (value != "auto" && _delegator?.IsAuto(session) == true) _delegator.StopAuto(session, StopReason.UserStopped);
        session.Record.DelegateMode = value;
        _manager!.Save();
        var effective = _delegator?.ModeFor(session, DelegatePolicy.FindRepo(App.Settings.Delegate.Repos, session.RepoRoot is { } r ? Git.GitDiff.MainRepository(r) : null)?.Path);
        SetStatus(Loc.F("delegate.modeSet", session.Title, Delegator.ModeLabel(value))
                  + (effective is { } eff && value is not null && eff < DelegatePolicy.Parse(value) ? " " + Loc.F("delegate.modeCapped", Delegator.ModeLabel(DelegatePolicy.Name(eff))) : ""));
        _delegator?.UpdateBadge(session);
    }

    private void OnDelegateStopAll(object sender, RoutedEventArgs e)
    {
        if (_delegator is null || _manager is null) return;
        _delegator.StopAll(_manager.Sessions.ToList());
        _manager.Save();
        SetStatus(Loc.T("delegate.stoppedAll"));
    }

    private void UpdateDelegateStatus()
    {
        if (_delegator is null) return;
        var running = _delegator.RunningCount;
        var auto = _delegator.AutoCount;
        DelegateStatus.Visibility = running + auto > 0 ? Visibility.Visible : Visibility.Collapsed;
        DelegateStatus.Content = Loc.F("delegate.status", running, auto);
        // 비교 실행 판도 참가자마다 리뷰 표시를 보인다. 리뷰가 끝날 때 다시 그리지 않으면 "리뷰 중" 이 남는다.
        _board?.Refresh();
    }

    private void OnDelegateFinished(Session session, DelegationJob job)
    {
        if (job.Mode == DelegateMode.Auto && job.Result is not null) return; // 자동 반복 중에는 멈출 때만 알린다.
        if (job.ByAgent)
        {
            // 에이전트가 맡긴 것은 에이전트가 review_result 로 가져간다. 창을 열거나 알리지 않고 상태줄에만 적는다.
            SetStatus($"{session.Title}: " + (job.Result is { } done
                ? Loc.F("delegate.notifyDone", job.RunnerName, done.Findings.Count, DelegatePolicy.AtLeast(done.Findings, DelegatePolicy.ParseSeverity(App.Settings.Delegate.MinSeverity)).Count)
                : Loc.F("delegate.notifyFailed", job.RunnerName, job.Error ?? "")));
            return;
        }
        var min = DelegatePolicy.ParseSeverity(App.Settings.Delegate.MinSeverity);
        var body = job.Result is { } r
            ? Loc.F("delegate.notifyDone", job.RunnerName, r.Findings.Count, DelegatePolicy.AtLeast(r.Findings, min).Count)
            : Loc.F("delegate.notifyFailed", job.RunnerName, job.Error ?? "");
        SetStatus($"{session.Title}: {body}");
        if (!IsLooking)
        {
            _tray?.Notify(session.Title, body, session.Id);
            session.NeedsAttention = true;
            return;
        }
        // 직접 맡긴 리뷰는 보고 있으면 결과 창을 바로 연다.
        if (job.Mode == DelegateMode.Manual && Layout.FocusedSessionId == session.Id && !OwnedWindows.OfType<Window>().Any(w => w.IsActive && w is not ReviewResultDialog))
            _ = ShowReviewResultAsync(session, job, fromAuto: false);
    }

    private void OnAutoStopped(Session session, StopReason reason)
    {
        var text = Loc.F("delegate.autoStopped", Delegator.ReasonText(reason));
        SetStatus($"{session.Title}: {text}");
        if (reason == StopReason.UserStopped) return;
        if (!IsLooking) _tray?.Notify(session.Title, text, session.Id);
        else if (reason is not StopReason.NoFindings) session.NeedsAttention = !IsWatching(session);
    }

    private async Task ShowReviewResultAsync(Session session, DelegationJob job, bool fromAuto)
    {
        if (_delegator is null) return;
        if (OwnedWindows.OfType<ReviewResultDialog>().Any()) return;
        if (fromAuto && !IsLooking)
        {
            // 보고 있지 않으면 창을 띄우지 않고 알린다. 사용자가 목록의 표시를 눌러 연다.
            _tray?.Notify(session.Title, Loc.T("delegate.notifyConfirm"), session.Id);
            _delegator.StopAuto(session, StopReason.NeedsConfirm);
            return;
        }
        var options = App.Settings.Delegate;
        var dialog = new ReviewResultDialog(session.Title, job, DelegatePolicy.ParseSeverity(options.MinSeverity), options.MaxReturnChars,
            () => Delegator.CanReturn(session)) { Owner = this };
        dialog.ShowDialog();
        switch (dialog.Chosen)
        {
            case ReviewResultDialog.Choice.Return:
                if (await _delegator.ReturnAsync(session, job, dialog.Picked, dialog.ReturnText))
                {
                    SetStatus(Loc.F("delegate.returned", session.Title));
                    GoTo(session);
                }
                else
                {
                    SetStatus(Loc.T("review.cannotReturn"));
                    if (fromAuto) _delegator.StopAuto(session, StopReason.NeedsConfirm);
                }
                break;
            case ReviewResultDialog.Choice.Discard:
                _delegator.Discard(session, job);
                if (fromAuto) _delegator.StopAuto(session, StopReason.UserStopped);
                break;
            default:
                if (fromAuto) _delegator.StopAuto(session, StopReason.NeedsConfirm);
                break;
        }
    }
}
