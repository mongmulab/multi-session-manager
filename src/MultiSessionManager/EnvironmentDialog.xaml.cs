using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>
/// 첫 실행 안내 겸 환경 점검. claude · codex · gemini 가 있는지와 버전을 보여 주고,
/// 없으면 설치 안내로 보낸다. 점검은 창을 띄운 뒤 뒤에서 한다(--version 이 몇 초 걸리는 CLI 가 있다).
/// </summary>
public partial class EnvironmentDialog : Window
{
    private readonly Func<string, string?>? _configuredPath;

    /// <summary>사용자가 [설정 열기] 로 닫았는지.</summary>
    public bool OpenSettings { get; private set; }

    /// <summary>마지막 점검 결과. 피드백의 환경 정보에 다시 쓴다.</summary>
    public IReadOnlyList<CliInfo>? Result { get; private set; }

    public EnvironmentDialog(bool welcome, Func<string, string?>? configuredPath)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _configuredPath = configuredPath;
        Heading.Text = Loc.T(welcome ? "env.welcomeHeading" : "env.heading");
        OkButton.Content = Loc.T(welcome ? "env.start" : "common.close");
        Loaded += async (_, _) => await ProbeAsync();
    }

    private sealed record Row(string Name, string Support, string State, string? Path, Brush Dot, string InstallUrl, Visibility InstallVisibility)
    {
        // 화면 읽기 프로그램이 행 이름으로 읽는 값. 기본(record 의 모든 필드)은 읽을 수 없는 글이 된다.
        public override string ToString() => $"{Name} · {Support} · {State}";
    }

    private async Task ProbeAsync()
    {
        RecheckButton.IsEnabled = false;
        Rows.ItemsSource = CliProbe.All.Select(k => new Row(k.Name, SupportText(k.Supported), Loc.T("env.checking"), null,
            (Brush)FindResource("IdleDotBrush"), k.InstallUrl, Visibility.Collapsed)).ToList();

        ShowResult(await CliProbe.ProbeAllAsync(_configuredPath));
        RecheckButton.IsEnabled = true;
        AppLog.Info("환경 점검 " + string.Join(" · ", Result!.Select(c => $"{c.Kind}={(c.Found ? c.Version ?? "?" : "-")}")));
    }

    /// <summary>점검 결과를 그린다. 화면 미리 보기 시험도 이것으로 꾸민 결과를 넣는다.</summary>
    internal void ShowResult(IReadOnlyList<CliInfo> result)
    {
        Result = result;
        Rows.ItemsSource = Result.Select(c => new Row(
            c.Name,
            SupportText(c.Supported),
            !c.Found ? Loc.T("env.missing") : c.Version is { } v ? $"{Loc.T("env.found")} · {v}" : Loc.T("env.foundNoVersion"),
            c.Path,
            (Brush)FindResource(c.Found ? "WaitingBrush" : c.Supported ? "FailedBrush" : "IdleDotBrush"),
            c.InstallUrl,
            c.Found ? Visibility.Collapsed : Visibility.Visible)).ToList();
        // 셋 중 하나라도 있으면 세션을 열 수 있다.
        Warning.Visibility = Result.Any(c => c.Found) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string SupportText(bool supported) => Loc.T(supported ? "env.supported" : "env.planned");

    private async void OnRecheck(object sender, RoutedEventArgs e) => await ProbeAsync();

    private void OnInstall(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url })
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        OpenSettings = true;
        DialogResult = true;
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
