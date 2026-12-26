using System.IO;
using System.Windows;
using System.Windows.Controls;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>같은 과제 겨루기를 시작한다: 지시 · 나갈 CLI · 이름.</summary>
public partial class ContestDialog : Window
{
    private readonly string _root;
    private readonly List<CheckBox> _kinds = [];

    public string Task => TaskBox.Text.Trim();
    public string ContestName => NameBox.Text.Trim();
    public IReadOnlyList<string> Kinds => _kinds.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();

    /// <param name="available">이 PC 에서 띄울 수 있는 CLI(claude · codex · agy).</param>
    public ContestDialog(string root, IReadOnlyCollection<string> available, string name)
    {
        InitializeComponent();
        _root = root;
        Heading.Text = Loc.F("contest.heading", Path.GetFileName(root));
        foreach (var kind in Contest.Kinds.Where(available.Contains))
        {
            var box = new CheckBox { Content = Agents.AgentRouter.DisplayName(kind), Tag = kind, IsChecked = true, Margin = new Thickness(0, 4, 18, 0), Foreground = (System.Windows.Media.Brush)FindResource("TextBrush") };
            _kinds.Add(box);
            KindBoxes.Children.Add(box);
        }
        NameBox.Text = name;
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
