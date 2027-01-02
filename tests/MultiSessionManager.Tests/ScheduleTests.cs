using MultiSessionManager.Delegation;

namespace MultiSessionManager.Tests;

/// <summary>예약 실행: 다음 차례 세기, 늦은 차례, 바쁜 세션, 한 번만.</summary>
public sealed class ScheduleTests
{
    // 2027-01-04 는 월요일이다.
    private static DateTime Mon(int hour, int minute = 0) => new(2027, 1, 4, hour, minute, 0);

    private static ScheduledRun Run(string at, DateTime checkedUntil, params DayOfWeek[] days) =>
        new() { Name = "n", SessionId = "a", Instruction = "go", At = at, Days = [.. days], CheckedUntil = checkedUntil };

    [Fact]
    public void Next_time_follows_the_days_and_rolls_over()
    {
        Assert.Equal(Mon(9), Run("09:00", default).NextAfter(Mon(8)));
        Assert.Equal(Mon(9).AddDays(1), Run("9:00", default).NextAfter(Mon(9)));
        Assert.Equal(Mon(9).AddDays(7), Run("09:00", default, DayOfWeek.Monday).NextAfter(Mon(9)));
        Assert.Equal(Mon(9).AddDays(4), Run("09:00", default, DayOfWeek.Friday, DayOfWeek.Sunday).NextAfter(Mon(10)));
        Assert.Null(Run("25:00", default).NextAfter(Mon(8)));
        Assert.Null(Run("abc", default).NextAfter(Mon(8)));
    }

    [Fact]
    public async Task Repeating_run_fires_once_per_day_and_stays_on()
    {
        var run = Run("09:00", Mon(8), DayOfWeek.Monday, DayOfWeek.Tuesday);
        var sent = 0;
        var s = new Scheduler(() => [run], _ => { sent++; return Task.FromResult(ScheduleOutcome.Sent); });
        await s.TickAsync(Mon(8, 59));
        Assert.Equal(0, sent);
        await s.TickAsync(Mon(9));
        await s.TickAsync(Mon(9, 1));
        Assert.Equal(1, sent);
        Assert.True(run.Enabled);
        Assert.Equal("Sent", run.LastResult);
        await s.TickAsync(Mon(9).AddDays(1));
        Assert.Equal(2, sent);
    }

    [Fact]
    public async Task One_time_run_turns_itself_off()
    {
        var run = Run("09:00", Mon(8));
        var sent = 0;
        var s = new Scheduler(() => [run], _ => { sent++; return Task.FromResult(ScheduleOutcome.Sent); });
        await s.TickAsync(Mon(9));
        await s.TickAsync(Mon(9).AddDays(1));
        Assert.Equal(1, sent);
        Assert.False(run.Enabled);
    }

    [Fact]
    public async Task Busy_session_is_tried_again_until_the_grace_time_is_over()
    {
        var run = Run("09:00", Mon(8), DayOfWeek.Monday);
        var answer = ScheduleOutcome.Busy;
        var tries = 0;
        var results = new List<ScheduleOutcome?>();
        var s = new Scheduler(() => [run], _ => { tries++; return Task.FromResult(answer); });
        s.Changed += (_, o) => results.Add(o);
        await s.TickAsync(Mon(9));
        Assert.True(s.IsWaiting(run));
        await s.TickAsync(Mon(9, 10));
        Assert.Equal(2, tries);
        answer = ScheduleOutcome.Sent;
        await s.TickAsync(Mon(9, 20));
        Assert.Equal([null, ScheduleOutcome.Sent], results);
        Assert.False(s.IsWaiting(run));

        run.CheckedUntil = Mon(8);
        answer = ScheduleOutcome.Busy;
        await s.TickAsync(Mon(9));
        await s.TickAsync(Mon(9, 31));
        Assert.Equal("Missed", run.LastResult);
        Assert.Equal(4, tries);
    }

    [Fact]
    public async Task Runs_missed_while_the_app_was_off_are_skipped_not_piled_up()
    {
        var everyDay = Enum.GetValues<DayOfWeek>();
        var old = Run("09:00", Mon(8).AddDays(-5), everyDay);
        var recent = Run("09:00", Mon(8).AddDays(-5), everyDay);
        recent.Id = "s-recent";
        var sent = new List<string>();
        Task<ScheduleOutcome> Deliver(ScheduledRun r) { sent.Add(r.Id); return Task.FromResult(ScheduleOutcome.Sent); }
        await new Scheduler(() => [old], Deliver).TickAsync(Mon(15));
        Assert.Empty(sent);
        Assert.Equal("Missed", old.LastResult);
        await new Scheduler(() => [recent], Deliver).TickAsync(Mon(9, 20));
        Assert.Equal(["s-recent"], sent);
    }

    [Fact]
    public async Task Turned_off_or_removed_run_does_not_fire_while_waiting()
    {
        var run = Run("09:00", Mon(8), DayOfWeek.Monday);
        var tries = 0;
        var s = new Scheduler(() => [run], _ => { tries++; return Task.FromResult(ScheduleOutcome.Busy); });
        await s.TickAsync(Mon(9));
        run.Enabled = false;
        await s.TickAsync(Mon(9, 1));
        Assert.Equal(1, tries);
        Assert.False(s.IsWaiting(run));
    }

    [Fact]
    public void Settings_keep_schedules_and_drop_broken_ones()
    {
        var file = Path.Combine(Path.GetTempPath(), "msm-sched-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = new AppSettings();
            settings.Schedules.Add(Run("09:30", Mon(8), DayOfWeek.Monday));
            settings.Schedules.Add(new ScheduledRun { SessionId = "a", Instruction = " ", At = "09:00" });
            settings.Save(file);
            var back = Assert.Single(AppSettings.Load(file).Schedules);
            Assert.Equal(("09:30", DayOfWeek.Monday, Mon(8)), (back.At, back.Days[0], back.CheckedUntil));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Every_outcome_has_text()
    {
        foreach (var o in Enum.GetNames<ScheduleOutcome>()) Assert.DoesNotContain("schedule.", Scheduler.OutcomeText(o));
        Assert.Equal("", Scheduler.OutcomeText(null));
    }
}
