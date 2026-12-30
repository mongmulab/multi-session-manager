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
        foreach (var n in Usage.UsageGuard.Choices) UsageLimitBox.Items.Add(n == 0 ? Loc.T("usage.limit.off") : n + "%");
        UsageLimitBox.SelectedIndex = Math.Max(0, Array.IndexOf(Usage.UsageGuard.Choices, Usage.UsageGuard.Choices.LastOrDefault(n => n <= settings.UsageLimitPercent)));
        TrayMinBox.IsChecked = settings.MinimizeToTray;
        TrayCloseBox.IsChecked = settings.CloseToTray;
        NotifyBox.IsChecked = settings.Notify;
        NotifyDoneBox.IsChecked = settings.NotifyDone;
        UpdateNotifyRows();
        LoadDelegate(settings.Delegate);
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

    // ── 다른 에이전트에게 맡기기 ──

    private readonly List<Delegation.DelegateRepo> _repos = [];

    private static readonly string[] SeverityNames = ["high", "medium", "low"];
    private static readonly string[] RepoModeNames = ["manual", "semi", "auto"];

    private void LoadDelegate(Delegation.DelegateOptions o)
    {
        (Delegation.DelegatePolicy.Parse(o.Mode) switch
        {
            Delegation.DelegateMode.Off => DelegateOff,
            Delegation.DelegateMode.Semi => DelegateSemi,
            _ => DelegateManual,
        }).IsChecked = true;
        foreach (var name in Delegation.Reviewers.All) ReviewerBox.Items.Add(name switch
        {
            Delegation.Reviewers.Agy => Loc.T("dset.reviewer.agy"),
            Delegation.Reviewers.Claude => Loc.T("dset.reviewer.claude"),
            Delegation.Reviewers.Both => Loc.T("dset.reviewer.both"),
            Delegation.Reviewers.CodexClaude => Loc.T("dset.reviewer.codexClaude"),
            Delegation.Reviewers.AgyClaude => Loc.T("dset.reviewer.agyClaude"),
            Delegation.Reviewers.Every => Loc.T("dset.reviewer.all"),
            _ => Loc.T("dset.reviewer.codex"),
        });
        ReviewerBox.SelectedIndex = Math.Max(0, Array.IndexOf(Delegation.Reviewers.All, Delegation.Reviewers.Normalize(o.Reviewer)));
        ReviewTimeoutBox.Text = o.ReviewTimeoutMinutes.ToString();
        foreach (var name in SeverityNames) MinSeverityBox.Items.Add(name switch { "high" => Loc.T("dset.severity.high"), "low" => Loc.T("dset.severity.low"), _ => Loc.T("dset.severity.medium") });
        MinSeverityBox.SelectedIndex = Array.IndexOf(SeverityNames, o.MinSeverity) is var i and >= 0 ? i : 1;
        MaxCharsBox.Text = o.MaxReturnChars.ToString();
        StartDelayBox.Text = o.StartDelaySeconds.ToString();
        DelegateExtraBox.Text = o.ExtraInstructions;
        for (var n = 1; n <= Delegation.DelegateOptions.MaxRoundsLimit; n++) MaxRoundsBox.Items.Add(Loc.F("dset.rounds", n));
        MaxRoundsBox.SelectedIndex = Math.Clamp(o.AutoMaxRounds, 1, Delegation.DelegateOptions.MaxRoundsLimit) - 1;
        AutoTimeBox.Text = o.AutoTimeLimitMinutes.ToString();
        StopRepeatBox.IsChecked = o.AutoStopOnRepeat;
        StopFailureBox.IsChecked = o.AutoStopOnFailure;
        StopInputBox.IsChecked = o.AutoStopOnInput;
        ConfirmReturnBox.IsChecked = o.AutoConfirmReturn;
        AgentToolBox.IsChecked = o.AgentTool;
        AgentConfirmBox.IsChecked = o.AgentToolConfirm;
        foreach (var n in AgentPerHourChoices) AgentPerHourBox.Items.Add(n.ToString());
        AgentPerHourBox.SelectedIndex = Array.IndexOf(AgentPerHourChoices, AgentPerHourChoices.LastOrDefault(n => n <= o.AgentMaxPerHour, 1));
        OnAgentToolChanged(this, new RoutedEventArgs());
        SessionToolBox.IsChecked = o.SessionTool;
        SessionConfirmBox.IsChecked = o.SessionToolConfirm;
        BoardWorktreesBox.IsChecked = o.BoardWorktrees;
        for (var n = 0; n <= Delegation.DelegateOptions.BoardVerifyRetriesLimit; n++) VerifyRetriesBox.Items.Add(n.ToString());
        VerifyRetriesBox.SelectedIndex = Math.Clamp(o.BoardVerifyRetries, 0, Delegation.DelegateOptions.BoardVerifyRetriesLimit);
        foreach (var n in VerifyTimeoutChoices) VerifyTimeoutBox.Items.Add(n.ToString());
        VerifyTimeoutBox.SelectedIndex = Array.IndexOf(VerifyTimeoutChoices, VerifyTimeoutChoices.LastOrDefault(n => n <= o.BoardVerifyTimeoutMinutes, 1));
        foreach (var n in TokenLimitChoices) TokenLimitBox.Items.Add(n == 0 ? Loc.T("dset.boardTokenLimitOff") : n.ToString("N0"));
        TokenLimitBox.SelectedIndex = Array.IndexOf(TokenLimitChoices, TokenLimitChoices.LastOrDefault(n => n <= o.BoardTokenLimit, 0));
        foreach (var n in SessionPerHourChoices) SessionPerHourBox.Items.Add(n.ToString());
        SessionPerHourBox.SelectedIndex = Array.IndexOf(SessionPerHourChoices, SessionPerHourChoices.LastOrDefault(n => n <= o.SessionMaxPerHour, 1));
        OnSessionToolChanged(this, new RoutedEventArgs());
        _repos.AddRange(o.Repos.Select(r => new Delegation.DelegateRepo { Path = r.Path, MaxMode = r.MaxMode }));
        ShowRepos();
        UpdateDelegateRows();
    }

    private void OnDelegateModeChanged(object sender, RoutedEventArgs e) => UpdateDelegateRows();

    private void UpdateDelegateRows()
    {
        if (DelegateDetails is null) return; // InitializeComponent 중
        DelegateDetails.IsEnabled = DelegateOff.IsChecked != true;
        DelegateModeHint.Text = Loc.T(DelegateOff.IsChecked == true ? "dset.modeOffHint" : DelegateSemi.IsChecked == true ? "dset.modeSemiHint" : "dset.modeManualHint");
    }

    private void ShowRepos()
    {
        RepoRows.Children.Clear();
        if (_repos.Count == 0)
        {
            RepoRows.Children.Add(new TextBlock { Text = Loc.T("dset.reposEmpty"), Foreground = (Brush)FindResource("SubtleTextBrush"), FontSize = 11 });
            return;
        }
        foreach (var repo in _repos)
        {
            var remove = new Button { Content = Loc.T("settings.presetRemove"), MinWidth = 60, Margin = new Thickness(8, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(remove, $"{Loc.T("settings.presetRemove")} {repo.Path}");
            remove.Click += (_, _) =>
            {
                _repos.Remove(repo);
                ShowRepos();
            };
            var mode = new ComboBox { Width = 96, Margin = new Thickness(8, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(mode, $"{Loc.T("dset.repoMax")} {repo.Path}");
            foreach (var name in RepoModeNames) mode.Items.Add(Delegation.Delegator.ModeLabel(name));
            mode.SelectedIndex = Math.Max(0, Array.IndexOf(RepoModeNames, repo.MaxMode));
            mode.SelectionChanged += (_, _) => repo.MaxMode = RepoModeNames[Math.Max(0, mode.SelectedIndex)];
            mode.ToolTip = Loc.T("dset.repoMax");
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(mode, Dock.Right);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            row.Children.Add(remove);
            row.Children.Add(mode);
            row.Children.Add(new TextBlock { Text = repo.Path, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = repo.Path });
            RepoRows.Children.Add(row);
        }
    }

    private void OnAddRepo(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("dset.addRepo") };
        if (dialog.ShowDialog(this) != true) return;
        var key = Git.GitDiff.MainRepository(dialog.FolderName);
        RepoError.Visibility = key is null ? Visibility.Visible : Visibility.Collapsed;
        if (key is null)
        {
            RepoError.Text = Loc.T("worktree.notRepo");
            return;
        }
        if (Delegation.DelegatePolicy.FindRepo(_repos, key) is null)
            _repos.Add(new Delegation.DelegateRepo { Path = key, MaxMode = "auto" });
        ShowRepos();
    }

    private static bool TryInt(TextBox box, int min, int max, out int value)
    {
        var ok = int.TryParse(box.Text.Trim(), out value) && value >= min && value <= max;
        if (ok) box.ClearValue(Control.BorderBrushProperty); else box.BorderBrush = Brushes.IndianRed;
        if (!ok) box.Focus();
        return ok;
    }

    private static readonly int[] AgentPerHourChoices = [1, 2, 3, 5, 10, 20];
    private static readonly int[] SessionPerHourChoices = [1, 3, 5, 10, 20, 50];
    private static readonly int[] VerifyTimeoutChoices = [1, 3, 5, 10, 20, 30, 60];
    private static readonly long[] TokenLimitChoices = [0, 100_000, 200_000, 500_000, 1_000_000, 2_000_000, 5_000_000];

    private void OnSessionToolChanged(object sender, RoutedEventArgs e)
    {
        if (SessionToolDetails is null) return;
        SessionToolDetails.IsEnabled = SessionToolBox.IsChecked == true;
        SessionToolDetails.Opacity = SessionToolDetails.IsEnabled ? 1 : 0.5;
    }

    private void OnAgentToolChanged(object sender, RoutedEventArgs e)
    {
        if (AgentToolDetails is null) return;
        AgentToolDetails.IsEnabled = AgentToolBox.IsChecked == true;
        AgentToolDetails.Opacity = AgentToolDetails.IsEnabled ? 1 : 0.5;
    }

    // 고른 리뷰어마다 실행 파일을 찾았는지 보인다. 못 찾은 것이 있으면 강조한다.
    private void OnReviewerChanged(object sender, SelectionChangedEventArgs e)
    {
        var name = Delegation.Reviewers.All[Math.Max(0, ReviewerBox.SelectedIndex)];
        var lines = new List<string>();
        var missing = false;
        void Add(string display, string? path)
        {
            missing |= path is null;
            lines.Add(path is null ? Loc.F("dset.reviewerMissing", display) : Loc.F("dset.reviewer", display, path));
        }
        var kinds = Delegation.Reviewers.Kinds(name);
        foreach (var kind in kinds) Add(Delegation.Reviewers.DisplayName(kind), Delegation.Reviewers.Locate(kind, _settings));
        if (kinds.Contains(Delegation.Reviewers.Claude)) lines.Add(Loc.T("dset.reviewerClaude"));
        if (kinds.Count > 1) lines.Add(Loc.F("dset.reviewerMany", kinds.Count));
        ReviewerInfo.Text = string.Join("\n", lines);
        ReviewerInfo.Foreground = (Brush)FindResource(missing ? "NeedsInputBrush" : "SubtleTextBrush");
    }

    private bool ReadDelegate(out Delegation.DelegateOptions options)
    {
        options = new Delegation.DelegateOptions();
        if (!TryInt(ReviewTimeoutBox, 1, 60, out var timeout) || !TryInt(MaxCharsBox, 1000, 30000, out var chars)
            || !TryInt(StartDelayBox, 0, 60, out var delay) || !TryInt(AutoTimeBox, 5, 240, out var limit))
            return false;
        options.Mode = DelegateOff.IsChecked == true ? "off" : DelegateSemi.IsChecked == true ? "semi" : "manual";
        options.Reviewer = Delegation.Reviewers.All[Math.Max(0, ReviewerBox.SelectedIndex)];
        options.ReviewTimeoutMinutes = timeout;
        options.MinSeverity = SeverityNames[Math.Max(0, MinSeverityBox.SelectedIndex)];
        options.MaxReturnChars = chars;
        options.StartDelaySeconds = delay;
        options.ExtraInstructions = DelegateExtraBox.Text.Trim();
        options.AutoMaxRounds = MaxRoundsBox.SelectedIndex + 1;
        options.AutoTimeLimitMinutes = limit;
        options.AutoStopOnRepeat = StopRepeatBox.IsChecked == true;
        options.AutoStopOnFailure = StopFailureBox.IsChecked == true;
        options.AutoStopOnInput = StopInputBox.IsChecked == true;
        options.AutoConfirmReturn = ConfirmReturnBox.IsChecked == true;
        options.AgentTool = AgentToolBox.IsChecked == true;
        options.AgentToolConfirm = AgentConfirmBox.IsChecked == true;
        options.AgentMaxPerHour = AgentPerHourChoices[Math.Max(0, AgentPerHourBox.SelectedIndex)];
        options.SessionTool = SessionToolBox.IsChecked == true;
        options.SessionToolConfirm = SessionConfirmBox.IsChecked == true;
        options.BoardWorktrees = BoardWorktreesBox.IsChecked == true;
        options.BoardVerifyRetries = Math.Max(0, VerifyRetriesBox.SelectedIndex);
        options.BoardVerifyTimeoutMinutes = VerifyTimeoutChoices[Math.Max(0, VerifyTimeoutBox.SelectedIndex)];
        options.BoardTokenLimit = TokenLimitChoices[Math.Max(0, TokenLimitBox.SelectedIndex)];
        options.SessionMaxPerHour = SessionPerHourChoices[Math.Max(0, SessionPerHourBox.SelectedIndex)];
        options.Repos = _repos.ToList();
        // 검증 명령은 작업판 창에서 정한다. 여기서는 그대로 이어 간다.
        options.BoardVerify = _settings.Delegate.BoardVerify.ToList();
        options.Normalize();
        return true;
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
        if (!ReadDelegate(out var delegateOptions)) return;
        _settings.Delegate = delegateOptions;
        _settings.Presets = _presets;
        _settings.CheckForUpdates = UpdateBox.IsChecked == true;
        _settings.AgyPlugin = AgyPluginBox.IsChecked == true;
        _settings.ShowUsage = UsageBox.IsChecked == true;
        _settings.UsageLimitPercent = Usage.UsageGuard.Choices[Math.Max(0, UsageLimitBox.SelectedIndex)];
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
