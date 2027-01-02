using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>예약 실행: 정한 시각에 세션에 지시를 넣는다. 앱이 켜져 있을 때만 돈다.</summary>
public partial class MainWindow
{
    private Scheduler? _scheduler;
    private System.Windows.Threading.DispatcherTimer? _scheduleTimer;
    private readonly DateTime _openedAt = DateTime.Now;

    private void WireSchedules()
    {
        _scheduler = new Scheduler(() => App.Settings.Schedules, DeliverScheduledAsync);
        _scheduler.Changed += OnScheduleChanged;
        _scheduleTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _scheduleTimer.Tick += async (_, _) =>
        {
            if (App.Settings.Schedules.Count > 0) await _scheduler.TickAsync(DateTime.Now);
        };
        _scheduleTimer.Start();
    }

    private async Task<ScheduleOutcome> DeliverScheduledAsync(ScheduledRun run)
    {
        if (Find(run.SessionId) is not { } session) return ScheduleOutcome.Missing;
        if (UsageLimitNote(session) is not null) return ScheduleOutcome.Limited;
        var text = Loc.F("schedule.head", run.Name) + "\n\n" + SessionRelay.Clean(run.Instruction);
        if (session.IsRunning)
        {
            if (_relay?.CanReceive(session) != true) return ScheduleOutcome.Busy;
            return await session.PasteAndSubmitAsync(text, TimeSpan.FromMilliseconds(400)) ? ScheduleOutcome.Sent : ScheduleOutcome.Busy;
        }
        // 켜는 중이면 기다린다. 앱을 막 켰을 때도 기다린다: 보이는 칸의 세션은 곧 저절로 뜬다.
        if (session.Status == SessionStatus.Starting || DateTime.Now - _openedAt < TimeSpan.FromMinutes(1)) return ScheduleOutcome.Busy;
        if (!run.StartIfStopped) return ScheduleOutcome.Stopped;
        // CLI 가 입력을 받을 준비가 됐는지 재지 않아도 되게, 첫 입력으로 넘겨서 띄운다(대화는 이어진다).
        session.Record.InitialPrompt = text;
        _autoStarted.Add(session.Id);
        if (await StartSessionAsync(session)) return ScheduleOutcome.Sent;
        // 뜨지 못했으면 남은 첫 입력을 거둔다. 나중에 사람이 켤 때 들어가면 안 된다.
        session.Record.TakeInitialPrompt();
        return ScheduleOutcome.StartFailed;
    }

    private void OnScheduleChanged(ScheduledRun run, ScheduleOutcome? outcome)
    {
        SaveSettings();
        if (outcome is not { } o) return;
        AppLog.Info($"예약 실행 {run.Id} {o} → {run.SessionId}");
        var text = Loc.F("schedule.result", run.Name, Scheduler.OutcomeText(o.ToString()));
        SetStatus(text);
        // 넣은 것은 그 세션의 턴 끝 알림이 따로 온다. 못 넣은 것만 알린다.
        if (o != ScheduleOutcome.Sent && !IsLooking) _tray?.Notify(Loc.T("schedule.title"), text, Find(run.SessionId) is null ? null : run.SessionId);
    }

    private void OpenSchedules()
    {
        if (_manager is null) return;
        new ScheduleDialog(App.Settings.Schedules, _manager.Sessions.ToList(), Selected?.Id, () => SaveSettings()) { Owner = this }.ShowDialog();
    }
}
