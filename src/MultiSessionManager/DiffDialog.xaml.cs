using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MultiSessionManager.Git;
using System.IO;
using System.Windows.Threading;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>세션 폴더의 바뀐 파일과 diff 를 보여 준다(파일은 고치지 않는다). 창을 띄운 채 터미널을 계속 쓸 수 있다.</summary>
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
    private readonly Session? _session;
    private BaseMode _mode;
    private int _loading;
    private GitDiff.Baseline? _base;
    private string _branchName = "";
    private string? _shownPath;
    private bool _keepScroll;
    private FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(700) };

    public string? SessionId => _session?.Id;

    /// <summary>무엇과 비교하나: 마지막 커밋 · 세션 시작 때 작업 트리 · 기본 브랜치와 갈라진 곳.</summary>
    public enum BaseMode { Head, Session, Branch }

    /// <summary>한 줄. 줄 번호는 옛 파일 · 새 파일 기준이고, 해당 없으면 빈 글이다.</summary>
    public sealed record Row(string OldNo, string NewNo, string Text, Brush Foreground, Brush Background)
    {
        /// <summary>메모가 붙은 줄. 왼쪽에 표시한다.</summary>
        public bool Noted { get; init; }
    }

    public DiffDialog(string root, string title, Session? session = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _root = root;
        _session = session;
        // 세션 시작 기준이 있으면 그것부터 보여 준다: "이 세션이 무엇을 바꿨나".
        _mode = session?.Baseline is not null ? BaseMode.Session : BaseMode.Head;
        Title = Loc.F("diff.titleFor", title);
        FolderText.Text = root;
        BaseSession.IsEnabled = session?.Baseline is not null;
        if (!BaseSession.IsEnabled) BaseSession.ToolTip = Loc.T("diff.baseSessionNone");
        ShowMode();
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = LoadAsync(auto: true);
        };
        Loaded += (_, _) =>
        {
            StartNotes();
            Watch();
            _ = LoadAsync();
        };
        Closed += (_, _) =>
        {
            _debounce.Stop();
            _watcher?.Dispose();
        };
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

    // 파일이 바뀌면 0.7초 뒤에 다시 읽는다(연달아 바뀌면 마지막 것 뒤 한 번).
    // .git 안은 커밋 · 브랜치 이동(HEAD · refs)만 본다. index 는 git status 도 고쳐 써서, 보면 끝없이 다시 읽는다.
    private void Watch()
    {
        try
        {
            _watcher = new FileSystemWatcher(_root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            FileSystemEventHandler changed = (_, e) => { if (Matters(e.FullPath)) Poke(); };
            _watcher.Changed += changed;
            _watcher.Created += changed;
            _watcher.Deleted += changed;
            _watcher.Renamed += (_, e) => { if (Matters(e.FullPath) || Matters(e.OldFullPath)) Poke(); };
            _watcher.Error += (_, _) => Poke();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            AppLog.Info($"변경 보기 감시를 못 켬 {_root}: {ex.Message}");
        }
    }

    private bool Matters(string fullPath) => WatchMatters(_root, fullPath);

    /// <summary>감시 이벤트가 다시 읽을 일인지. .git 안은 HEAD 와 refs 아래만.</summary>
    public static bool WatchMatters(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (relative == ".git" || !relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) return relative != ".git";
        var inner = relative[5..];
        return inner.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || inner.StartsWith("refs/", StringComparison.OrdinalIgnoreCase)
            || inner.Equals("packed-refs", StringComparison.OrdinalIgnoreCase);
    }

    private void Poke() => Dispatcher.BeginInvoke(() =>
    {
        _debounce.Stop();
        _debounce.Start();
    });

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnBase(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<BaseMode>(tag, out var mode) || mode == _mode) return;
        _mode = mode;
        ShowMode();
        _ = LoadAsync();
    }

    private void ShowMode()
    {
        foreach (var (button, mode) in new[] { (BaseHead, BaseMode.Head), (BaseSession, BaseMode.Session), (BaseBranch, BaseMode.Branch) })
            button.Uid = mode == _mode ? "on" : "";
    }

    private async Task LoadAsync(bool auto = false)
    {
        var ticket = ++_loading;
        if (!auto) RefreshButton.IsEnabled = false;
        var keep = (FileList.SelectedItem as GitDiff.FileChange)?.Path;
        var mode = _mode;
        var sessionBase = _session?.Baseline;
        var (changes, error, branch, baseline, branchName) = await Task.Run(() =>
        {
            GitDiff.Baseline? b = null;
            var name = "";
            if (mode == BaseMode.Session) b = sessionBase;
            else if (mode == BaseMode.Branch) (b, name) = GitDiff.BranchBase(_root);
            var missing = mode == BaseMode.Branch && b is null;
            var (c, e) = missing ? (Array.Empty<GitDiff.FileChange>(), null) : GitDiff.Changes(_root, b);
            return (c, e, GitDiff.Branch(_root), b, name);
        });
        if (ticket != _loading) return;
        RefreshButton.IsEnabled = true;
        _base = baseline;
        _branchName = branchName;
        if (mode == BaseMode.Branch && baseline is null)
        {
            SummaryText.Text = Loc.T("diff.baseBranchNone");
            FileList.ItemsSource = null;
            ShowEmpty(Loc.T("diff.baseBranchNone"));
            return;
        }
        var count = mode switch
        {
            BaseMode.Session => Loc.F("diff.countSession", changes.Count),
            BaseMode.Branch => Loc.F("diff.countBranch", changes.Count, branchName),
            _ => Loc.F("diff.count", changes.Count),
        };
        SummaryText.Text = error is not null
            ? Loc.F("diff.failed", error)
            : (branch.Length > 0 ? Loc.F("diff.branch", branch) + " · " : "") + count;
        if (mode == BaseMode.Session && _session is not null && error is null) _session.ChangedFiles = changes.Count;

        // 자동으로 다시 읽을 때 목록이 그대로면 고른 파일의 diff 만 다시 읽는다(스크롤 자리 유지).
        var same = FileList.ItemsSource is IReadOnlyList<GitDiff.FileChange> old && old.SequenceEqual(changes);
        _keepScroll = auto;
        if (!same) FileList.ItemsSource = changes;
        if (changes.Count == 0)
        {
            _shownPath = null;
            ShowEmpty(error is not null ? Loc.F("diff.failed", error)
                : mode switch
                {
                    BaseMode.Session => Loc.T("diff.cleanSession"),
                    BaseMode.Branch => Loc.F("diff.cleanBranch", branchName),
                    _ => Loc.T("diff.clean"),
                });
            return;
        }
        var target = changes.FirstOrDefault(c => c.Path == keep) ?? changes[0];
        if (same && FileList.SelectedItem is GitDiff.FileChange sel && sel.Path == target.Path) await ShowFileAsync(sel);
        else FileList.SelectedItem = target;
    }

    private async void OnFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is GitDiff.FileChange change) await ShowFileAsync(change);
    }

    private async Task ShowFileAsync(GitDiff.FileChange change)
    {
        var ticket = ++_loading;
        var baseline = _base;
        var lines = await Task.Run(() => GitDiff.DiffFor(_root, change, baseline));
        if (ticket != _loading) return;
        if (lines is [{ Kind: GitDiff.LineKind.Note } only])
        {
            _shownPath = null;
            ShowEmpty(only.Text switch
            {
                "" => Loc.T("diff.noText"),
                "binary" => Loc.T("diff.binary"),
                var other => Loc.F("diff.failed", other),
            });
            return;
        }
        var rows = Marked(ToRows(lines), change.Path);
        var samePath = _shownPath == change.Path;
        if (samePath && DiffLines.ItemsSource is List<Row> shown && shown.SequenceEqual(rows) && DiffLines.Visibility == Visibility.Visible) return;
        var offset = _keepScroll && samePath ? Scroller()?.VerticalOffset : null;
        _keepScroll = false;
        EmptyText.Visibility = Visibility.Collapsed;
        DiffLines.Visibility = Visibility.Visible;
        DiffLines.ItemsSource = rows;
        _shownPath = change.Path;
        if (offset is { } y)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Scroller()?.ScrollToVerticalOffset(y));
        else if (DiffLines.Items.Count > 0) DiffLines.ScrollIntoView(DiffLines.Items[0]);
    }

    private ScrollViewer? Scroller()
    {
        if (VisualTreeHelper.GetChildrenCount(DiffLines) == 0) return null;
        return VisualTreeHelper.GetChild(DiffLines, 0) is Border { Child: ScrollViewer sv } ? sv : FindChild<ScrollViewer>(DiffLines);
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            if (FindChild<T>(child) is { } found) return found;
        }
        return null;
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
        // 추적 안 하는 새 파일은 @@ 줄 없이 더한 줄만 온다. 그때 첫 줄이 1 이다.
        int oldNo = 0, newNo = 1;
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
