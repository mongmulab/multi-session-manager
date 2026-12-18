using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>언어·AI CLI 실행 파일 경로를 고르고, 저장 위치·실행 기록 위치를 보여 준다.</summary>
public partial class SettingsDialog : Window
{
    private readonly AppSettings _settings;
    private readonly List<PathRow> _rows = [];

    private sealed record PathRow(string Kind, string Name, TextBox Box, TextBlock Error);

    /// <summary>저장한 값 중 다시 시작해야 반영되는 것이 바뀌었는지.</summary>
    public bool NeedsRestart { get; private set; }

    public SettingsDialog(AppSettings settings, string storeFile)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _settings = settings;

        (settings.Language switch { "ko" => LangKo, "en" => LangEn, _ => LangAuto }).IsChecked = true;
        PathHint.Text = Loc.T("settings.pathHint");
        foreach (var cli in CliProbe.All)
            AddPathRow(cli.Kind, cli.Name, settings.PathFor(cli.Kind));
        StorePath.Text = storeFile;
        LogPath.Text = AppLog.Directory;
    }

    private void AddPathRow(string kind, string name, string? value)
    {
        var box = new TextBox { Text = value ?? "" };
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        var browse = new Button { Content = Loc.T("common.browse"), MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        var error = new TextBlock
        {
            Text = Loc.T("settings.pathMissing"), FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed,
            Foreground = (System.Windows.Media.Brush)FindResource("FailedBrush"),
        };
        browse.Click += (_, _) => Browse(name, box);

        var line = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        line.Children.Add(browse);
        line.Children.Add(box);

        AgentPaths.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 10, 0, 0) });
        AgentPaths.Children.Add(line);
        AgentPaths.Children.Add(new TextBlock
        {
            Text = Loc.F("settings.foundNow", ExecutableLocator.Find(kind) ?? Loc.T("settings.notFound")),
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
            Foreground = (System.Windows.Media.Brush)FindResource("SubtleTextBrush"),
        });
        AgentPaths.Children.Add(error);
        _rows.Add(new PathRow(kind, name, box, error));
    }

    private string ChosenLanguage => LangKo.IsChecked == true ? "ko" : LangEn.IsChecked == true ? "en" : Loc.Auto;

    private void Browse(string name, TextBox box)
    {
        var dialog = new OpenFileDialog { Title = Loc.F("settings.pickExecutable", name), Filter = "(*.exe;*.cmd)|*.exe;*.cmd|*.*|*.*" };
        if (AppSettings.NormalizePath(box.Text) is { } current && Directory.Exists(Path.GetDirectoryName(current)))
            dialog.InitialDirectory = Path.GetDirectoryName(current);
        if (dialog.ShowDialog(this) == true)
            box.Text = dialog.FileName;
    }

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppLog.Directory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppLog.Directory}\"") { UseShellExecute = true });
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var paths = new Dictionary<string, string?>();
        PathRow? firstBad = null;
        foreach (var row in _rows)
        {
            var path = AppSettings.NormalizePath(row.Box.Text);
            var bad = path is not null && !File.Exists(path);
            row.Error.Visibility = bad ? Visibility.Visible : Visibility.Collapsed;
            if (bad) firstBad ??= row;
            paths[row.Kind] = path;
        }
        if (firstBad is not null)
        {
            firstBad.Box.Focus();
            return;
        }

        NeedsRestart = ChosenLanguage != _settings.Language
                       || paths.Any(p => !string.Equals(p.Value, _settings.PathFor(p.Key), StringComparison.OrdinalIgnoreCase));
        foreach (var (kind, path) in paths)
            _settings.SetPath(kind, path);
        _settings.Language = ChosenLanguage;
        DialogResult = true;
    }
}
