using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>언어·Claude 실행 파일 경로를 고르고, 저장 위치·실행 기록 위치를 보여 준다.</summary>
public partial class SettingsDialog : Window
{
    private readonly AppSettings _settings;

    /// <summary>저장한 값 중 다시 시작해야 반영되는 것이 바뀌었는지.</summary>
    public bool NeedsRestart { get; private set; }

    public SettingsDialog(AppSettings settings, string storeFile)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _settings = settings;

        (settings.Language switch { "ko" => LangKo, "en" => LangEn, _ => LangAuto }).IsChecked = true;
        ClaudePathBox.Text = settings.ClaudePath ?? "";
        ClaudePathHint.Text = Loc.F("settings.claudePathHint", ExecutableLocator.Find("claude") ?? Loc.T("settings.notFound"));
        StorePath.Text = storeFile;
        LogPath.Text = AppLog.Directory;
    }

    private string ChosenLanguage => LangKo.IsChecked == true ? "ko" : LangEn.IsChecked == true ? "en" : Loc.Auto;

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = Loc.T("settings.pickClaude"), Filter = "claude (*.exe;*.cmd)|*.exe;*.cmd|*.*|*.*" };
        if (AppSettings.NormalizePath(ClaudePathBox.Text) is { } current && Directory.Exists(Path.GetDirectoryName(current)))
            dialog.InitialDirectory = Path.GetDirectoryName(current);
        if (dialog.ShowDialog(this) == true)
            ClaudePathBox.Text = dialog.FileName;
    }

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppLog.Directory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppLog.Directory}\"") { UseShellExecute = true });
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var path = AppSettings.NormalizePath(ClaudePathBox.Text);
        if (path is not null && !File.Exists(path))
        {
            ClaudePathError.Visibility = Visibility.Visible;
            ClaudePathBox.Focus();
            return;
        }

        NeedsRestart = !string.Equals(path, _settings.ClaudePath, StringComparison.OrdinalIgnoreCase)
                       || ChosenLanguage != _settings.Language;
        _settings.ClaudePath = path;
        _settings.Language = ChosenLanguage;
        DialogResult = true;
    }
}
