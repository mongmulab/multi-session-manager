using System.IO;
using System.Windows;
using System.Windows.Controls;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>비교 실행을 시작한다: 지시 · 나갈 CLI · 이름.</summary>
public partial class ContestDialog : Window
{
    private readonly string _root;
    private readonly List<CheckBox> _kinds = [];

    public string Task => TaskBox.Text.Trim();
    public string ContestName => NameBox.Text.Trim();
    public string VerifyCommand => VerifyBox.Text.Trim();
    public IReadOnlyList<string> Kinds => _kinds.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();

    /// <param name="available">이 PC 에서 띄울 수 있는 CLI(claude · codex · agy).</param>
    /// <param name="verify">이 저장소에 저장해 둔 작업판 검증 명령. 처음 값으로 넣고, 여기서 고쳐도 저장한 것은 바꾸지 않는다.</param>
    /// <param name="limitNote">한도에 가까운 CLI 의 설명. 있으면 그 CLI 는 처음에 빼 둔다(사용자가 다시 고를 수 있다).</param>
    public ContestDialog(string root, IReadOnlyCollection<string> available, string name, Func<string, string?>? limitNote = null, string? verify = null)
    {
        InitializeComponent();
        _root = root;
        Heading.Text = Loc.F("contest.heading", Path.GetFileName(root));
        var limited = new List<string>();
        foreach (var kind in Contest.Kinds.Where(available.Contains))
        {
            var note = limitNote?.Invoke(kind);
            var box = new CheckBox { Content = Agents.AgentRouter.DisplayName(kind), Tag = kind, IsChecked = note is null, Margin = new Thickness(0, 4, 18, 0), Foreground = (System.Windows.Media.Brush)FindResource("TextBrush") };
            if (note is not null)
            {
                box.Content = Agents.AgentRouter.DisplayName(kind) + " (" + Loc.T("usage.limit.short") + ")";
                box.ToolTip = Loc.F("usage.limit.contest", note);
                limited.Add(note);
            }
            _kinds.Add(box);
            KindBoxes.Children.Add(box);
        }
        if (limited.Count > 0)
        {
            ErrorText.Text = Loc.F("usage.limit.contest", string.Join(", ", limited));
            ErrorText.Visibility = Visibility.Visible;
        }
        NameBox.Text = name;
        VerifyBox.Text = verify ?? "";
        NameBox.TextChanged += (_, _) => ShowWhere();
        ShowWhere();
        Loaded += (_, _) => TaskBox.Focus();
    }

    private void ShowWhere() =>
        WhereText.Text = Loc.F("contest.where", Git.GitWorktree.PathFor(_root, Contest.WorktreeName(ContestName, "…")), Git.GitWorktree.BranchPrefix + Contest.WorktreeName(ContestName, "…"));

    private void OnStart(object sender, RoutedEventArgs e)
    {
        string? error = null;
        if (Task.Length == 0) error = Loc.T("contest.needTask");
        else if (Task.Length > Contest.MaxTaskChars) error = Loc.F("contest.tooLong", Contest.MaxTaskChars);
        else if (VerifyCommand.Length > TaskBoard.MaxVerifyChars) error = Loc.F("board.tooLong", TaskBoard.MaxVerifyChars);
        else if (Kinds.Count < 2) error = Loc.T("contest.needTwo");
        else if (Kinds.Any(k => !Git.GitWorktree.IsValidName(Contest.WorktreeName(ContestName, k)))) error = Loc.T("worktree.badName");
        else if (Kinds.FirstOrDefault(k => Directory.Exists(Git.GitWorktree.PathFor(_root, Contest.WorktreeName(ContestName, k)))) is { } taken)
            error = Loc.F("worktree.exists", Git.GitWorktree.PathFor(_root, Contest.WorktreeName(ContestName, taken)));
        if (error is not null)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
