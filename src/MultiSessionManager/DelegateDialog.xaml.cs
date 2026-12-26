using System.Windows;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>리뷰를 맡기기 전 확인 창. 허락받지 않은 저장소 · 비밀값 의심이 있으면 따로 체크해야 시작할 수 있다.</summary>
public partial class DelegateDialog : Window
{
    private readonly Preparation _prep;

    /// <summary>사용자가 이번에 외부 전송을 허락했는지(설정의 목록에 넣는다).</summary>
    public bool AllowedNow => _prep.Allowed is null && AllowBox.IsChecked == true;

    public string ExtraInstructions => ExtraBox.Text.Trim();

    /// <param name="byAgent">세션 안의 에이전트가 MCP 도구로 요청한 것이면 true. 제목이 달라진다.</param>
    public DelegateDialog(string sessionTitle, string reviewerName, Preparation prep, string extra, bool byAgent = false)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _prep = prep;
        Heading.Text = byAgent ? Loc.F("delegate.headingAgent", sessionTitle) : Loc.F("delegate.heading", sessionTitle);
        ReviewerText.Text = Loc.F("delegate.reviewerValue", reviewerName);
        RepoText.Text = prep.RepoKey ?? "";
        ChangeText.Text = Loc.F("delegate.changeValue", prep.Files, prep.Diff.Length.ToString("N0"))
                          + (prep.Truncated ? " " + Loc.T("delegate.truncated") : "");
        if (prep.Allowed is null)
        {
            AllowPanel.Visibility = Visibility.Visible;
            AllowBox.Content = Loc.F("delegate.allowConfirm", reviewerName);
        }
        if (prep.Secrets.Count > 0)
        {
            SecretPanel.Visibility = Visibility.Visible;
            SecretList.Text = string.Join("\n", prep.Secrets.Take(12).Select(s => s.Line > 0 ? $"{s.File}:{s.Line}  ({s.Kind})" : $"{s.File}  ({s.Kind})"))
                              + (prep.Secrets.Count > 12 ? $"\n… +{prep.Secrets.Count - 12}" : "");
        }
        ExtraBox.Text = extra;
        UpdateStart();
    }

    private void UpdateStart() =>
        StartButton.IsEnabled = (_prep.Allowed is not null || AllowBox.IsChecked == true)
                                && (_prep.Secrets.Count == 0 || SecretBox.IsChecked == true);

    private void OnCheck(object sender, RoutedEventArgs e) => UpdateStart();

    private void OnStart(object sender, RoutedEventArgs e)
    {
        if (!StartButton.IsEnabled) return;
        DialogResult = true;
    }
}
