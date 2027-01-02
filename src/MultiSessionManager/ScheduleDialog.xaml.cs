using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>예약 실행을 만들고 고치고 지운다. 바꾸면 바로 저장한다.</summary>
public partial class ScheduleDialog : Window
{
    private static readonly DayOfWeek[] Week =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    private readonly List<ScheduledRun> _saved;
    private readonly IReadOnlyList<Session> _sessions;
    private readonly string? _selectedSession;
    private readonly Action _save;
    private readonly List<CheckBox> _days = [];
    private static CultureInfo Culture => CultureInfo.GetCultureInfo(Loc.Language == "en" ? "en-US" : "ko-KR");

    public ScheduleDialog(List<ScheduledRun> saved, IReadOnlyList<Session> sessions, string? selectedSession, Action save)
    {
        _saved = saved;
        _sessions = sessions;
        _selectedSession = selectedSession;
        _save = save;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        foreach (var day in Week)
        {
            var box = new CheckBox
            {
                Content = Culture.DateTimeFormat.GetAbbreviatedDayName(day), Tag = day, Margin = new Thickness(0, 0, 10, 0),
                Foreground = (Brush)FindResource("TextBrush"),
            };
            box.Click += OnWhenChanged;
            _days.Add(box);
            DayBoxes.Children.Add(box);
        }
        Fill(saved.Count > 0 ? 1 : 0);
    }

    private ScheduledRun? Current => SavedBox.SelectedIndex > 0 ? _saved[SavedBox.SelectedIndex - 1] : null;

    private void Fill(int select)
    {
        SavedBox.Items.Clear();
        SavedBox.Items.Add(Loc.T("schedule.new"));
        foreach (var r in _saved) SavedBox.Items.Add(r.Name + (r.Enabled ? "" : " " + Loc.T("schedule.offMark")));
        SavedBox.SelectedIndex = Math.Clamp(select, 0, _saved.Count);
    }

    private void OnSavedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedBox.SelectedIndex < 0) return;
        DeleteButton.IsEnabled = Current is not null;
        var run = Current ?? new ScheduledRun { SessionId = _selectedSession ?? "" };
        NameBox.Text = run.Name;
        TimeBox.Text = run.At;
        InstructionBox.Text = run.Instruction;
        StartBox.IsChecked = run.StartIfStopped;
        EnabledBox.IsChecked = run.Enabled;
        foreach (var box in _days) box.IsChecked = run.Days.Contains((DayOfWeek)box.Tag);
        SessionBox.Items.Clear();
        foreach (var s in _sessions) SessionBox.Items.Add(new ComboBoxItem { Content = $"{s.Title} · {s.AgentLabel}", Tag = s.Id });
        var index = _sessions.ToList().FindIndex(s => s.Id == run.SessionId);
        if (index < 0 && Current is not null)
        {
            SessionBox.Items.Add(new ComboBoxItem { Content = Loc.T("chain.missingSession"), Tag = "" });
            index = SessionBox.Items.Count - 1;
        }
        SessionBox.SelectedIndex = index;
        Info(run.LastAt is { } at ? Loc.F("schedule.last", at.ToString("g", Culture), Scheduler.OutcomeText(run.LastResult)) : "", false);
        ShowWhen();
    }

    private void OnWhenChanged(object sender, RoutedEventArgs e) => ShowWhen();

    private ScheduledRun Draft() => new()
    {
        At = TimeBox.Text.Trim(), Days = _days.Where(b => b.IsChecked == true).Select(b => (DayOfWeek)b.Tag).ToList(),
    };

    private void ShowWhen()
    {
        if (WhenText is null || EnabledBox is null) return;
        var draft = Draft();
        WhenText.Text = draft.NextAfter(DateTime.Now) is not { } next ? Loc.T("schedule.badTime")
            : EnabledBox.IsChecked != true ? Loc.T("schedule.isOff")
            : Loc.F(draft.Once ? "schedule.nextOnce" : "schedule.nextRepeat", next.ToString(Loc.Language == "en" ? "ddd, MMM d, HH:mm" : "M월 d일(ddd) HH:mm", Culture));
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var current = Current;
        var run = Draft();
        run.Name = NameBox.Text;
        run.SessionId = (SessionBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        run.Instruction = InstructionBox.Text;
        run.StartIfStopped = StartBox.IsChecked == true;
        run.Enabled = EnabledBox.IsChecked == true;
        if (ScheduledRun.ParseTime(run.At) is null) { Info(Loc.T("schedule.badTime"), true); return; }
        if (!run.Normalize()) { Info(Loc.T("schedule.need"), true); return; }
        if (current is null && _saved.Count >= ScheduledRun.MaxCount) { Info(Loc.F("schedule.tooMany", ScheduledRun.MaxCount), true); return; }
        if (run.Name.Length == 0)
        {
            var first = run.Instruction.Split('\n')[0].Trim();
            run.Name = first.Length > 40 ? first[..40] + "…" : first;
        }
        // 고친 예약은 지금부터 다시 센다. 지난 시각으로 바꿔도 곧바로 돌지 않는다.
        if (current is not null)
        {
            run.Id = current.Id;
            (run.LastAt, run.LastResult) = (current.LastAt, current.LastResult);
            _saved[_saved.IndexOf(current)] = run;
        }
        else _saved.Add(run);
        _save();
        Fill(_saved.IndexOf(run) + 1);
        Info(Loc.T("schedule.savedNow"), false);
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (Current is not { } run) return;
        _saved.Remove(run);
        _save();
        Fill(0);
    }

    private void Info(string text, bool error)
    {
        InfoText.Text = text;
        InfoText.Foreground = (Brush)FindResource(error ? "FailedBrush" : "SubtleTextBrush");
    }
}
