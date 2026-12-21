using System.Windows;
using System.Windows.Input;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>한 폴더의 지난 대화를 보여 주고 하나를 고르게 한다. 목록은 창이 뜬 뒤 따로 읽는다(agy 는 몇 초 걸린다).</summary>
public partial class ResumeDialog : Window
{
    public sealed record Row(PastConversation Conversation, string Display, string Detail)
    {
        public string Title => Conversation.Title;
    }

    private List<Row> _rows = [];

    public PastConversation? Chosen { get; private set; }

    /// <param name="load">지난 대화를 읽는 일. UI 스레드 밖에서 돈다.</param>
    /// <param name="exclude">이미 목록에 있는 대화. 두 세션이 한 대화를 쥐지 않게 뺀다.</param>
    public ResumeDialog(string agentName, string folder, Func<IReadOnlyList<PastConversation>> load, IReadOnlySet<string> exclude)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        Title = Loc.F("resume.titleFor", agentName);
        FolderText.Text = folder;
        FolderText.ToolTip = folder;
        Loaded += async (_, _) =>
        {
            SearchBox.Focus();
            IReadOnlyList<PastConversation> found;
            try
            {
                found = await Task.Run(load);
            }
            catch (Exception ex)
            {
                AppLog.Error($"지난 대화 읽기 실패 {folder}", ex);
                EmptyText.Text = Loc.F("resume.failed", ex.Message);
                return;
            }
            _rows = found.Where(c => !exclude.Contains(c.Id)).Select(ToRow).ToList();
            AppLog.Info($"지난 대화 {agentName} {_rows.Count}건 (뺀 것 {found.Count - _rows.Count})");
            Apply();
        };
    }

    private static Row ToRow(PastConversation c) =>
        new(c, string.IsNullOrWhiteSpace(c.Title) ? Loc.T("resume.untitled") : c.Title,
            $"{c.Modified.LocalDateTime:yyyy-MM-dd HH:mm} · {c.Id[..Math.Min(8, c.Id.Length)]}");

    /// <summary>검색어가 제목이나 ID 에 들어 있는 것만 남긴다. 낱말을 띄우면 모두 들어 있어야 한다.</summary>
    internal static bool Matches(string title, string id, string query) =>
        query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w =>
            title.Contains(w, StringComparison.OrdinalIgnoreCase) || id.Contains(w, StringComparison.OrdinalIgnoreCase));

    private void Apply()
    {
        var query = SearchBox.Text.Trim();
        var shown = _rows.Where(r => Matches(r.Conversation.Title, r.Conversation.Id, query)).ToList();
        Conversations.ItemsSource = shown;
        if (shown.Count > 0) Conversations.SelectedIndex = 0;
        EmptyText.Text = _rows.Count == 0 ? Loc.T("resume.none") : Loc.T("resume.noMatch");
        EmptyText.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OkButton.IsEnabled = Conversations.SelectedItem is not null;
    }

    private void OnSearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (IsLoaded) Apply();
    }

    // 검색칸에서 위아래 화살표로 목록을 움직인다.
    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (Conversations.Items.Count == 0) return;
        if (e.Key == Key.Down) Conversations.SelectedIndex = Math.Min(Conversations.SelectedIndex + 1, Conversations.Items.Count - 1);
        else if (e.Key == Key.Up) Conversations.SelectedIndex = Math.Max(Conversations.SelectedIndex - 1, 0);
        else return;
        Conversations.ScrollIntoView(Conversations.SelectedItem);
        e.Handled = true;
    }

    private void OnSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        OkButton.IsEnabled = Conversations.SelectedItem is not null;

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Conversations.SelectedItem is Row) OnOk(sender, e);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (Conversations.SelectedItem is not Row row) return;
        Chosen = row.Conversation;
        DialogResult = true;
    }
}
