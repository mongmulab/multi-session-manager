using System.Diagnostics;
using System.Windows;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>
/// 피드백 창. 보낼 본문을 그대로 미리 보여 주고, GitHub 새 이슈 화면을 브라우저로 연다.
/// 앱이 스스로 무엇을 보내지는 않는다.
/// </summary>
public partial class FeedbackDialog : Window
{
    private readonly string _environment;
    private readonly string? _log;

    public FeedbackDialog(string appVersion, IReadOnlyList<CliInfo> clis)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _environment = FeedbackReport.Redact(FeedbackReport.Environment(appVersion, clis));
        var tail = FeedbackReport.TailLog(AppLog.TodayFile, FeedbackReport.LogLines);
        _log = tail is null ? null : FeedbackReport.Redact(tail);
        LogCheck.Content = Loc.F("feedback.includeLog", FeedbackReport.LogLines);
        Refresh();
        Loaded += (_, _) => SubjectBox.Focus();
    }

    private FeedbackReport.Input Current => new(
        BugRadio.IsChecked == true,
        SubjectBox.Text,
        DescriptionBox.Text,
        EnvCheck.IsChecked == true ? _environment : null,
        LogCheck.IsChecked == true ? _log ?? Loc.T("feedback.noLog") : null);

    private string FullText(FeedbackReport.Input input) => FeedbackReport.Title(input) + "\n\n" + FeedbackReport.Body(input);

    private void Refresh()
    {
        if (Preview is null) return; // InitializeComponent 도중에 불린 경우
        Preview.Text = FullText(Current);
        Notice.Text = "";
    }

    private void OnChanged(object sender, RoutedEventArgs e) => Refresh();

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(FullText(Current));
        Notice.Text = Loc.T("feedback.copied");
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        var input = Current;
        if (string.IsNullOrWhiteSpace(input.Title))
        {
            Notice.Text = Loc.T("feedback.needSubject");
            SubjectBox.Focus();
            return;
        }
        var body = FeedbackReport.Body(input);
        var (url, truncated) = FeedbackReport.IssueUrl(FeedbackReport.Title(input), body);
        if (truncated)
            Clipboard.SetText(body);
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        AppLog.Info($"피드백 이슈 화면 열기 · 본문 {body.Length}자{(truncated ? " · 잘림(클립보드)" : "")}");
        DialogResult = true;
    }
}
