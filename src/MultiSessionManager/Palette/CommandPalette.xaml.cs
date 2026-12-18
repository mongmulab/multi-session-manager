using System.Windows;
using System.Windows.Input;

namespace MultiSessionManager.Palette;

/// <summary>팔레트 한 줄. 세션으로 가기와 명령이 같은 모양이다.</summary>
/// <param name="Keywords">제목 말고도 찾을 때 볼 글(폴더, 영어 이름 등).</param>
public sealed record PaletteItem(string Icon, string Title, string Detail, string Shortcut, string Keywords, Action Run)
{
    public override string ToString() => string.IsNullOrEmpty(Detail) ? Title : $"{Title} · {Detail}";
}

/// <summary>Ctrl+Shift+P. 세션 이름·폴더나 명령 이름을 쳐서 고르고 Enter 로 실행한다.</summary>
public partial class CommandPalette : Window
{
    private readonly IReadOnlyList<PaletteItem> _items;

    /// <summary>고른 항목. 창을 닫은 뒤에 실행한다(실행이 새 창을 띄울 수 있어서).</summary>
    public PaletteItem? Chosen { get; private set; }

    public CommandPalette(IReadOnlyList<PaletteItem> items)
    {
        InitializeComponent();
        _items = items;
        Show(_items);
        Loaded += (_, _) => Query.Focus();
        // 다른 곳을 누르면 닫는다. 한 번이라도 활성이 된 뒤에만 본다. 메뉴에서 열면 메뉴가 닫히며
        // 포커스가 주인 창으로 돌아가 곧바로 비활성 알림이 오는데, 그때 닫히면 열리자마자 사라진다.
        Activated += (_, _) => _wasActive = true;
        Deactivated += (_, _) => { if (_wasActive && IsVisible && !_closing) Close(); };
        Closing += (_, _) => _closing = true;
    }

    private bool _closing;
    private bool _wasActive;

    /// <summary>검색어로 거르고 점수순으로 줄 세운다. 같은 점수는 넣은 순서(세션 → 명령)를 지킨다.</summary>
    public static IReadOnlyList<PaletteItem> Filter(IReadOnlyList<PaletteItem> items, string query) =>
        items.Select((item, i) => (item, i, score: PaletteFilter.Score(query, item.Title, item.Detail, item.Keywords)))
            .Where(x => x.score >= 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.i)
            .Select(x => x.item).ToList();

    private void Show(IReadOnlyList<PaletteItem> items)
    {
        Results.ItemsSource = items;
        Results.SelectedIndex = items.Count > 0 ? 0 : -1;
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnQueryChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => Show(Filter(_items, Query.Text));

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        var count = Results.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                Results.SelectedIndex = (Results.SelectedIndex + 1) % count;
                Results.ScrollIntoView(Results.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when count > 0:
                Results.SelectedIndex = (Results.SelectedIndex - 1 + count) % count;
                Results.ScrollIntoView(Results.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                Choose(Results.SelectedItem as PaletteItem);
                e.Handled = true;
                break;
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
        }
    }

    private void OnResultClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            Choose(Results.SelectedItem as PaletteItem);
    }

    private void Choose(PaletteItem? item)
    {
        if (item is null) return;
        Chosen = item;
        Close();
    }
}
