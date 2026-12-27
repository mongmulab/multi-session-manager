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

    public event Action<Contestant>? GoTo;
    public event Action<Contestant>? ShowDiff;
    public event Action<Contestant>? Pick;
    public event Action? CrossReview;
    public event Action? Cleanup;

    public ContestBoard(Contest contest, Func<string, Session?> find)
    {
        InitializeComponent();
        _contest = contest;
        _find = find;
        Heading.Text = Loc.F("contest.boardHeading", contest.Name, System.IO.Path.GetFileName(contest.Root));
        TaskText.Text = contest.Task;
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
                + (session is { ChangedFiles: > 0 } s ? " · " + Loc.F("list.changed", s.ChangedFiles) : "")
                + (session?.DelegateText is { Length: > 0 } badge ? " · " + badge : "")
                + (picked ? " · " + Loc.T("contest.picked") : "")
                + (c.Removed ? " · " + Loc.T("contest.removed") : "");
            var detail = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            detail.Children.Add(new TextBlock { Text = state, TextWrapping = TextWrapping.Wrap });
            detail.Children.Add(new TextBlock { Text = c.Branch, Foreground = (System.Windows.Media.Brush)FindResource("SubtleTextBrush"), FontSize = 11 });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(RowButton(Loc.T("contest.open"), session is not null, () => GoTo?.Invoke(c)));
            buttons.Children.Add(RowButton(Loc.T("contest.diff"), c.State != ContestantState.Gone && !c.Removed, () => ShowDiff?.Invoke(c)));
            buttons.Children.Add(RowButton(Loc.T("contest.pick"), _contest.PickedSessionId is null && c.State == ContestantState.Done, () => Pick?.Invoke(c)));
            Grid.SetColumn(detail, 1);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(name);
            grid.Children.Add(detail);
            grid.Children.Add(buttons);
            Rows.Children.Add(grid);
        }
        Summary.Text = _contest.PickedSessionId is not null ? Loc.T("contest.summaryPicked")
            : _contest.AllFinished ? Loc.T("contest.summaryDone")
            : Loc.F("contest.summaryRunning", _contest.FinishedCount, _contest.Contestants.Count);
        ReviewButton.IsEnabled = _contest.PickedSessionId is null && _contest.AllFinished
            && _contest.Contestants.Count(c => c.State == ContestantState.Done) >= 2;
        CleanupButton.Visibility = _contest.PickedSessionId is null ? Visibility.Collapsed : Visibility.Visible;
        CleanupButton.IsEnabled = _contest.Leftovers.Count > 0;
    }

    private static Button RowButton(string text, bool enabled, Action click)
    {
        var b = new Button { Content = text, MinWidth = 64, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 2, 8, 2), IsEnabled = enabled };
        b.Click += (_, _) => click();
        return b;
    }

    private void OnCrossReview(object sender, RoutedEventArgs e) => CrossReview?.Invoke();

    private void OnCleanup(object sender, RoutedEventArgs e) => Cleanup?.Invoke();

    private void OnCloseBoard(object sender, RoutedEventArgs e) => Close();
}
