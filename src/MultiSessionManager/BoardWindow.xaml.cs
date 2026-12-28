using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>
/// 작업판 창. 에이전트들이 올리고 맡긴 일을 보고, 끝난 것을 지우고, 한 세션에 목표를 주어 나눠 맡기게 한다.
/// 모달이 아니라 띄워 둔 채 터미널을 쓴다. 판이 바뀌면 저절로 다시 그린다.
/// </summary>
public partial class BoardWindow : Window
{
    private readonly TaskBoard _board;
    private readonly Func<IReadOnlyList<Session>> _sessions;
    private readonly Func<Session, string, bool, Task<string?>> _split;
    private readonly Func<bool> _toolsOn;
    private readonly Func<bool> _worktreesOn;

    public event Action<BoardTask>? GoTo;
    public event Action<BoardTask>? Diff;
    public event Action<BoardTask>? Merge;
    public event Action<BoardTask>? Clean;

    /// <param name="split">고른 세션에 목표를 넣는다. 실패하면 그 까닭.</param>
    /// <param name="toolsOn">세션끼리 일 넘기기(작업판 도구 포함)가 켜져 있는지.</param>
    /// <param name="worktreesOn">설정에서 작업판이 일마다 작업 트리 · 새 세션을 만들 수 있게 켰는지.</param>
    public BoardWindow(TaskBoard board, Func<IReadOnlyList<Session>> sessions, Func<Session, string, bool, Task<string?>> split, Func<bool> toolsOn, Func<bool> worktreesOn)
    {
        InitializeComponent();
        _board = board;
        _sessions = sessions;
        _split = split;
        _toolsOn = toolsOn;
        _worktreesOn = worktreesOn;
        WorktreeBox.IsChecked = worktreesOn();
        board.Changed += OnChanged;
        Closed += (_, _) => board.Changed -= OnChanged;
        TaskList.SelectionChanged += (_, _) => UpdateButtons();
        Activated += (_, _) => FillPlanners();
        Render();
        FillPlanners();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Render);

    private void FillPlanners()
    {
        var selected = (PlannerBox.SelectedItem as ComboBoxItem)?.Tag as string;
        PlannerBox.Items.Clear();
        foreach (var s in _sessions().Where(s => s.IsRunning))
        {
            var item = new ComboBoxItem { Content = $"{s.Title} · {s.AgentLabel}", Tag = s.Id };
            PlannerBox.Items.Add(item);
            if (s.Id == selected) PlannerBox.SelectedItem = item;
        }
        if (PlannerBox.SelectedIndex < 0 && PlannerBox.Items.Count > 0) PlannerBox.SelectedIndex = 0;
        if (!_toolsOn()) ShowError(Loc.T("board.toolsOff"));
        WorktreeBox.IsEnabled = _worktreesOn();
        WorktreeBox.ToolTip = _worktreesOn() ? Loc.F("board.splitWorktreesTip", DelegateOptions.BoardMaxWorktrees) : Loc.T("board.worktreeOff");
        if (!_worktreesOn()) WorktreeBox.IsChecked = false;
    }

    private BoardTask? SelectedTask => (TaskList.SelectedItem as ListBoxItem)?.Tag is string id ? _board.Get(id) : null;

    private void UpdateButtons()
    {
        var t = SelectedTask;
        var open = t?.AssigneeId is { } sid && _sessions().Any(s => s.Id == sid);
        RemoveButton.IsEnabled = t is not null;
        GoToButton.IsEnabled = open;
        DiffButton.IsEnabled = open && t!.HasWorktree;
        MergeButton.IsEnabled = t is { HasWorktree: true };
        CleanButton.IsEnabled = t is { HasWorktree: true };
    }

    private void OnGoTo(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) GoTo?.Invoke(t); }

    private void OnDiff(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) Diff?.Invoke(t); }

    private void OnMerge(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) Merge?.Invoke(t); }

    private void OnClean(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) Clean?.Invoke(t); }

    private void Render()
    {
        var selected = (TaskList.SelectedItem as ListBoxItem)?.Tag as string;
        TaskList.Items.Clear();
        CountText.Text = _board.Tasks.Count == 0 ? Loc.T("board.emptyUi") : Loc.F("board.count", _board.Tasks.Count, _board.Open);
        foreach (var t in _board.Tasks)
        {
            var head = new TextBlock { TextWrapping = TextWrapping.Wrap };
            head.Inlines.Add(new System.Windows.Documents.Run(TaskBoard.StatusText(t.Status)) { Foreground = StatusBrush(t.Status), FontWeight = FontWeights.SemiBold });
            head.Inlines.Add(new System.Windows.Documents.Run($"  {t.Title}"));
            var meta = $"{t.Id} · {Loc.F("board.by", t.CreatedBy)}" + (t.AssigneeTitle is null ? "" : " · " + Loc.F("board.assignee", t.AssigneeTitle))
                + (t.Branch is null ? "" : " · " + (t.WorktreeRemoved ? Loc.F("board.worktreeGone", t.Branch) : t.Branch));
            var panel = new StackPanel { Margin = new Thickness(2, 4, 2, 6) };
            panel.Children.Add(head);
            panel.Children.Add(new TextBlock { Text = meta, FontSize = 11, Foreground = (Brush)FindResource("SubtleTextBrush") });
            var line = t.Result ?? t.Detail;
            if (line.Length > 0)
                panel.Children.Add(new TextBlock
                {
                    Text = OneLine(line, 200), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
                    Foreground = (Brush)FindResource(t.Result is null ? "SubtleTextBrush" : "TextBrush"),
                });
            var tip = t.Title + (t.Detail.Length > 0 ? "\n\n" + t.Detail : "") + (t.Result is null ? "" : "\n\n" + Loc.T("board.result") + "\n" + t.Result);
            var item = new ListBoxItem { Content = panel, Tag = t.Id, ToolTip = Trim(tip, 3000) };
            TaskList.Items.Add(item);
            if (t.Id == selected) TaskList.SelectedItem = item;
        }
        UpdateButtons();
    }

    private static Brush StatusBrush(BoardStatus s) => new SolidColorBrush(s switch
    {
        BoardStatus.Doing => Color.FromRgb(0x4F, 0xA3, 0xF7),
        BoardStatus.Done => Color.FromRgb(0x6C, 0xC6, 0x6C),
        BoardStatus.Blocked => Color.FromRgb(0xF4, 0x87, 0x71),
        _ => Color.FromRgb(0xC8, 0xC8, 0xC8),
    });

    private static string OneLine(string s, int max) => Trim(s.Replace("\r", "").Replace('\n', ' '), max);

    private static string Trim(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    private void OnClearDone(object sender, RoutedEventArgs e) => _board.ClearFinished();

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if ((TaskList.SelectedItem as ListBoxItem)?.Tag is string id) _board.Remove(id);
    }

    private void OnClearAll(object sender, RoutedEventArgs e)
    {
        if (_board.Tasks.Count == 0) return;
        if (ConfirmDialog.Ask(this, Loc.T("board.clearAllTitle"), Loc.F("board.clearAllHeading", _board.Tasks.Count), Loc.T("board.clearAllBody"), Loc.T("board.clearAllOk")))
            _board.Clear();
    }

    private async void OnSplit(object sender, RoutedEventArgs e)
    {
        SplitError.Visibility = Visibility.Collapsed;
        if (!_toolsOn()) { ShowError(Loc.T("board.toolsOff")); return; }
        if ((PlannerBox.SelectedItem as ComboBoxItem)?.Tag is not string id || _sessions().FirstOrDefault(s => s.Id == id) is not { } planner)
        {
            ShowError(Loc.T("board.needPlanner"));
            return;
        }
        var goal = GoalBox.Text.Trim();
        if (goal.Length == 0) { ShowError(Loc.T("board.needGoal")); return; }
        if (goal.Length > TaskBoard.MaxDetailChars) { ShowError(Loc.F("board.tooLong", TaskBoard.MaxDetailChars)); return; }
        SplitButton.IsEnabled = false;
        try
        {
            if (await _split(planner, goal, WorktreeBox.IsChecked == true && _worktreesOn()) is { } error) ShowError(error);
            else GoalBox.Clear();
        }
        finally
        {
            SplitButton.IsEnabled = true;
        }
    }

    private void ShowError(string text)
    {
        SplitError.Text = text;
        SplitError.Visibility = Visibility.Visible;
    }
}
