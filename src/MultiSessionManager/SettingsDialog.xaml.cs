using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>언어·AI CLI 실행 파일 경로를 고르고, 저장 위치·실행 기록 위치를 보여 준다.</summary>
public partial class SettingsDialog : Window
{
    private readonly AppSettings _settings;
    private readonly List<PathRow> _rows = [];
    private readonly List<Sessions.SessionPreset> _presets;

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
        UpdateBox.IsChecked = settings.CheckForUpdates;
        AgyPluginBox.IsChecked = settings.AgyPlugin;
        UsageBox.IsChecked = settings.ShowUsage;
        TrayMinBox.IsChecked = settings.MinimizeToTray;
        TrayCloseBox.IsChecked = settings.CloseToTray;
        NotifyBox.IsChecked = settings.Notify;
        NotifyDoneBox.IsChecked = settings.NotifyDone;
        UpdateNotifyRows();
        AgyPluginHint.Text = Loc.F("agyPlugin.hint", Agents.AgyPlugin.DefaultDirectory());
        _presets = settings.Presets.ToList();
        ShowPresets();
        VaultPathBox.Text = settings.VaultPath ?? "";
        (Vault.VaultOptions.ParseMode(settings.VaultMode) switch
        {
            Vault.VaultMode.ReadOnly => VaultReadOnly,
            Vault.VaultMode.Inbox => VaultInbox,
            Vault.VaultMode.ReadWrite => VaultReadWrite,
            _ => VaultOff,
        }).IsChecked = true;
        VaultInboxBox.Text = string.IsNullOrWhiteSpace(settings.VaultInbox) ? Vault.VaultOptions.DefaultInbox : settings.VaultInbox;
        VaultSnapshotBox.IsChecked = settings.VaultSnapshot;
        UpdateVaultRows();
        StorePath.Text = storeFile;
        LogPath.Text = AppLog.Directory;
    }

    // 알림을 끄면 "작업 완료도" 는 뜻이 없다.
    private void UpdateNotifyRows() => NotifyDoneBox.IsEnabled = NotifyBox.IsChecked == true;

    private void OnNotifyChanged(object sender, RoutedEventArgs e) => UpdateNotifyRows();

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

    private Vault.VaultMode ChosenVaultMode =>
        VaultReadOnly.IsChecked == true ? Vault.VaultMode.ReadOnly
        : VaultInbox.IsChecked == true ? Vault.VaultMode.Inbox
        : VaultReadWrite.IsChecked == true ? Vault.VaultMode.ReadWrite
        : Vault.VaultMode.Off;

    private void ShowPresets()
    {
        PresetRows.Children.Clear();
        if (_presets.Count == 0)
        {
            PresetRows.Children.Add(new TextBlock
            {
                Text = Loc.T("settings.presetsEmpty"),
                Foreground = (Brush)FindResource("SubtleTextBrush"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }
        foreach (var preset in _presets)
        {
            var remove = new Button { Content = Loc.T("settings.presetRemove"), MinWidth = 70, Margin = new Thickness(8, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(remove, $"{Loc.T("settings.presetRemove")} {preset.Name}");
            remove.Click += (_, _) =>
            {
                _presets.Remove(preset);
                ShowPresets();
            };
            DockPanel.SetDock(remove, Dock.Right);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = $"{preset.Name}  ·  {AgentRouter.ShortName(preset.Agent)}", TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = preset.Folder, Foreground = (Brush)FindResource("SubtleTextBrush"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            row.Children.Add(remove);
            row.Children.Add(text);
            PresetRows.Children.Add(row);
        }
    }

    private void OnVaultModeChanged(object sender, RoutedEventArgs e) => UpdateVaultRows();

    private void UpdateVaultRows()
    {
        if (VaultInboxRow is null) return; // InitializeComponent 중
        var mode = ChosenVaultMode;
        VaultInboxRow.IsEnabled = mode == Vault.VaultMode.Inbox;
        VaultSnapshotBox.IsEnabled = mode is Vault.VaultMode.Inbox or Vault.VaultMode.ReadWrite;
        VaultWarning.Visibility = mode == Vault.VaultMode.ReadWrite ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBrowseVault(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("vault.folder") };
        if (AppSettings.NormalizePath(VaultPathBox.Text) is { } current && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) == true)
            VaultPathBox.Text = dialog.FolderName;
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
        var vaultPath = AppSettings.NormalizePath(VaultPathBox.Text);
        var vaultMode = ChosenVaultMode;
        // 모드를 켰는데 폴더가 없으면 저장하지 않는다. 끔이면 폴더는 비어 있어도 된다.
        var vaultBad = vaultMode != Vault.VaultMode.Off && (vaultPath is null || !Directory.Exists(vaultPath));
        VaultPathError.Visibility = vaultBad ? Visibility.Visible : Visibility.Collapsed;
        if (vaultBad)
        {
            VaultPathBox.Focus();
            return;
        }
        _settings.Presets = _presets;
        _settings.CheckForUpdates = UpdateBox.IsChecked == true;
        _settings.AgyPlugin = AgyPluginBox.IsChecked == true;
        _settings.ShowUsage = UsageBox.IsChecked == true;
        _settings.MinimizeToTray = TrayMinBox.IsChecked == true;
        _settings.CloseToTray = TrayCloseBox.IsChecked == true;
        _settings.Notify = NotifyBox.IsChecked == true;
        _settings.NotifyDone = NotifyDoneBox.IsChecked == true;
        _settings.VaultPath = vaultPath;
        _settings.VaultMode = Vault.VaultOptions.ModeName(vaultMode);
        _settings.VaultInbox = string.IsNullOrWhiteSpace(VaultInboxBox.Text) ? null : VaultInboxBox.Text.Trim().Trim('/', '\\');
        _settings.VaultSnapshot = VaultSnapshotBox.IsChecked == true;

        NeedsRestart = ChosenLanguage != _settings.Language
                       || paths.Any(p => !string.Equals(p.Value, _settings.PathFor(p.Key), StringComparison.OrdinalIgnoreCase));
        foreach (var (kind, path) in paths)
            _settings.SetPath(kind, path);
        _settings.Language = ChosenLanguage;
        DialogResult = true;
    }
}
