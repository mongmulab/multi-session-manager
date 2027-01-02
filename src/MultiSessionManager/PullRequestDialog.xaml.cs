using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MultiSessionManager.Git;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>
/// 지금 브랜치의 PR 에서 실패한 검사 로그와 리뷰 의견을 골라 세션에 넣는다. 커밋 · PR 초안을 부탁하는 글도 여기서 넣는다.
/// 넣을 글은 언제나 먼저 보여 주고 고칠 수 있게 한다.
/// </summary>
public partial class PullRequestDialog : Window
{
    public sealed class Item(string title, string detail, bool selected, PrCheck? check, PrComment? comment)
    {
        public string Title { get; } = title;
        public string Detail { get; } = detail;
        public bool Selected { get; set; } = selected;
        public PrCheck? Check { get; } = check;
        public PrComment? Comment { get; } = comment;
    }

    private readonly string _root;
    private readonly Func<string, (PullRequest? Pr, string? Error)> _load;
    private readonly Func<string, PrCheck, string> _log;
    private readonly Dictionary<string, string> _logs = [];
    private readonly DispatcherTimer _sendCheck = new() { Interval = TimeSpan.FromSeconds(1) };
    private PullRequest? _pr;
    private List<Item> _items = [];
    private int _ticket;
    private bool _sending;

    /// <summary>글을 세션에 넣는다. 넣었으면 true.</summary>
    public required Func<string, Task<bool>> Send { get; init; }
    public required Func<bool> CanSend { get; init; }

    public PullRequestDialog(string root, string sessionTitle, Func<string, (PullRequest?, string?)>? load = null, Func<string, PrCheck, string>? log = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _root = root;
        _load = load ?? PullRequest.Load;
        _log = log ?? PullRequest.FailedLog;
        Title = Loc.F("pr.titleFor", sessionTitle);
        SendButton.Content = Loc.F("note.send", sessionTitle);
        _sendCheck.Tick += (_, _) => UpdateSend();
        Loaded += (_, _) =>
        {
            _sendCheck.Start();
            _ = LoadAsync();
        };
        Closed += (_, _) => _sendCheck.Stop();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private async Task LoadAsync()
    {
        var ticket = ++_ticket;
        RefreshButton.IsEnabled = false;
        HeadingText.Text = Loc.T("pr.loading");
        SummaryText.Text = "";
        var (pr, error) = await Task.Run(() => _load(_root));
        if (ticket != _ticket) return;
        RefreshButton.IsEnabled = true;
        _pr = pr;
        _logs.Clear();
        OpenButton.IsEnabled = pr is not null;
        if (pr is null)
        {
            HeadingText.Text = error is null ? Loc.T("pr.none") : error == PullRequest.NotFound ? Loc.T("pr.noGh") : Loc.T("pr.failed");
            SummaryText.Text = error is null ? Loc.T("pr.noneHint") : error == PullRequest.NotFound ? Loc.T("pr.noGhHint") : error;
            _items = [];
        }
        else
        {
            HeadingText.Text = $"#{pr.Number} {pr.Title}" + (pr.State is "OPEN" or "" ? "" : $" ({pr.State.ToLowerInvariant()})");
            int Count(CheckState s) => pr.Checks.Count(c => c.State == s);
            SummaryText.Text = Loc.F("pr.summary", pr.Branch, pr.Base, Count(CheckState.Failed), Count(CheckState.Pending), Count(CheckState.Passed), pr.Reviews.Count);
            _items = pr.Checks.Where(c => c.State == CheckState.Failed)
                .Select(c => new Item(Loc.F("pr.failedCheck", c.Title), c.JobId is null ? Loc.T("pr.noLogHint") : Loc.T("pr.logHint"), true, c, null))
                .Concat(pr.Reviews.Select(r => new Item(
                    (r.Where.Length > 0 ? r.Where + " · " : "") + r.Author + (r.Trusted ? "" : " " + Loc.T("pr.outsider")),
                    r.Body.ReplaceLineEndings(" ").Trim(), r.Trusted, null, r))).ToList();
        }
        ItemList.ItemsSource = _items;
        await BuildAsync();
    }

    private void OnPick(object sender, RoutedEventArgs e) => _ = BuildAsync();

    // 고른 것으로 미리보기를 만든다. 로그는 고른 검사 것만 그때 받고, 받은 것은 다시 받지 않는다.
    private async Task BuildAsync()
    {
        var ticket = ++_ticket;
        if (_pr is not { } pr)
        {
            ShowBuilt("");
            return;
        }
        var failed = new List<(PrCheck, string)>();
        foreach (var check in _items.Where(i => i.Selected).Select(i => i.Check).OfType<PrCheck>())
        {
            if (!_logs.TryGetValue(check.Link, out var log))
            {
                InfoText.Text = Loc.T("pr.loadingLog");
                log = await Task.Run(() => _log(_root, check));
                if (ticket != _ticket) return;
                _logs[check.Link] = log;
            }
            failed.Add((check, log));
        }
        ShowBuilt(pr.Compose(failed, _items.Where(i => i.Selected).Select(i => i.Comment).OfType<PrComment>().ToList()));
    }

    private void ShowBuilt(string text)
    {
        PreviewBox.Text = text;
        PreviewBox.ScrollToHome();
        UpdateSend();
    }

    private void OnDraft(object sender, RoutedEventArgs e)
    {
        _ticket++;
        foreach (var item in _items) item.Selected = false;
        ItemList.Items.Refresh();
        ShowBuilt(Loc.T("pr.draftPrompt"));
    }

    private void OnPreviewChanged(object sender, TextChangedEventArgs e) => UpdateSend();

    private void UpdateSend()
    {
        var has = PreviewBox.Text.Trim().Length > 0;
        var can = CanSend();
        SendButton.IsEnabled = has && can && !_sending;
        InfoText.Text = !has ? (_pr is not null && _items.Count == 0 ? Loc.T("pr.nothing") : "")
            : can || _sending ? Loc.T("pr.previewHint") : Loc.T("review.cannotReturn");
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        UpdateSend();
        if (!SendButton.IsEnabled) return;
        _sending = true;
        UpdateSend();
        var ok = false;
        try
        {
            ok = await Send(PreviewBox.Text);
        }
        catch (Exception ex)
        {
            AppLog.Error("PR 내용을 세션에 넣지 못함", ex);
        }
        _sending = false;
        if (ok) Close();
        else UpdateSend();
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        // 브라우저로 여는 주소는 https 만 받는다.
        if (_pr is { } pr && Uri.TryCreate(pr.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
