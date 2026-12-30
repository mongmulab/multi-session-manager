using System.IO;
using System.Diagnostics;
using System.Windows;
using MultiSessionManager.Localization;
using MultiSessionManager.Messaging;

namespace MultiSessionManager;

/// <summary>
/// Slack 연결 설정: 만드는 법 · 토큰 둘 · 멤버 ID · 알림 조건 · 연결 시험.
/// 토큰 칸은 비워 두면 저장된 값을 그대로 쓴다(저장된 토큰은 창에 다시 보이지 않는다).
/// </summary>
public partial class SlackDialog : Window
{
    private const string AppsUrl = "https://api.slack.com/apps?new_app=1";

    private readonly SlackOptions _options;
    private readonly SlackApi _api;
    private readonly MainWindow? _main;
    private bool _forgotten;

    public SlackDialog(SlackOptions options, SlackApi api, MainWindow? main)
    {
        InitializeComponent();
        _options = options;
        _api = api;
        _main = main;
        EnabledBox.IsChecked = options.Enabled;
        UserIdBox.Text = options.UserId ?? "";
        NotifyDoneBox.IsChecked = options.NotifyDone;
        NotifyBoardBox.IsChecked = options.NotifyBoard;
        WhenLookingBox.IsChecked = options.WhenLooking;
        AllowInputBox.IsChecked = options.AllowInput;
        ButtonsBox.IsChecked = options.Buttons;
        ShowSaved();
        ShowState();
        if (main is not null)
        {
            main.SlackStateChanged += ShowState;
            Closed += (_, _) => main.SlackStateChanged -= ShowState;
        }
    }

    private void ShowSaved()
    {
        var app = !_forgotten && CredentialStore.Read(SlackOptions.AppTokenKey) is { Length: > 0 };
        var bot = !_forgotten && CredentialStore.Read(SlackOptions.BotTokenKey) is { Length: > 0 };
        AppTokenState.Text = Loc.T(app ? "slack.tokenSaved" : "slack.tokenNone");
        BotTokenState.Text = Loc.T(bot ? "slack.tokenSaved" : "slack.tokenNone");
    }

    private void ShowState()
    {
        var state = _main?.SlackState ?? SlackState.Off;
        StateText.Text = Loc.T(state switch
            {
                SlackState.Connecting => "slack.state.connecting",
                SlackState.Connected => "slack.state.connected",
                SlackState.Retrying => "slack.state.retrying",
                SlackState.Failed => "slack.state.failed",
                _ => "slack.state.off",
            })
            + (state is SlackState.Failed or SlackState.Retrying && _main?.SlackError is { } e ? $" ({e})" : "");
    }

    // 칸에 새로 넣은 값, 없으면 저장된 값.
    private string? AppToken() => AppTokenBox.Password.Trim() is { Length: > 0 } v ? v : _forgotten ? null : CredentialStore.Read(SlackOptions.AppTokenKey);
    private string? BotToken() => BotTokenBox.Password.Trim() is { Length: > 0 } v ? v : _forgotten ? null : CredentialStore.Read(SlackOptions.BotTokenKey);

    private string? Validate()
    {
        if (AppTokenBox.Password.Trim() is { Length: > 0 } a && !SlackOptions.IsAppToken(a)) return Loc.T("slack.badAppToken");
        if (BotTokenBox.Password.Trim() is { Length: > 0 } b && !SlackOptions.IsBotToken(b)) return Loc.T("slack.badBotToken");
        if (UserIdBox.Text.Trim() is { Length: > 0 } u && !SlackOptions.IsUserId(u)) return Loc.T("slack.badUserId");
        if (EnabledBox.IsChecked != true) return null;
        if (!SlackOptions.IsAppToken(AppToken())) return Loc.T("slack.needAppToken");
        if (!SlackOptions.IsBotToken(BotToken())) return Loc.T("slack.needBotToken");
        if (!SlackOptions.IsUserId(UserIdBox.Text)) return Loc.T("slack.needUserId");
        return null;
    }

    private void ShowError(string? message)
    {
        Error.Text = message ?? "";
        Error.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnOpenApps(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(AppsUrl) { UseShellExecute = true });

    private void OnCopyManifest(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(SlackOptions.Manifest);
            CopyNote.Text = Loc.T("slack.manifestCopied");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            CopyNote.Text = Loc.T("slack.manifestCopyFailed");
        }
        CopyNote.Visibility = Visibility.Visible;
    }

    /// <summary>토큰 · 멤버 ID 로 실제로 붙어 본다: 봇 토큰 확인, 연결 주소 받기, 그 사람에게 시험 메시지.</summary>
    private async void OnTest(object sender, RoutedEventArgs e)
    {
        var before = EnabledBox.IsChecked;
        EnabledBox.IsChecked = true;
        var error = Validate();
        EnabledBox.IsChecked = before;
        ShowError(error);
        if (error is not null) return;
        TestButton.IsEnabled = false;
        TestResult.Visibility = Visibility.Visible;
        TestResult.Text = Loc.T("slack.testing");
        try
        {
            var ct = CancellationToken.None;
            var auth = await _api.AuthTestAsync(BotToken()!.Trim(), ct);
            if (!auth.Ok) { TestResult.Text = Loc.F("slack.testBotFailed", auth.Error ?? ""); return; }
            var open = await _api.OpenConnectionAsync(AppToken()!.Trim(), ct);
            if (!open.Ok) { TestResult.Text = Loc.F("slack.testAppFailed", open.Error ?? ""); return; }
            var dm = await _api.OpenDirectAsync(BotToken()!.Trim(), UserIdBox.Text.Trim(), ct);
            if (!dm.Ok || dm.Get("id") is not { } channel) { TestResult.Text = Loc.F("slack.testDmFailed", dm.Error ?? ""); return; }
            var post = await _api.PostAsync(BotToken()!.Trim(), channel, Loc.T("slack.testMessage"), ct);
            TestResult.Text = post.Ok ? Loc.F("slack.testOk", auth.Get("team") ?? "", auth.Get("user") ?? "") : Loc.F("slack.testDmFailed", post.Error ?? "");
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void OnForget(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDialog.Ask(this, Loc.T("slack.forgetTitle"), Loc.T("slack.forgetHeading"), Loc.T("slack.forgetBody"), Loc.T("slack.forgetOk"))) return;
        _forgotten = true;
        AppTokenBox.Clear();
        BotTokenBox.Clear();
        EnabledBox.IsChecked = false;
        ShowSaved();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var error = Validate();
        ShowError(error);
        if (error is not null) return;
        try
        {
            if (_forgotten)
            {
                CredentialStore.Delete(SlackOptions.AppTokenKey);
                CredentialStore.Delete(SlackOptions.BotTokenKey);
            }
            if (AppTokenBox.Password.Trim() is { Length: > 0 } a) CredentialStore.Write(SlackOptions.AppTokenKey, a);
            if (BotTokenBox.Password.Trim() is { Length: > 0 } b) CredentialStore.Write(SlackOptions.BotTokenKey, b);
        }
        catch (IOException ex)
        {
            ShowError(ex.Message);
            return;
        }
        _options.Enabled = EnabledBox.IsChecked == true;
        _options.UserId = UserIdBox.Text.Trim();
        _options.NotifyDone = NotifyDoneBox.IsChecked == true;
        _options.NotifyBoard = NotifyBoardBox.IsChecked == true;
        _options.WhenLooking = WhenLookingBox.IsChecked == true;
        _options.AllowInput = AllowInputBox.IsChecked == true;
        _options.Buttons = ButtonsBox.IsChecked == true;
        _options.Normalize();
        DialogResult = true;
    }
}
