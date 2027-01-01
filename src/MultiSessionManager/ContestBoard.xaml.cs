using System.Windows;
using System.Windows.Controls;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>비교 실행 판: 참가자마다 상태 · 바뀐 파일 · 보기 · 변경 보기 · 고르기. 창을 닫아도 비교 실행은 이어진다.</summary>
public partial class ContestBoard : Window
{
    private readonly Contest _contest;
    private readonly Func<string, Session?> _find;
    /// <summary>검증 출력을 펼쳐 둔 참가자. 줄을 다시 그려도 펼친 채로 둔다.</summary>
    private readonly HashSet<string> _expanded = [];

    public event Action<Contestant>? GoTo;
    public event Action<Contestant>? ShowDiff;
    public event Action<Contestant>? Pick;
    public event Action? CrossReview;
    /// <summary>끝난 참가자를 이 명령으로 검증한다.</summary>
    public event Action<string>? Verify;
    public event Action? Cleanup;

    public ContestBoard(Contest contest, Func<string, Session?> find)
    {
        InitializeComponent();
        _contest = contest;
        _find = find;
        Heading.Text = Loc.F("contest.boardHeading", contest.Name, System.IO.Path.GetFileName(contest.Root));
        TaskText.Text = contest.Task;
        VerifyBox.Text = contest.VerifyCommand;
        Refresh();
    }

    public Contest Contest => _contest;

    public void Refresh()
    {
        Rows.Children.Clear();
        foreach (var c in _contest.Contestants)
        {
            var session = _find(c.SessionId);
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = Agents.AgentRouter.ShortName(c.Kind), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var picked = _contest.PickedSessionId == c.SessionId;
            var state = Contest.StateText(c.State)
                + ((c.Lines?.Files ?? session?.ChangedFiles ?? 0) is > 0 and var files ? " · " + Loc.F("list.changed", files) : "")
                + (session?.DelegateText is { Length: > 0 } badge ? " · " + badge : "")
                + (picked ? " · " + Loc.T("contest.picked") : "")
                + (c.Removed ? " · " + Loc.T("contest.removed") : "");
            var detail = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            detail.Children.Add(new TextBlock { Text = state, TextWrapping = TextWrapping.Wrap });
            if (Contest.NumbersText(c) is { Length: > 0 } numbers)
                detail.Children.Add(new TextBlock { Text = numbers, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (Contest.CheckText(c) is { Length: > 0 } check)
            {
                var brush = c.Check switch { ContestCheck.Passed => "WaitingBrush", ContestCheck.Failed => "FailedBrush", _ => "WorkingBrush" };
                detail.Children.Add(new TextBlock { Text = check, FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource(brush), TextWrapping = TextWrapping.Wrap });
            }
            detail.Children.Add(new TextBlock { Text = c.Branch, Foreground = (System.Windows.Media.Brush)FindResource("SubtleTextBrush"), FontSize = 11 });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(RowButton(Loc.T("contest.open"), session is not null, () => GoTo?.Invoke(c)));
            buttons.Children.Add(RowButton(Loc.T("contest.diff"), c.State != ContestantState.Gone && !c.Removed, () => ShowDiff?.Invoke(c)));
            buttons.Children.Add(RowButton(Loc.T("contest.pick"), _contest.PickedSessionId is null && c.State == ContestantState.Done, () => Pick?.Invoke(c)));
            Grid.SetColumn(detail, 1);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(name);
            grid.Children.Add(detail);
            grid.Children.Add(buttons);
            Rows.Children.Add(grid);
            if (c.CheckResult is { Output.Length: > 0 } result) Rows.Children.Add(OutputBox(c, result.Output));
        }
        Summary.Text = _contest.PickedSessionId is not null ? Loc.T("contest.summaryPicked")
            : _contest.AllFinished ? Loc.T("contest.summaryDone") + (_contest.CheckSummary() is { Length: > 0 } checks ? " " + Loc.F("contest.summaryChecks", checks) : "")
            : Loc.F("contest.summaryRunning", _contest.FinishedCount, _contest.Contestants.Count);
        ReviewButton.IsEnabled = _contest.PickedSessionId is null && _contest.AllFinished
            && _contest.Contestants.Count(c => c.State == ContestantState.Done) >= 2;
        UpdateVerifyButton();
        CleanupButton.Visibility = _contest.PickedSessionId is null ? Visibility.Collapsed : Visibility.Visible;
        CleanupButton.IsEnabled = _contest.Leftovers.Count > 0;
    }

    private static Button RowButton(string text, bool enabled, Action click)
    {
        var b = new Button { Content = text, MinWidth = 64, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 2, 8, 2), IsEnabled = enabled };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>검증 출력 끝부분. 단추로 펼치고 접는다.</summary>
    private StackPanel OutputBox(Contestant c, string output)
    {
        var text = new TextBox
        {
            Text = output, IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11, Margin = new Thickness(0, 4, 0, 0),
            MaxHeight = 160, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var toggle = new Button { FontSize = 11, Padding = new Thickness(8, 1, 8, 1), HorizontalAlignment = HorizontalAlignment.Left };
        void Apply()
        {
            var open = _expanded.Contains(c.SessionId);
            text.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = Loc.T(open ? "contest.verifyOutputHide" : "contest.verifyOutput");
        }
        toggle.Click += (_, _) =>
        {
            if (!_expanded.Remove(c.SessionId)) _expanded.Add(c.SessionId);
            Apply();
        };
        Apply();
        var panel = new StackPanel { Margin = new Thickness(72, 0, 0, 10) };
        panel.Children.Add(toggle);
        panel.Children.Add(text);
        return panel;
    }

    private void UpdateVerifyButton() =>
        VerifyButton.IsEnabled = VerifyBox.Text.Trim().Length is > 0 and <= TaskBoard.MaxVerifyChars
            && _contest.Contestants.Any(Contest.CanCheck)
            && !_contest.Contestants.Any(c => c.Check is ContestCheck.Queued or ContestCheck.Running);

    private void OnVerifyChanged(object sender, TextChangedEventArgs e)
    {
        // InitializeComponent 중에는 단추가 아직 없다.
        if (VerifyButton is not null && _contest is not null) UpdateVerifyButton();
    }

    private void OnVerify(object sender, RoutedEventArgs e) => Verify?.Invoke(VerifyBox.Text.Trim());

    private void OnCrossReview(object sender, RoutedEventArgs e) => CrossReview?.Invoke();

    private void OnCleanup(object sender, RoutedEventArgs e) => Cleanup?.Invoke();

    private void OnCloseBoard(object sender, RoutedEventArgs e) => Close();
}
