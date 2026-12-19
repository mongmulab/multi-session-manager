using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MultiSessionManager.Git;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>세션 폴더의 바뀐 파일과 diff 를 보여 준다(읽기 전용). 창을 띄운 채 터미널을 계속 쓸 수 있다.</summary>
public partial class DiffDialog : Window
{
    private static readonly Brush AddedBack = Frozen(0x1A, 0x3A, 0x6B, 0x3A);
    private static readonly Brush RemovedBack = Frozen(0x1A, 0x6B, 0x3A, 0x3A);
    private static readonly Brush AddedFore = Frozen(0xFF, 0xA8, 0xE6, 0xA8);
    private static readonly Brush RemovedFore = Frozen(0xFF, 0xF0, 0xA8, 0xA8);
    private static readonly Brush HunkFore = Frozen(0xFF, 0x8F, 0xB8, 0xF0);
    private static readonly Brush HeaderFore = Frozen(0xFF, 0x9A, 0x9A, 0x9A);
    private static readonly Brush TextFore = Frozen(0xFF, 0xE6, 0xE6, 0xE6);
    private static readonly Brush HunkBack = Frozen(0x22, 0x3B, 0x9E, 0xFF);
    private static readonly Brush Clear = Brushes.Transparent;

    private readonly string _root;
    private int _loading;

    /// <summary>한 줄. 줄 번호는 옛 파일 · 새 파일 기준이고, 해당 없으면 빈 글이다.</summary>
    public sealed record Row(string OldNo, string NewNo, string Text, Brush Foreground, Brush Background);

    public DiffDialog(string root, string title)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _root = root;
        Title = Loc.F("diff.titleFor", title);
        FolderText.Text = root;
        Loaded += (_, _) => _ = LoadAsync();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F5) _ = LoadAsync();
        };
    }

    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private async Task LoadAsync()
    {
        var ticket = ++_loading;
        RefreshButton.IsEnabled = false;
        var keep = (FileList.SelectedItem as GitDiff.FileChange)?.Path;
        var (changes, error, branch) = await Task.Run(() =>
        {
            var (c, e) = GitDiff.Changes(_root);
            return (c, e, GitDiff.Branch(_root));
        });
        if (ticket != _loading) return;
        RefreshButton.IsEnabled = true;
        SummaryText.Text = error is not null
            ? Loc.F("diff.failed", error)
            : (branch.Length > 0 ? Loc.F("diff.branch", branch) + " · " : "") + Loc.F("diff.count", changes.Count);
        FileList.ItemsSource = changes;
        if (changes.Count == 0)
        {
            ShowEmpty(error is null ? Loc.T("diff.clean") : Loc.F("diff.failed", error));
            return;
        }
        FileList.SelectedItem = changes.FirstOrDefault(c => c.Path == keep) ?? changes[0];
    }

    private async void OnFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is not GitDiff.FileChange change) return;
        var ticket = ++_loading;
        var lines = await Task.Run(() => GitDiff.DiffFor(_root, change));
        if (ticket != _loading) return;
        if (lines is [{ Kind: GitDiff.LineKind.Note } only])
        {
            ShowEmpty(only.Text switch
            {
                "" => Loc.T("diff.noText"),
                "binary" => Loc.T("diff.binary"),
                var other => Loc.F("diff.failed", other),
            });
            return;
        }
        EmptyText.Visibility = Visibility.Collapsed;
        DiffLines.Visibility = Visibility.Visible;
        DiffLines.ItemsSource = ToRows(lines);
        if (DiffLines.Items.Count > 0) DiffLines.ScrollIntoView(DiffLines.Items[0]);
    }

    private void ShowEmpty(string text)
    {
        DiffLines.ItemsSource = null;
        DiffLines.Visibility = Visibility.Collapsed;
        EmptyText.Text = text;
        EmptyText.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// diff 줄을 화면 줄로 바꾼다. VS Code 처럼 <c>diff --git · index · --- · +++</c> 머리는 빼고(파일은 왼쪽 목록에 있다),
    /// <c>@@ -a,b +c,d @@</c> 에서 줄 번호를 읽어 옛 · 새 번호를 단다.
    /// </summary>
    public static List<Row> ToRows(IReadOnlyList<GitDiff.Line> lines)
    {
        var rows = new List<Row>(lines.Count);
        int oldNo = 0, newNo = 0;
        foreach (var line in lines)
        {
            switch (line.Kind)
            {
                case GitDiff.LineKind.Header when IsFileHeader(line.Text):
                    continue;
                case GitDiff.LineKind.Hunk:
                    (oldNo, newNo) = HunkStart(line.Text);
                    rows.Add(new Row("", "", line.Text, HunkFore, HunkBack));
                    break;
                case GitDiff.LineKind.Added:
                    rows.Add(new Row("", (newNo++).ToString(), line.Text, AddedFore, AddedBack));
                    break;
                case GitDiff.LineKind.Removed:
                    rows.Add(new Row((oldNo++).ToString(), "", line.Text, RemovedFore, RemovedBack));
                    break;
                case GitDiff.LineKind.Context:
                    rows.Add(new Row(oldNo > 0 ? (oldNo++).ToString() : "", newNo > 0 ? (newNo++).ToString() : "", line.Text,
                        TextFore, Clear));
                    break;
                case GitDiff.LineKind.Header:
                    rows.Add(new Row("", "", line.Text, HeaderFore, Clear));
                    break;
                default:
                    rows.Add(new Row("", "", line.Text == "…" ? Loc.T("diff.truncated") : line.Text, HeaderFore, Clear));
                    break;
            }
        }
        return rows;
    }

    private static bool IsFileHeader(string text) =>
        text.StartsWith("diff --git ") || text.StartsWith("index ") || text.StartsWith("--- ") || text.StartsWith("+++ ");

    // "@@ -12,3 +14,5 @@ ..." → (12, 14). 새로 만든 파일은 "-0,0" 이라 옛 번호가 0 이다.
    private static (int Old, int New) HunkStart(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"^@@ -(\d+)(?:,\d+)? \+(\d+)");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : (0, 0);
    }
}
