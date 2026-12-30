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
    public event Action? MergeAll;
    public event Action? Report;

    /// <summary>세션의 저장소(맨 위 폴더)와 그 저장소의 검증 명령. 저장소가 아니면 Root 가 null.</summary>
    public Func<Session, Task<(string? Root, string? Command)>>? LoadVerify { get; set; }

    /// <summary>저장해 둔 묶음들과, 묶음 저장(같은 이름이면 바꿈) · 지우기.</summary>
    public Func<IReadOnlyList<BoardTemplate>>? Templates { get; set; }
    public Action<BoardTemplate>? SaveTemplate { get; set; }
    public Action<string>? DeleteTemplate { get; set; }

    /// <summary>저장소의 검증 명령을 저장한다(빈 글이면 지운다).</summary>
    public Action<string, string>? SaveVerify { get; set; }

    private string? _verifyRoot;
    /// <summary>검증 칸이 지금 보여 주는 세션. 목록을 다시 채울 때 같은 세션이면 다시 읽지 않는다(칸이 깜빡이지 않게).</summary>
    private string? _verifyFor;
    private bool _filling;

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
        PlannerBox.SelectionChanged += async (_, _) => { if (!_filling) await RefreshVerifyAsync(); };
        Loaded += async (_, _) => await RefreshVerifyAsync();
        Activated += (_, _) => FillPlanners();
        Render();
        FillPlanners();
        Loaded += (_, _) => FillTemplates(null);
    }

    private void FillTemplates(string? select)
    {
        var current = select ?? (TemplateBox.SelectedItem as ComboBoxItem)?.Tag as string;
        TemplateBox.Items.Clear();
        foreach (var t in Templates?.Invoke() ?? [])
        {
            var item = new ComboBoxItem { Content = t.Label, Tag = t.Name };
            TemplateBox.Items.Add(item);
            if (t.Name == current) TemplateBox.SelectedItem = item;
        }
        if (TemplateBox.SelectedIndex < 0 && TemplateBox.Items.Count > 0) TemplateBox.SelectedIndex = 0;
        TemplateLoadButton.IsEnabled = TemplateDeleteButton.IsEnabled = TemplateBox.Items.Count > 0;
        TemplateSaveButton.IsEnabled = _board.Tasks.Count > 0;
    }

    private BoardTemplate? SelectedTemplate =>
        (TemplateBox.SelectedItem as ComboBoxItem)?.Tag is string name ? Templates?.Invoke().FirstOrDefault(t => t.Name == name) : null;

    /// <summary>묶음을 판에 올리고, 고른 세션이 맡기도록 목표 칸을 채운다(누르는 것은 사람).</summary>
    private void OnLoadTemplate(object sender, RoutedEventArgs e)
    {
        SplitError.Visibility = Visibility.Collapsed;
        if (SelectedTemplate is not { } template) return;
        var (ids, error) = _board.AddTemplate(template, Loc.T("board.templateBy"));
        if (error is not null) ShowError(error);
        if (ids.Count == 0) return;
        GoalBox.Text = BoardTemplate.Goal(ids);
        ShowInfo(Loc.F("board.templateLoaded", template.Name, string.Join(", ", ids)), false);
    }

    private void OnSaveTemplate(object sender, RoutedEventArgs e)
    {
        if (SaveTemplate is null || _board.Tasks.Count == 0) return;
        var names = (Templates?.Invoke() ?? []).Select(t => t.Name).ToList();
        var dialog = new RenameDialog((TemplateBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "", Loc.T("board.templateSaveTitle"), Loc.T("board.templateName"),
            Loc.F("board.templateSaveHint", _board.Tasks.Count), Loc.T("board.verifySave"))
        {
            Owner = this,
            Validate = name => name.Length > BoardTemplate.MaxNameChars ? Loc.F("board.tooLong", BoardTemplate.MaxNameChars)
                : !names.Contains(name) && names.Count >= BoardTemplate.MaxTemplates ? Loc.F("board.templateFull", BoardTemplate.MaxTemplates)
                : null,
        };
        if (dialog.ShowDialog() != true) return;
        var template = BoardTemplate.From(dialog.Value, _board.Tasks);
        SaveTemplate(template);
        FillTemplates(template.Name);
        ShowInfo(Loc.F("board.templateSaved", template.Name, template.Tasks.Count), false);
    }

    private void OnDeleteTemplate(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate is not { } template || DeleteTemplate is null) return;
        if (!ConfirmDialog.Ask(this, Loc.T("board.templateDeleteTitle"), Loc.F("board.templateDeleteHeading", template.Name), Loc.T("board.templateDeleteBody"), Loc.T("board.templateDelete")))
            return;
        DeleteTemplate(template.Name);
        FillTemplates(null);
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Render);

    private void FillPlanners()
    {
        var selected = (PlannerBox.SelectedItem as ComboBoxItem)?.Tag as string;
        _filling = true;
        try
        {
            PlannerBox.Items.Clear();
            foreach (var s in _sessions().Where(s => s.IsRunning))
            {
                var item = new ComboBoxItem { Content = $"{s.Title} · {s.AgentLabel}", Tag = s.Id };
                PlannerBox.Items.Add(item);
                if (s.Id == selected) PlannerBox.SelectedItem = item;
            }
            if (PlannerBox.SelectedIndex < 0 && PlannerBox.Items.Count > 0) PlannerBox.SelectedIndex = 0;
        }
        finally
        {
            _filling = false;
        }
        _ = RefreshVerifyAsync();
        if (!_toolsOn()) ShowError(Loc.T("board.toolsOff"));
        WorktreeBox.IsEnabled = _worktreesOn();
        WorktreeBox.ToolTip = _worktreesOn() ? Loc.F("board.splitWorktreesTip", DelegateOptions.BoardMaxWorktrees) : Loc.T("board.worktreeOff");
        if (!_worktreesOn()) WorktreeBox.IsChecked = false;
    }

    private async Task RefreshVerifyAsync()
    {
        if (LoadVerify is null) return;
        var planner = (PlannerBox.SelectedItem as ComboBoxItem)?.Tag is string id ? _sessions().FirstOrDefault(s => s.Id == id) : null;
        if (planner?.Id is { } same && same == _verifyFor) return;
        _verifyFor = planner?.Id;
        if (planner is null)
        {
            _verifyRoot = null;
            VerifyBox.IsEnabled = VerifySaveButton.IsEnabled = false;
            return;
        }
        var (root, command) = await LoadVerify(planner);
        // 기다리는 사이 다른 세션을 골랐으면 버린다.
        if ((PlannerBox.SelectedItem as ComboBoxItem)?.Tag as string != planner.Id) return;
        _verifyRoot = root;
        VerifyBox.IsEnabled = VerifySaveButton.IsEnabled = root is not null;
        VerifyBox.Text = command ?? "";
        VerifyInfo.Text = root is null ? Loc.T("board.verifyNoRepo") : Loc.F("board.verifyRepo", root) + "  " + Loc.T("board.verifyHint");
    }

    private void OnSaveVerify(object sender, RoutedEventArgs e)
    {
        if (_verifyRoot is null || SaveVerify is null) return;
        var command = VerifyBox.Text.Replace("\r", " ").Replace('\n', ' ').Trim();
        if (command.Length > TaskBoard.MaxVerifyChars) { ShowError(Loc.F("board.tooLong", TaskBoard.MaxVerifyChars)); return; }
        SaveVerify(_verifyRoot, command);
        VerifyInfo.Text = Loc.F("board.verifyRepo", _verifyRoot) + "  " + Loc.T(command.Length == 0 ? "board.verifyCleared" : "board.verifySaved");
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
        MarkDoneButton.IsEnabled = t is { Status: BoardStatus.Blocked } or { Unconfirmed: true };
        MergeAllButton.IsEnabled = _board.Tasks.Any(BoardMerge.Mergeable);
        ReportButton.IsEnabled = _board.Tasks.Count > 0;
        TemplateSaveButton.IsEnabled = _board.Tasks.Count > 0;
    }

    private void OnGoTo(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) GoTo?.Invoke(t); }

    private void OnDiff(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) Diff?.Invoke(t); }

    private void OnMerge(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) Merge?.Invoke(t); }

    private void OnClean(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) Clean?.Invoke(t); }

    private void OnMergeAll(object sender, RoutedEventArgs e) => MergeAll?.Invoke();

    private void OnReport(object sender, RoutedEventArgs e) => Report?.Invoke();

    /// <summary>합치기 · 보고서 결과(또는 막힌 까닭)를 버튼 옆에 둔다.</summary>
    public void ShowInfo(string text, bool error)
    {
        MergeInfoText.Text = text;
        MergeInfoText.Foreground = error ? new SolidColorBrush(Color.FromRgb(0xF4, 0x87, 0x71)) : (Brush)FindResource("SubtleTextBrush");
        MergeInfoText.Visibility = Visibility.Visible;
    }

    /// <summary>사람이 결과를 보고 끝남으로 확인한다. 뒤에 예약된 일이 있으면 이어진다.</summary>
    private void OnMarkDone(object sender, RoutedEventArgs e) { if (SelectedTask is { } t) _board.Update(t.Id, "done", ""); }

    private void Render()
    {
        var selected = (TaskList.SelectedItem as ListBoxItem)?.Tag as string;
        TaskList.Items.Clear();
        CountText.Text = _board.Tasks.Count == 0 ? Loc.T("board.emptyUi") : Loc.F("board.count", _board.Tasks.Count, _board.Open);
        if (_board.Tasks.Count > 0 && _board.Totals() is var (time, tokens) && time > TimeSpan.Zero)
            CountText.Text += " · " + Loc.F("board.event.totals", TaskBoard.DurationText(time)) + (tokens is null ? "" : " · " + Loc.T("board.tokens") + " " + TaskBoard.TokensText(tokens));
        foreach (var t in _board.Tasks)
        {
            var head = new TextBlock { TextWrapping = TextWrapping.Wrap };
            head.Inlines.Add(new System.Windows.Documents.Run(TaskBoard.StatusText(t.Status)) { Foreground = StatusBrush(t.Status), FontWeight = FontWeights.SemiBold });
            if (t.Unconfirmed) head.Inlines.Add(new System.Windows.Documents.Run(" " + Loc.T("board.unconfirmed")) { Foreground = (Brush)FindResource("SubtleTextBrush") });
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
            var order = new[] { t.After.Count > 0 && t.Status != BoardStatus.Done ? _board.AfterText(t) : null, _board.QueueText(t), _board.UsageText(t), TaskBoard.MergeText(t) }.OfType<string>().ToList();
            if (order.Count > 0)
                panel.Children.Add(new TextBlock
                {
                    Text = OneLine(string.Join(" · ", order), 200), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
                    Foreground = (Brush)FindResource("SubtleTextBrush"),
                });
            var note = t.VerifyNote ?? (t.Status == BoardStatus.Done ? null : t.VerifyCommands.Count > 0 ? string.Join(" · ", t.VerifyCommands) : null);
            if (note is not null)
                panel.Children.Add(new TextBlock
                {
                    Text = Loc.T("board.verifyLabel") + " " + OneLine(note, 200), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
                    Foreground = (Brush)FindResource("SubtleTextBrush"),
                });
            var tip = t.Title + (t.Detail.Length > 0 ? "\n\n" + t.Detail : "") + (t.Result is null ? "" : "\n\n" + Loc.T("board.result") + "\n" + t.Result)
                + (t.VerifyNote is null ? "" : "\n\n" + Loc.T("board.verifyLabel") + "\n" + t.VerifyNote);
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
