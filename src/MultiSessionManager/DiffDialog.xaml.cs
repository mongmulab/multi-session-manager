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
    private static readonly Brush Clear = Brushes.Transparent;

    private readonly string _root;
    private int _loading;

    public sealed record Row(string Text, Brush Foreground, Brush Background);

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
        DiffLines.ItemsSource = lines.Select(ToRow).ToList();
        if (DiffLines.Items.Count > 0) DiffLines.ScrollIntoView(DiffLines.Items[0]);
    }

    private void ShowEmpty(string text)
    {
        DiffLines.ItemsSource = null;
        DiffLines.Visibility = Visibility.Collapsed;
        EmptyText.Text = text;
        EmptyText.Visibility = Visibility.Visible;
    }

    private static Row ToRow(GitDiff.Line line) => line.Kind switch
    {
        GitDiff.LineKind.Added => new Row(line.Text, AddedFore, AddedBack),
        GitDiff.LineKind.Removed => new Row(line.Text, RemovedFore, RemovedBack),
        GitDiff.LineKind.Hunk => new Row(line.Text, HunkFore, Clear),
        GitDiff.LineKind.Header => new Row(line.Text, HeaderFore, Clear),
        GitDiff.LineKind.Note => new Row(line.Text == "…" ? Loc.T("diff.truncated") : line.Text, HeaderFore, Clear),
        _ => new Row(line.Text, (Brush)Application.Current.FindResource("TextBrush"), Clear),
    };
}
