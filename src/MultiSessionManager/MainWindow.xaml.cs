using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;
using MultiSessionManager.Palette;
using MultiSessionManager.Sessions;
using MultiSessionManager.Terminal;

namespace MultiSessionManager;

public partial class MainWindow : Window
{
    private readonly SessionManager? _manager;
    private readonly string? _startupError;
    private readonly AgentRouter _router;
    private readonly System.Windows.Threading.DispatcherTimer? _bindTimer;

    // 하단 사용량 표시(설정에서 켠다). 값은 계정 단위라 CLI 마다 하나씩 든다.
    private readonly Usage.UsageMonitor _usage = new();
    private System.Windows.Threading.DispatcherTimer? _usageTimer;
    private DateTime _agyUsageAskedAt = DateTime.MinValue;
    private bool _usagePolling;
    private bool _binding;

    // 목록 파일을 어디서 찾았는지. 상태줄 단추의 안내와 "바꾸기" 가능 여부를 정한다.
    private StoreSource _storeSource;
    private readonly TerminalBridge _bridge = new();
    private readonly Task<CoreWebView2Environment>? _webEnvironment;
    private readonly HookServer? _hooks;

    // 세션마다 xterm 이 마지막으로 알려 준 크기. 다시 시작할 때 그 크기로 띄운다.
    private readonly Dictionary<string, (int Cols, int Rows)> _sizes = [];

    // 이번 실행에서 자동으로 한 번 띄운 세션. 사용자가 멈추거나 종료된 세션은 다시 보일 때 저절로 살리지 않는다.
    private readonly HashSet<string> _autoStarted = [];

    // 칸 포커스를 따라 목록 선택을 바꿀 때, 그 선택 변경이 다시 칸 배치를 건드리지 않게 막는다.
    private bool _syncingSelection;

    // 알림 영역 아이콘과 Windows 알림. 설정에서 둘 다 끄면 만들지 않는다.
    private TrayIcon? _tray;
    // 트레이 메뉴의 "종료"·다시 시작·Windows 종료처럼 정말 닫을 때. 아니면 "닫아도 트레이로" 설정이 닫기를 숨기기로 바꾼다.
    private bool _exiting;
    // 트레이로 숨기기 전 창 상태. 다시 열 때 최대화였으면 최대화로 연다.
    private WindowState _restoreState = WindowState.Normal;
    // Claude 가 권한 확인 직전에 알려 온 도구 이름. 알림 본문에 쓰고 지운다.
    private readonly Dictionary<string, string> _details = [];
    // 다른 에이전트에게 리뷰 맡기기. CLI 가 하나도 없으면 null.
    private readonly Delegation.Delegator? _delegator;
    private readonly Delegation.SessionRelay? _relay;
    private readonly Delegation.ChainRunner? _chains;
    private readonly Delegation.TaskBoard? _taskBoard;
    private readonly Pty.ProcessJob? _delegateJob;

    public MainWindow()
    {
        AppLog.Info("창 생성 시작");
        InitializeComponent();
        AppLog.Info($"창 구성 끝 · 목록 {SessionStore.DefaultPath()}");

        var (router, claude) = AgentRouter.FromSettings(App.Settings);
        _router = router;
        AppLog.Info("쓸 수 있는 CLI: " + (router.IsEmpty ? "없음" : string.Join(", ", router.Kinds)));
        if (router.IsEmpty)
        {
            _startupError = Loc.T("main.noAgent");
        }
        else
        {
            // 브라우저 환경은 창을 그리는 동안 따로 만든다. 창이 뜨기를 기다릴 이유가 없다.
            _webEnvironment = CreateWebEnvironmentAsync();

            // 세션 상태(작업 중·입력 대기·확인 필요)는 Claude 의 Hook 으로 받는다. 받지 못해도 세션은 그대로 돈다.
            try
            {
                _hooks = new HookServer();
                _hooks.DetailReported += (id, detail) => Dispatcher.BeginInvoke(() => _details[id] = detail);
                _hooks.Received += (id, activity) => Dispatcher.BeginInvoke(() => OnHook(id, activity));
                if (claude is not null)
                {
                    claude.Hooks = _hooks;
                    claude.UsageEnabled = () => App.Settings.ShowUsage;
                }
                _hooks.StatusLineReported += (_, json) => _usage.ReportClaude(json);
                // 대화 ID 알림: agy 는 처음 묶을 때, Claude 는 /resume · /clear 로 바뀔 때 쓴다.
                _hooks.ConversationReported += (id, conversation) => Dispatcher.BeginInvoke(() => OnConversationReported(id, conversation));
                if (router.For("agy") is AgyAdapter agy)
                {
                    agy.Hooks = _hooks;
                    // 앱을 옮겼을 수 있어 켤 때마다 플러그인의 실행 파일 경로를 새로 쓴다.
                    if (App.Settings.AgyPlugin) ApplyAgyPlugin(true, quiet: true);
                }
                // 세션 안의 에이전트가 리뷰를 맡기고 다른 세션에 일을 넘기는 MCP 도구. 설정에서 켠 것만, 띄울 때마다 다시 본다.
                var hooks = _hooks;
                Func<Sessions.SessionRecord, string?> reviewUrl = s =>
                    Delegation.ReviewLaunch.UrlFor(hooks.DelegateUrlFor(s.Id), App.Settings.Delegate);
                if (claude is not null) claude.ReviewUrl = reviewUrl;
                if (router.For("codex") is CodexAdapter codexAdapter) codexAdapter.ReviewUrl = reviewUrl;
                if (router.For("agy") is AgyAdapter agyAdapter) agyAdapter.ReviewUrl = reviewUrl;
                _hooks.DelegateHandler = OnAgentDelegateRequest;
                AppLog.Info($"Hook 수신 127.0.0.1:{_hooks.Port}");
            }
            catch (Exception ex)
            {
                AppLog.Error("Hook 수신기를 열지 못했습니다. 상태 표시 없이 진행합니다", ex);
            }

            var (storeFile, storeSource) = SessionStore.Locate();
            _storeSource = storeSource;
            _manager = new SessionManager(new SessionStore(storeFile), router);
            _manager.Load();
            // 자동 반복은 앱을 다시 켜면 잇지 않는다. 세션 수준을 반자동으로 내려 둔다.
            if (_manager.Sessions.Any(s => s.Record.DelegateMode == "auto"))
            {
                foreach (var s in _manager.Sessions.Where(s => s.Record.DelegateMode == "auto")) s.Record.DelegateMode = "semi";
                _manager.Save();
            }
            try
            {
                _delegateJob = new Pty.ProcessJob();
                var job = _delegateJob;
                _delegator = new Delegation.Delegator(() => App.Settings, name => Delegation.Reviewers.Create(name, App.Settings, job));
                _delegator.Finished += OnDelegateFinished;
                _delegator.AutoStopped += OnAutoStopped;
                _delegator.ConfirmReturn += (s, job) => _ = ShowReviewResultAsync(s, job, fromAuto: true);
                _delegator.Changed += UpdateDelegateStatus;
                _delegator.ReviewerFilter = name => Usage.UsageGuard.FilterReviewers(name, kind => UsageLimitFor(kind) is not null);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                AppLog.Error("맡기기 준비 실패", ex);
            }
            var manager = _manager;
            _relay = new Delegation.SessionRelay(() => App.Settings, () => manager.Sessions.ToList(),
                s => Delegation.Delegator.CanReturn(s) && _delegator?.IsAuto(s) != true,
                (s, text) => s.PasteAndSubmitAsync(text, TimeSpan.FromMilliseconds(400)));
            _relay.Sent += (from, to, _) => SetStatus(Loc.F("relay.statusSent", from.Title, to.Title));
            _relay.LimitNote = UsageLimitNote;
            _chains = new Delegation.ChainRunner(_relay, Find) { LimitNote = UsageLimitNote };
            _taskBoard = new Delegation.TaskBoard(_relay, Delegation.TaskBoard.DefaultFile());
            _taskBoard.Changed += () => Dispatcher.BeginInvoke(UpdateBoardStatus);
            _taskBoard.Spawn = SpawnBoardWorktreeAsync;
            WireSchedules();
            WireBoardVerify(_taskBoard);
            WireBoardQueue(_taskBoard);
            WireBoardTokens(_taskBoard);
            _taskBoard.Event += e => Dispatcher.BeginInvoke(() => OnBoardEvent(e));
            Dispatcher.BeginInvoke(UpdateBoardStatus);
            _chains.StepStarted += OnChainStep;
            _chains.Finished += OnChainFinished;
            WireBridge();
            foreach (var session in _manager.Sessions)
            {
                Attach(session);
                _bridge.Create(session.Id);
                PushTitle(session);
            }
            SessionList.ItemsSource = _manager.Sessions;
            _manager.Sessions.CollectionChanged += (_, _) => UpdateSummary();
            PushLayout();

            // Codex 는 대화 ID 를 띄운 뒤에야 알 수 있다. 떠 있는 동안 가끔 기록을 보고 묶어 둔다(앱이 갑자기 꺼져도 이어 가게).
            _bindTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _bindTimer.Tick += async (_, _) =>
            {
                await BindRunningAsync();
                // 바뀐 파일 수: Hook 이 없는 CLI(agy)도 따라가도록 떠 있는 세션을 가끔 센다.
                foreach (var s in _manager.Sessions.Where(s => s.IsRunning).ToList())
                    _ = RefreshChangedAsync(s);
            };
            _bindTimer.Start();
        }

        _usage.Changed += () => Dispatcher.BeginInvoke(UpdateUsage);
        ApplyUsageSetting();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += OnStateChanged;
        if (Application.Current is { } app) app.SessionEnding += (_, _) => _exiting = true;
        Activated += (_, _) => ClearAttention();
        Deactivated += (_, _) => HideToast();
        LocationChanged += (_, _) => HideToast();
        SizeChanged += (_, _) => HideToast();
        VersionText.Text = AppVersion;
        UpdateVaultStatus();
        UpdateButtons();
        UpdateSummary();
        UpdateStoreInfo();
    }

    private static Task<CoreWebView2Environment> CreateWebEnvironmentAsync()
    {
        // WEBVIEW2_USER_DATA_FOLDER 가 있으면 그 폴더. 시험 · 실험용으로 띄운 앱이 평소 앱과 같은 브라우저 프로세스에
        // 붙지 않게 한다(붙으면 원격 디버깅 포트 같은 브라우저 인자도 무시된다).
        var userData = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiSessionManager", "WebView2");
        return CoreWebView2Environment.CreateAsync(null, userData);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        NativeWindow.UseDarkTitleBar(this);
        if (_manager?.Window is { } bounds)
            WindowPlacement.Apply(new WindowInteropHelper(this).Handle, bounds);
        ApplyTraySetting();
    }

    private PaneLayout Layout => _manager!.Layout;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppLog.Info("창 표시");
        if (_manager is null)
        {
            SetStatus(_startupError!);
            NewButton.IsEnabled = false;
            // claude 가 없으면 할 수 있는 일이 없다. 매번 환경 점검을 띄워 설치·경로 지정으로 안내한다.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            ShowEnvironment(welcome: !App.Settings.WelcomeShown);
            return;
        }

        try
        {
            var env = await _webEnvironment!;
            AppLog.Info("WebView2 환경 생성");
            await Web.EnsureCoreWebView2Async(env);
            AppLog.Info("WebView2 준비");
        }
        catch (Exception ex)
        {
            AppLog.Error("WebView2 실패", ex);
            SetStatus(Loc.F("main.webviewFailed", ex.Message));
            return;
        }

        _bridge.Connect(Web.CoreWebView2, Path.Combine(AppContext.BaseDirectory, "Web"), Loc.Language);
        OpenTestControl();
        ApplySlackSetting();

        // 첫 실행 안내는 터미널 페이지를 띄워 둔 뒤에 연다. 뒤에서 세션이 먼저 준비된다.
        if (!App.Settings.WelcomeShown && !SkipWelcome)
            ShowEnvironment(welcome: true);

        if (App.Settings.CheckForUpdates)
            _ = CheckForUpdatesAsync(manual: false);
    }

    // ── 새 버전 확인 ──────────────────────────────────────

    private Updates.UpdateChecker.Release? _update;

    private static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    /// <summary>manual 이면 결과를 상태줄에 알리고, 새 버전이 있으면 릴리스 페이지를 열지 묻는다.</summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (manual) SetStatus(Loc.T("update.checking"));
        Updates.UpdateChecker.Release? release;
        try
        {
            release = await Updates.UpdateChecker.CheckAsync(CurrentVersion);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException)
        {
            AppLog.Info("새 버전 확인 실패: " + ex.Message);
            if (manual) SetStatus(Loc.T("update.failed"));
            return;
        }
        _update = release;
        if (release is null)
        {
            UpdateStatus.Visibility = Visibility.Collapsed;
            if (manual) SetStatus(Loc.F("update.latest", AppVersion));
            return;
        }
        AppLog.Info($"새 버전 있음 {release.Tag}");
        UpdateStatus.Content = Loc.F("update.available", release.Tag);
        System.Windows.Automation.AutomationProperties.SetName(UpdateStatus, UpdateStatus.Content.ToString());
        UpdateStatus.ToolTip = release.Url;
        UpdateStatus.Visibility = Visibility.Visible;
        if (manual) OnUpdateStatus(this, new RoutedEventArgs());
    }

    private void OnUpdateStatus(object sender, RoutedEventArgs e)
    {
        if (_update is not { } release) return;
        if (ConfirmDialog.Ask(this, Loc.T("update.title"), Loc.F("update.heading2", release.Tag, AppVersion), Loc.T("update.body"), Loc.T("update.open")))
            OpenUrl(release.Url);
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppLog.Error("주소 열기 실패", ex);
        }
    }

    private void WireBridge()
    {
        _bridge.Ready += OnBridgeReady;
        _bridge.Input += (id, data) => Find(id)?.Write(data);
        _bridge.Resized += OnTerminalResized;
        _bridge.FocusRequested += OnPaneFocused;
        _bridge.Command += name =>
        {
            if (name == "new") OnNewSession(null, null);
            else if (name == "palette") OpenPalette();
            else if (name.StartsWith("layout") && int.TryParse(name[6..], out var mode)) SetLayoutMode(mode);
        };
        _bridge.PaneAction += OnPaneAction;
        _bridge.RatiosChanged += (col, row) =>
        {
            Layout.SetRatios(col, row);
            _manager!.Save();
        };
    }

    private void OnBridgeReady()
    {
        AppLog.Info("터미널 페이지 준비");
        SetStatus(_storeSource == StoreSource.ChosenMissing
            ? Loc.F("main.storeMissing", SessionStore.ReadPointer(SessionStore.PointerFile))
            : Loc.F("main.loaded", _manager!.Sessions.Count, _manager.StoreFile));
    }

    private void Attach(Session session)
    {
        session.Output += (s, text) => _bridge.QueueOutput(s.Id, text);
        session.ActivityHint += (s, activity) => Dispatcher.BeginInvoke(() => OnHook(s.Id, activity));
        session.UserTyped += s => _delegator?.OnUserInput(s);
        session.Exited += (s, code) => Dispatcher.BeginInvoke(async () =>
        {
            _bridge.ShowExit(s.Id, Loc.F("main.exited", code));
            UpdateButtons();
            await BindSafelyAsync(s);
        });
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Session.Status) or nameof(Session.StatusText) or nameof(Session.Title) or nameof(Session.NeedsAttention))
                Dispatcher.BeginInvoke(() =>
                {
                    PushTitle(session);
                    UpdateButtons();
                    UpdateSummary();
                });
        };
    }

    private async Task BindRunningAsync()
    {
        if (_manager is null || _binding) return;
        _binding = true;
        try
        {
            foreach (var session in _manager.Sessions.Where(s => s.IsRunning && _manager.NeedsBinding(s)).ToList())
                await BindSafelyAsync(session);
        }
        finally
        {
            _binding = false;
        }
    }

    private async Task BindSafelyAsync(Session session)
    {
        try
        {
            await _manager!.BindAsync(session);
        }
        catch (Exception ex)
        {
            AppLog.Error($"대화 묶기 실패 {session.Title}", ex);
        }
    }

    /// <summary>Hook 으로 대화 ID 가 오면 묶는다(agy 처음 묶기 · Claude 의 /resume · /clear 따라가기).</summary>
    private void OnConversationReported(string id, string conversation)
    {
        if (_manager is null || Find(id) is not { } session) return;
        _manager.BindReported(session, conversation);
    }

    /// <summary>agy 플러그인을 깔거나 지운다. 실패하면 설정은 그대로 두고 알린다.</summary>
    private bool ApplyAgyPlugin(bool on, bool quiet = false)
    {
        var plugin = new AgyPlugin();
        try
        {
            if (on) plugin.Install(Vault.VaultLaunch.AppExecutable);
            else plugin.Uninstall();
            AppLog.Info($"agy 플러그인 {(on ? "설치" : "제거")} {plugin.Directory}");
            if (!quiet) SetStatus(Loc.T(on ? "agyPlugin.installed" : "agyPlugin.removed"));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("agy 플러그인을 바꾸지 못했습니다", ex);
            SetStatus(Loc.F("agyPlugin.failed", ex.Message));
            return false;
        }
    }

    /// <summary>agy 세션을 처음 만들 때 한 번, 상태 표시 · vault 용 플러그인을 넣을지 묻는다.</summary>
    private void OfferAgyPlugin()
    {
        if (App.Settings.AgyPlugin || App.Settings.AgyPluginAsked) return;
        App.Settings.AgyPluginAsked = true;
        if (ConfirmDialog.Ask(this, Loc.T("agyPlugin.title"), Loc.T("agyPlugin.ask"), Loc.F("agyPlugin.body", AgyPlugin.DefaultDirectory()), Loc.T("agyPlugin.ok")))
            App.Settings.AgyPlugin = ApplyAgyPlugin(true);
        SaveSettings();
    }

    private void OnHook(string id, AgentActivity activity)
    {
        if (Find(id) is not { } session) return;
        var before = session.Activity;
        session.ReportActivity(activity);
        if (before != session.Activity) AppLog.Info($"상태 {session.Id} {before} → {session.Activity} (Hook)");
        ContestActivity(session);
        var detail = _details.Remove(id, out var d) && activity == AgentActivity.NeedsInput ? d : null;
        // 창을 안 보고 있으면(트레이에 숨었거나 다른 앱에서 일하는 중) Windows 알림을 띄운다. 같은 상태가 거듭 오면 한 번만.
        if (_tray is not null && TrayNotice.Decide(before, session.Activity, IsLooking, App.Settings.Notify, App.Settings.NotifyDone) is { } notice)
        {
            AppLog.Info($"Windows 알림 {session.Id} {notice}");
            _tray.Notify(session.Title, TrayNotice.Body(notice, detail), session.Id);
        }
        SlackOnActivity(session, before, detail);
        // 턴이 끝났다: 작업 중이던 세션에 Stop(Claude) · 턴 끝 알림(Codex) · 오류가 왔다.
        // Esc · Ctrl+C 로 끊은 턴은 앱이 상태만 바꾸고 이 길로 오지 않는다. 그래서 맡기기의 "정상 종료" 신호로 쓴다.
        if (_delegator is not null && before == AgentActivity.Working && session.Activity is AgentActivity.Waiting or AgentActivity.Failed)
            _ = _delegator.OnTurnEndedAsync(session, session.Activity == AgentActivity.Failed);
        if (_relay is not null && before == AgentActivity.Working && session.Activity is AgentActivity.Waiting or AgentActivity.Failed)
            _ = _relay.OnTurnEndedAsync(session, failed: session.Activity == AgentActivity.Failed);
        // 턴이 끝나거나 확인을 기다리면 그 사이 바뀐 파일을 다시 센다.
        if (activity is AgentActivity.Waiting or AgentActivity.NeedsInput) _ = RefreshChangedAsync(session);
        // 지금 보고 있는 세션이 아니면 표시를 남긴다. 보는 순간 지운다.
        if (activity is AgentActivity.Waiting or AgentActivity.NeedsInput or AgentActivity.Failed && !IsWatching(session))
        {
            session.NeedsAttention = true;
            // 다른 창에서 일하는 중이면 작업 표시줄 단추로 알린다.
            NativeWindow.FlashUntilFocused(this);
            // 이 창을 보고 있는데 다른 세션이 확인을 기다리면 터미널 귀퉁이에 알린다. 다른 앱 위에는 띄우지 않는다.
            if (IsLooking && activity is AgentActivity.NeedsInput or AgentActivity.Failed)
                ShowToast(session, activity);
        }
        UpdateFocusStatus();
    }

    // ── 바뀐 파일 수 ──────────────────────────────────────────────

    private readonly HashSet<string> _counting = [];

    private async Task CaptureBaselineAsync(Session session)
    {
        session.Baseline = null;
        session.ChangedFiles = 0;
        var dir = session.WorkingDirectory;
        var (root, baseline) = await Task.Run(() =>
        {
            try
            {
                var r = Git.GitWorktree.RepositoryRoot(dir);
                return (r, r is null ? null : Git.GitDiff.Snapshot(r));
            }
            catch (Exception ex)
            {
                AppLog.Info($"시작 기준을 못 찍음 {dir}: {ex.Message}");
                return (null, null);
            }
        });
        session.RepoRoot = root;
        session.Baseline = baseline;
        if (baseline is not null) AppLog.Info($"시작 기준 {session.Id} {baseline.Rev[..Math.Min(10, baseline.Rev.Length)]}");
    }

    private async Task RefreshChangedAsync(Session session)
    {
        if (session.RepoRoot is not { } root || session.Baseline is not { } baseline || !_counting.Add(session.Id)) return;
        try
        {
            var (changes, error) = await Task.Run(() => Git.GitDiff.Changes(root, baseline));
            if (error is null) session.ChangedFiles = changes.Count;
        }
        finally
        {
            _counting.Remove(session.Id);
        }
    }

    private void OnChangedClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Session session }) return;
        SessionList.SelectedItem = session;
        _ = ShowDiffAsync();
        e.Handled = true;
    }

    private bool IsWatching(Session session) => IsLooking && Layout.FocusedSessionId == session.Id;

    // 창을 보고 있는지. 최소화하거나 트레이로 숨긴 창도 WPF 는 활성으로 남겨 둘 때가 있어 셋을 다 본다.
    private bool IsLooking => IsActive && IsVisible && WindowState != WindowState.Minimized;

    // ── 알림(토스트) ──────────────────────────────────────────────

    private Session? _toastSession;
    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    private void ShowToast(Session session, AgentActivity activity)
    {
        _toastSession = session;
        var brush = (Brush)FindResource(activity == AgentActivity.Failed ? "FailedBrush" : "NeedsInputBrush");
        ToastDot.Fill = brush;
        ((Border)Toast.Child).BorderBrush = brush;
        ToastTitle.Text = session.Title;
        ToastBody.Text = Loc.T(activity == AgentActivity.Failed ? "toast.failed" : "toast.needsInput");
        // 터미널 오른쪽 아래. 창을 옮기거나 크기를 바꾸면 닫는다(Popup 은 따라오지 않는다).
        Toast.HorizontalOffset = Math.Max(0, Web.ActualWidth - 320 - 16);
        Toast.VerticalOffset = Math.Max(0, Web.ActualHeight - 84);
        Toast.IsOpen = true;
        _toastTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _toastTimer.Tick -= OnToastTimeout;
        _toastTimer.Tick += OnToastTimeout;
        _toastTimer.Stop();
        _toastTimer.Start();
        AppLog.Info($"알림 {session.Title} {activity}");
    }

    private void OnToastTimeout(object? sender, EventArgs e) => HideToast();

    private void HideToast()
    {
        _toastTimer?.Stop();
        Toast.IsOpen = false;
        _toastSession = null;
    }

    private void OnToastClick(object sender, MouseButtonEventArgs e)
    {
        var session = _toastSession;
        HideToast();
        if (session is not null && _manager?.Sessions.Contains(session) == true)
            GoTo(session);
    }

    private void OnToastClose(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        HideToast();
    }

    /// <summary>세션을 칸에 띄우고 그 칸으로 포커스를 옮긴다. 찾기에 걸러져 안 보이면 찾기를 지운다.</summary>
    private void GoTo(Session session)
    {
        if (!SessionList.Items.Contains(session)) SearchBox.Text = "";
        SessionList.SelectedItem = session;
        SessionList.ScrollIntoView(session);
        Layout.Show(session.Id);
        PushLayout();
        session.NeedsAttention = false;
        Web.Focus();
    }

    // ── 세션 찾기 ───────────────────────────────────────────────

    internal static bool MatchesSearch(Session session, string query) =>
        PaletteFilter.Score(query, session.Title, session.WorkingDirectory, session.AgentLabel, session.StatusText) >= 0;

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchClear.Visibility = SearchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_manager is null) return;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_manager.Sessions);
        view.Filter = query.Length == 0 ? null : o => o is Session s && MatchesSearch(s, query);
        NoMatch.Visibility = query.Length > 0 && view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearchClear(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                SearchBox.Text = "";
                SessionList.Focus();
                e.Handled = true;
                break;
            case Key.Down when SessionList.Items.Count > 0:
                SessionList.SelectedIndex = Math.Max(0, SessionList.SelectedIndex);
                (SessionList.ItemContainerGenerator.ContainerFromIndex(SessionList.SelectedIndex) as UIElement)?.Focus();
                e.Handled = true;
                break;
            case Key.Enter when SessionList.Items.Count > 0:
                GoTo((Session)SessionList.Items[0]);
                e.Handled = true;
                break;
        }
    }

    // ── 명령 팔레트 ─────────────────────────────────────────────

    private CommandPalette? _palette;

    private void OpenPalette()
    {
        if (_manager is null || _palette is not null) return;
        var palette = new CommandPalette(BuildPaletteItems()) { Owner = this, WindowStartupLocation = WindowStartupLocation.Manual };
        // 창 위쪽 가운데. 최대화 상태에서도 맞도록 화면 좌표에서 계산한다.
        var source = PresentationSource.FromVisual(this);
        var topLeft = PointToScreen(new Point(0, 0));
        if (source?.CompositionTarget is { } target) topLeft = target.TransformFromDevice.Transform(topLeft);
        palette.Left = topLeft.X + Math.Max(0, (ActualWidth - palette.Width) / 2);
        palette.Top = topLeft.Y + 48;
        palette.Closed += (_, _) =>
        {
            _palette = null;
            if (palette.Chosen is { } chosen)
                Dispatcher.BeginInvoke(chosen.Run);
        };
        _palette = palette;
        palette.Show();
        palette.Activate();
        AppLog.Info("명령 팔레트 열기");
    }

    private List<PaletteItem> BuildPaletteItems()
    {
        var items = new List<PaletteItem>();
        foreach (var s in _manager!.Sessions)
            items.Add(new PaletteItem("\uE756", s.Title, $"{s.AgentLabel} · {s.StatusText} · {s.WorkingDirectory}", "", "", () => GoTo(s)));

        var kinds = _router.Kinds;
        foreach (var kind in kinds)
            items.Add(new PaletteItem("\uE710", Loc.F("palette.newSession", AgentRouter.DisplayName(kind)), "", kinds.Count == 1 ? "Ctrl+Shift+T" : "",
                "new session " + kind, () => NewSession(kind)));
        foreach (var kind in _router.ResumableKinds)
            items.Add(new PaletteItem("\uE81C", Loc.F("palette.resume", AgentRouter.DisplayName(kind)), "", "",
                "resume past conversation history " + kind, () => ResumePast(kind)));

        if (Selected is { } cur)
        {
            if (!cur.IsBusy)
                items.Add(new PaletteItem("\uE768", Loc.F("palette.restart", cur.Title), "", "", "restart start", () => OnRestart(this, new RoutedEventArgs())));
            if (cur.IsBusy)
                items.Add(new PaletteItem("\uE71A", Loc.F("palette.stop", cur.Title), "", "", "stop", () => OnStop(this, new RoutedEventArgs())));
            items.Add(new PaletteItem("\uE70F", Loc.F("palette.rename", cur.Title), "", "F2", "rename", () => OnRename(null, null)));
            items.Add(new PaletteItem("\uE838", Loc.F("palette.openFolder", cur.Title), cur.WorkingDirectory, "", "open folder explorer", () => OnOpenFolder(this, new RoutedEventArgs())));
            items.Add(new PaletteItem("\uE711", Loc.F("palette.close", cur.Title), "", "Del", "close remove", () => OnClose(this, new RoutedEventArgs())));
        }
        foreach (var mode in PaneLayout.SupportedModes)
            items.Add(new PaletteItem("\uE80A", Loc.T($"layout{mode}.tip").Split(" (")[0], "", $"Ctrl+Alt+{mode}", $"layout pane split {mode}", () => SetLayoutMode(mode)));
        foreach (var preset in App.Settings.Presets.ToList())
            items.Add(new PaletteItem("\uE734", Loc.F("preset.open", preset.Name), preset.Folder, AgentRouter.ShortName(preset.Agent), "preset new session open", () => OpenPreset(preset)));
        if (Selected is { } forWorktree && Git.GitWorktree.RepositoryRoot(forWorktree.WorkingDirectory) is not null)
        {
            items.Add(new PaletteItem("\uE81C", Loc.T("diff.menu").TrimEnd('…'), forWorktree.Title, "", "diff changes git status", () => OnShowDiff(null, null)));
            items.Add(new PaletteItem("\uE8AD", Loc.T("pr.menu").TrimEnd('…'), forWorktree.Title, "", "pr pull request ci checks review commit 커밋", () => OnPullRequest(null, null)));
            items.Add(new PaletteItem("\uE8B7", Loc.T("worktree.menu").TrimEnd('…'), forWorktree.Title, "", "worktree git branch new session", () => OnNewWorktree(null, null)));
        }
        if (Selected is { } forPreset)
            items.Add(new PaletteItem("\uE734", Loc.T("preset.save"), forPreset.Title, "", "preset save", () => OnSavePreset(this, new RoutedEventArgs())));
        items.Add(new PaletteItem("\uE8AB", Loc.T("chain.menu").TrimEnd('…'), "", "", "chain pipeline workflow orchestrate", OpenChains));
        items.Add(new PaletteItem("\uE823", Loc.T("schedule.menu").TrimEnd('…'), "", "", "schedule timer cron automation 예약 자동", OpenSchedules));
        items.Add(new PaletteItem("\uE9D5", Loc.T("board.menu").TrimEnd('…'), "", "", "board task split plan 작업판 나눠", OpenBoard));
        items.Add(new PaletteItem("\uE7C1", Loc.T("contest.menu").TrimEnd('…'), Selected?.Title ?? "", "", "contest race compare worktree same task", () => OnContest(null, null)));
        if (_chains?.IsRunning == true)
            items.Add(new PaletteItem("\uE71A", Loc.T("chain.stopMenu"), _chains.Current!.Preset.Name, "", "chain stop", () => _chains.Stop()));
        items.Add(new PaletteItem("\uE8BD", Loc.T("slack.menu").TrimEnd('…'), "", "", "slack messenger notify remote phone", OpenSlack));
        items.Add(new PaletteItem("\uE7BE", Loc.T("appmenu.learn"), "", "", "learn help tips shortcuts", OpenLearn));
        items.Add(new PaletteItem("\uE895", Loc.T("update.check"), AppVersion, "", "update version release", () => _ = CheckForUpdatesAsync(manual: true)));
        items.Add(new PaletteItem("\uE721", Loc.T("search.name"), "", "Ctrl+F", "search find filter", () => { SearchBox.Focus(); SearchBox.SelectAll(); }));
        items.Add(new PaletteItem("\uE713", Loc.T("appmenu.settings").TrimEnd('…'), "", "Ctrl+,", "settings options", OpenSettings));
        items.Add(new PaletteItem("\uE9D9", Loc.T("appmenu.environment").TrimEnd('…'), "", "", "environment check cli", () => ShowEnvironment(welcome: false)));
        items.Add(new PaletteItem("\uED15", Loc.T("appmenu.feedback").TrimEnd('…'), "", "", "feedback bug issue", OpenFeedback));
        items.Add(new PaletteItem("\uE838", Loc.T("appmenu.logs"), "", "", "logs", OpenLogsFolder));
        items.Add(new PaletteItem("\uE897", Loc.T("appmenu.guide"), "", "", "guide help readme",
            () => Process.Start(new ProcessStartInfo(FeedbackReport.RepoUrl + "#readme") { UseShellExecute = true })));
        return items;
    }

    private void ClearAttention()
    {
        if (IsActive && Find(Layout.FocusedSessionId) is { } session)
            session.NeedsAttention = false;
    }

    private void PushTitle(Session session) =>
        _bridge.SetTitle(session.Id, session.Title, session.StatusText, ActivityKey(session), session.NeedsAttention);

    // 칸 머리 색을 고르는 이름. 목록의 상태 점과 같은 규칙이다.
    private static string ActivityKey(Session session) => session.Status switch
    {
        SessionStatus.Running => session.Activity switch
        {
            AgentActivity.Working => "working",
            AgentActivity.Waiting => "waiting",
            AgentActivity.NeedsInput => "needs-input",
            AgentActivity.Failed => "failed",
            _ => "running",
        },
        SessionStatus.Failed => "failed",
        _ => "idle",
    };

    /// <summary>칸 배치를 화면에 보내고, 목록 선택을 포커스 칸의 세션에 맞춘다.</summary>
    private void PushLayout()
    {
        _bridge.ApplyLayout(Layout);

        _syncingSelection = true;
        SessionList.SelectedItem = Find(Layout.FocusedSessionId);
        _syncingSelection = false;

        foreach (var (button, mode) in new[] { (Layout1Button, 1), (Layout2Button, 2), (Layout4Button, 4) })
            button.Tag = Layout.Mode == mode ? "on" : null;
        UpdateButtons();
        UpdateFocusStatus();
        ClearAttention();
        _manager!.Save();
    }

    private void OnTerminalResized(string id, int cols, int rows)
    {
        var session = Find(id);
        if (session is null) return;
        _sizes[id] = (cols, rows);

        if (session.IsRunning)
        {
            session.Resize(cols, rows);
            return;
        }
        if (session.Status == SessionStatus.Starting)
            return; // 다 뜨면 StartSession 이 마지막 크기로 맞춘다.

        // 칸에 처음 보이는 세션은 xterm 이 크기를 잰 뒤에 띄운다. 그래야 Claude 가 첫 화면을 맞는 폭으로 그린다.
        // 화면보다 먼저 띄우면 안 된다. Claude 가 시작할 때 터미널에 묻는 말에 답할 xterm 이 아직 없어서,
        // Claude 가 전체 화면 렌더러를 실패로 치고 이 PC 의 모든 세션에서 꺼 버린다(~/.claude.json fullscreenAutoDisabled).
        if (session.Status == SessionStatus.Idle && Layout.IsVisible(id) && _autoStarted.Add(id))
            StartSession(session);
    }

    private async void StartSession(Session session) => await StartSessionAsync(session);

    /// <returns>세션이 떴는지. 이미 떠 있었거나 뜨지 못했으면 false.</returns>
    private async Task<bool> StartSessionAsync(Session session)
    {
        var started = false;
        var (cols, rows) = _sizes.TryGetValue(session.Id, out var size) ? size : (120, 30);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // "이 세션이 무엇을 바꿨나" 의 기준: CLI 가 일을 시작하기 전의 작업 트리.
        _ = CaptureBaselineAsync(session);
        _delegator?.Forget(session);
        _relay?.Forget(session, starting: true);
        try
        {
            var resumed = await _manager!.StartAsync(session, cols, rows);
            if (resumed is null) return false;
            session.VaultLabel = VaultBadgeText(session);
            AppLog.Info($"세션 시작 {session.Id} {(resumed.Value ? "resume" : "new")} {cols}x{rows} · {watch.ElapsedMilliseconds}ms");

            // 띄우는 사이에 목록에서 닫혔으면 바로 끝낸다.
            if (!_manager.Sessions.Contains(session))
            {
                session.Stop();
                return false;
            }
            started = true;
            // 띄우는 사이에 칸 크기가 바뀌었으면 마지막 크기로 맞춘다.
            if (_sizes.TryGetValue(session.Id, out var latest) && latest != (cols, rows))
                session.Resize(latest.Cols, latest.Rows);

            if (Layout.FocusedSessionId == session.Id)
                SetStatus(Loc.F(resumed.Value ? "main.startedResume" : "main.startedNew", session.Title, session.WorkingDirectory));
        }
        catch (Exception ex)
        {
            AppLog.Error($"세션 시작 실패 {session.Id}", ex);
            _bridge.ShowExit(session.Id, Loc.F("main.startFailedPane", ex.Message));
            SetStatus(Loc.F("main.startFailed", session.Title, ex.Message));
        }
        UpdateButtons();
        return started;
    }

    private void OnNewSession(object? sender, RoutedEventArgs? e)
    {
        if (_manager is null) return;
        var kinds = _router.Kinds;
        var presets = App.Settings.Presets;
        if (kinds.Count == 1 && presets.Count == 0 && _router.ResumableKinds.Count == 0)
        {
            NewSession(kinds[0]);
            return;
        }
        // CLI 가 여럿이면 고르게 한다. 마지막에 쓴 것을 맨 위에 둬서 Enter 한 번으로 같은 것을 연다.
        var ordered = kinds.OrderBy(k => string.Equals(k, App.Settings.LastAgent, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
        var menu = new ContextMenu { PlacementTarget = NewButton, Placement = PlacementMode.Bottom };
        for (var i = 0; i < ordered.Count; i++)
        {
            var kind = ordered[i];
            var label = kinds.Count == 1 ? Loc.T("preset.pickFolder") : $"_{i + 1}  {AgentRouter.DisplayName(kind)}";
            var item = MenuEntry(label, "\uE756", true, (_, _) => NewSession(kind));
            menu.Items.Add(item);
        }
        // 지난 대화 이어 열기. CLI 가 하나면 바로, 여럿이면 하위 메뉴로 고른다.
        var resumable = ordered.Where(k => _router.ResumableKinds.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (resumable.Count > 0)
        {
            menu.Items.Add(new Separator());
            if (resumable.Count == 1)
            {
                var only = resumable[0];
                menu.Items.Add(MenuEntry(Loc.T("resume.menu") + "…", "\uE81C", true, (_, _) => ResumePast(only)));
            }
            else
            {
                var sub = MenuEntry(Loc.T("resume.menu"), "\uE81C", true, (_, _) => { });
                foreach (var kind in resumable)
                    sub.Items.Add(MenuEntry(AgentRouter.DisplayName(kind) + "…", "\uE756", true, (_, _) => ResumePast(kind)));
                menu.Items.Add(sub);
            }
        }
        // 프리셋은 폴더를 묻지 않고 바로 연다.
        if (presets.Count > 0) menu.Items.Add(new Separator());
        foreach (var preset in presets.ToList())
        {
            var item = MenuEntry(preset.Name, "\uE734", true, (_, _) => OpenPreset(preset));
            item.InputGestureText = AgentRouter.ShortName(preset.Agent);
            item.ToolTip = preset.Folder;
            menu.Items.Add(item);
        }
        menu.Opened += (_, _) => (menu.Items[0] as MenuItem)?.Focus();
        menu.IsOpen = true;
    }

    private void NewSession(string agent)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("main.pickFolder") };
        if (Selected is { } current && Directory.Exists(current.WorkingDirectory))
            dialog.InitialDirectory = Path.GetDirectoryName(current.WorkingDirectory) ?? current.WorkingDirectory;
        if (dialog.ShowDialog(this) != true) return;
        AddSession(dialog.FolderName, null, agent);
    }

    /// <summary>폴더를 고르고, 그 폴더의 지난 대화 중 하나를 골라 새 세션으로 이어 연다.</summary>
    private void ResumePast(string agent)
    {
        if (_manager is null) return;
        var folderDialog = new OpenFolderDialog { Title = Loc.T("main.pickFolder") };
        if (Selected is { } current && Directory.Exists(current.WorkingDirectory))
            folderDialog.InitialDirectory = current.WorkingDirectory;
        if (folderDialog.ShowDialog(this) != true) return;
        var folder = folderDialog.FolderName;
        var claimed = _manager.Sessions.Select(s => s.Record.AgentSessionId).Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dialog = new ResumeDialog(AgentRouter.DisplayName(agent), folder, () => _router.ListConversations(agent, folder), claimed) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Chosen is not { } chosen) return;
        AppLog.Info($"지난 대화 이어 열기 {agent} {chosen.Id}");
        var title = string.IsNullOrWhiteSpace(chosen.Title) ? null : chosen.Title.Length <= 40 ? chosen.Title : chosen.Title[..40] + "…";
        AddSession(folder, title, agent, chosen.Id);
    }

    private void OpenPreset(Sessions.SessionPreset preset)
    {
        if (_manager is null) return;
        if (!Directory.Exists(preset.Folder))
        {
            SetStatus(Loc.F("preset.missing", preset.Name, preset.Folder));
            return;
        }
        if (_router.For(preset.Agent) is null)
        {
            SetStatus(Loc.F("preset.agentMissing", preset.Name, AgentRouter.DisplayName(preset.Agent)));
            return;
        }
        AddSession(preset.Folder, preset.Name, preset.Agent);
    }

    private void OnSavePreset(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } session) return;
        var preset = new Sessions.SessionPreset { Name = session.Title, Folder = session.WorkingDirectory, Agent = session.Record.Agent };
        Sessions.SessionPreset.Upsert(App.Settings.Presets, preset);
        if (SaveSettings()) SetStatus(Loc.F("preset.saved", preset.Name));
    }

    private void OnNewWorktree(object? sender, RoutedEventArgs? e) => _ = NewWorktreeAsync();

    private void OnShowDiff(object? sender, RoutedEventArgs? e) => _ = ShowDiffAsync();

    // 같은 폴더라도 세션마다 창을 따로 둔다. 줄 메모가 가는 세션이 다르다.
    private DiffDialog? OpenDiff(string root, Session session) => OwnedWindows.OfType<DiffDialog>().FirstOrDefault(d =>
        d.SessionId == session.Id && string.Equals(d.Tag as string, root, StringComparison.OrdinalIgnoreCase));

    private DiffDialog NewDiff(string root, Session session) => new(root, session.Title, session)
    {
        Owner = this,
        Tag = root,
        CanSend = () => _relay?.CanReceive(session) == true,
        Send = text => InsertAsync(session, text, "note.sent"),
    };

    /// <summary>사용자가 창에서 보낸 글을 세션 입력칸에 넣고 보낸다. 세션이 입력을 기다리고 쓰던 글이 없을 때만.</summary>
    private async Task<bool> InsertAsync(Session session, string text, string sentKey)
    {
        if (_relay?.CanReceive(session) != true) return false;
        if (!await session.PasteAndSubmitAsync(Delegation.SessionRelay.Clean(text), TimeSpan.FromMilliseconds(400))) return false;
        AppLog.Info($"{sentKey} {session.Id} {text.Length}자");
        SetStatus(Loc.F(sentKey, session.Title));
        return true;
    }

    private void OnPullRequest(object? sender, RoutedEventArgs? e) => _ = ShowPullRequestAsync();

    /// <summary>선택한 세션의 지금 브랜치에 딸린 PR 을 읽어, 실패한 검사와 리뷰 의견을 골라 넣는 창을 연다.</summary>
    private async Task ShowPullRequestAsync()
    {
        if (Selected is not { } session) return;
        var root = await Task.Run(() => Git.GitWorktree.RepositoryRoot(session.WorkingDirectory));
        if (root is null)
        {
            SetStatus(Loc.T("worktree.notRepo"));
            return;
        }
        if (OwnedWindows.OfType<PullRequestDialog>().FirstOrDefault(d => d.Tag as string == session.Id) is { } open)
        {
            open.Activate();
            return;
        }
        new PullRequestDialog(root, session.Title)
        {
            Owner = this,
            Tag = session.Id,
            CanSend = () => _relay?.CanReceive(session) == true,
            Send = text => InsertAsync(session, text, "pr.sent"),
        }.Show();
    }

    /// <summary>선택한 세션 폴더(저장소)의 변경을 따로 창으로 연다. 그 세션의 창이 열려 있으면 앞으로 가져온다.</summary>
    private async Task ShowDiffAsync()
    {
        if (Selected is not { } session) return;
        AppLog.Info($"변경 보기 열기 {session.Id}");
        var root = await Task.Run(() => Git.GitWorktree.RepositoryRoot(session.WorkingDirectory));
        if (root is null)
        {
            SetStatus(Loc.T("worktree.notRepo"));
            return;
        }
        if (OpenDiff(root, session) is { } open)
        {
            open.Activate();
            return;
        }
        try
        {
            NewDiff(root, session).Show();
        }
        catch (Exception ex)
        {
            AppLog.Error($"변경 보기 창을 못 엶 {root}", ex);
            SetStatus(Loc.F("diff.failed", ex.Message));
        }
    }

    /// <summary>선택한 세션의 저장소에서 작업 트리(새 브랜치)를 만들고 같은 CLI 로 새 세션을 연다.</summary>
    private async Task NewWorktreeAsync()
    {
        if (_manager is null || Selected is not { } source) return;
        var root = await Task.Run(() => Git.GitWorktree.RepositoryRoot(source.WorkingDirectory));
        if (root is null)
        {
            SetStatus(Loc.T("worktree.notRepo"));
            return;
        }
        var dialog = new RenameDialog(Git.GitWorktree.SuggestName(DateTime.Now), Loc.T("worktree.title"), Loc.T("worktree.label"),
            Loc.F("worktree.hint", Git.GitWorktree.PathFor(root, "…")), Loc.T("worktree.ok"))
        {
            Owner = this,
            Validate = name => !Git.GitWorktree.IsValidName(name) ? Loc.T("worktree.badName")
                : Directory.Exists(Git.GitWorktree.PathFor(root, name)) ? Loc.F("worktree.exists", Git.GitWorktree.PathFor(root, name))
                : null,
        };
        if (dialog.ShowDialog() != true) return;
        var name = dialog.Value;
        SetStatus(Loc.T("worktree.creating"));
        var (created, error) = await Task.Run(() => Git.GitWorktree.Add(root, name));
        if (created is null)
        {
            AppLog.Info($"작업 트리 실패 {root} {name}: {error}");
            SetStatus(Loc.F("worktree.failed", error ?? ""));
            return;
        }
        AppLog.Info($"작업 트리 {created.Path} {created.Branch}");
        AddSession(created.Path, $"{Path.GetFileName(root)} · {name}", source.Record.Agent);
        SetStatus(Loc.F("worktree.created", created.Path, created.Branch));
    }

    private Session AddSession(string folder, string? title, string agent, string? conversationId = null, string? initialPrompt = null)
    {
        if (agent == "agy") OfferAgyPlugin();
        var session = _manager!.Create(folder, title, agent, conversationId);
        session.Record.InitialPrompt = initialPrompt;
        if (!string.Equals(App.Settings.LastAgent, agent, StringComparison.OrdinalIgnoreCase))
        {
            App.Settings.LastAgent = agent;
            SaveSettings();
        }
        Attach(session);
        _bridge.Create(session.Id);
        PushTitle(session);
        Layout.Show(session.Id);
        PushLayout();
        return session;
    }

    private void OnRename(object? sender, RoutedEventArgs? e)
    {
        if (Selected is not { } session) return;
        var dialog = new RenameDialog(session.Title) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _manager!.Rename(session, dialog.Value);
        if (session.IsRunning)
            SetStatus(Loc.T("main.renamed"));
    }

    private void OnRestart(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } session || session.IsBusy) return;
        _autoStarted.Add(session.Id);
        StartSession(session);
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } session || !session.IsRunning) return;
        session.Stop();
        _bridge.ShowExit(session.Id, Loc.T("main.stopped"));
        UpdateButtons();
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } session) return;
        if (session.IsRunning)
        {
            if (!ConfirmDialog.Ask(this, Loc.T("main.closeTitle"), Loc.F("main.closeHeading", session.Title),
                    Loc.T("main.closeBody"), Loc.T("close.name")))
                return;
        }
        RemoveSession(session);
    }

    /// <summary>세션을 끝내고 목록에서 지운다(묻지 않는다).</summary>
    private void RemoveSession(Session session)
    {
        _delegator?.Forget(session);
        _relay?.Forget(session);
        ContestGone(session);
        _manager!.Remove(session);
        _bridge.Remove(session.Id);
        _sizes.Remove(session.Id);
        PushLayout();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
        if (_syncingSelection || Selected is not { } session) return;
        Layout.Show(session.Id);
        PushLayout();
    }

    private void OnPaneFocused(int slot)
    {
        Layout.FocusSlot(slot);
        PushLayout();
        if (_toastSession is not null && Layout.FocusedSessionId == _toastSession.Id) HideToast();
    }

    private void OnLayoutButton(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: string tag } && int.TryParse(tag, out var mode))
            SetLayoutMode(mode);
    }

    private void SetLayoutMode(int mode)
    {
        if (_manager is null || Layout.Mode == mode) return;
        Layout.SetMode(mode, _manager.SessionOrder);
        PushLayout();
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e) => OnRename(null, null);

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2)
        {
            OnRename(null, null);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            OnClose(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    // 오른쪽 클릭한 항목을 먼저 고른다. 메뉴는 늘 "고른 세션" 에 대해 동작한다.
    private void OnListRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(SessionList, (DependencyObject)e.OriginalSource) is ListBoxItem item)
            item.IsSelected = true;
        else
            e.Handled = true; // 빈 곳에서는 메뉴를 띄우지 않는다
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Session session } button) return;
        SessionList.SelectedItem = session;
        var menu = (ContextMenu)Resources["SessionMenu"];
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
        e.Handled = true;
    }

    // 칸 머리 단추. 그 칸의 세션을 고른 뒤 목록 머리 단추 · 메뉴와 같은 일을 한다.
    private void OnPaneAction(string id, string action)
    {
        if (Find(id) is not { } session) return;
        if (Selected != session) SessionList.SelectedItem = session;
        switch (action)
        {
            case "restart": OnRestart(this, new RoutedEventArgs()); break;
            case "stop": OnStop(this, new RoutedEventArgs()); break;
            case "more":
                var menu = (ContextMenu)Resources["SessionMenu"];
                menu.PlacementTarget = Web;
                menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                menu.IsOpen = true;
                break;
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (Selected is { } session)
            OpenInExplorer(session.WorkingDirectory);
    }

    private void OpenInExplorer(string folder)
    {
        if (!Directory.Exists(folder))
        {
            SetStatus(Loc.F("main.noFolder", folder));
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.T && mods == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OnNewSession(null, null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.OemComma && mods == ModifierKeys.Control)
        {
            OpenSettings();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.P && mods == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OpenPalette();
            e.Handled = true;
            return;
        }
        // 터미널에 포커스가 있으면 이 키는 여기까지 오지 않는다(셸의 Ctrl+F 를 빼앗지 않는다).
        if (e.Key == Key.F && mods == ModifierKeys.Control && _manager is not null)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (mods == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var mode = key switch { Key.D1 or Key.NumPad1 => 1, Key.D2 or Key.NumPad2 => 2, Key.D4 or Key.NumPad4 => 4, _ => 0 };
            if (mode != 0)
            {
                SetLayoutMode(mode);
                e.Handled = true;
            }
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (App.Settings.CloseToTray && _tray is not null && !_exiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _tray?.Dispose();
        _tray = null;
        if (_manager is null) return;
        _bindTimer?.Stop();
        // 아직 묶지 못한 Codex 대화를 닫기 전에 한 번 더 찾는다. 놓치면 다음에 새 대화로 시작한다.
        _manager.BindAllNow();
        _manager.Window = WindowPlacement.Capture(new WindowInteropHelper(this).Handle) ?? _manager.Window;
        _manager.Save();
        // 세션 정리(Claude 의 종료 훅까지)는 몇 초 걸릴 수 있다. 창은 먼저 내려 바로 닫힌 것처럼 보이게 한다.
        Hide();
        _testControl?.Dispose();
        StopSlack();
        _bridge.Dispose();
        _manager.Dispose();
        _hooks?.Dispose();
    }

    // E2E 시험 통로. 시험용 환경 변수가 없으면 열지 않는다(Testing/TestControl.cs).
    private Testing.TestControl? _testControl;

    private void OpenTestControl()
    {
        try
        {
            _testControl = Testing.TestControl.FromEnvironment((op, body) => Dispatcher.InvokeAsync(() => OnTestCommand(op, body)).Task.Unwrap());
            if (_testControl is not null) AppLog.Info($"시험 통로 127.0.0.1:{_testControl.Port}");
        }
        catch (Exception ex)
        {
            AppLog.Error("시험 통로를 열지 못했습니다", ex);
        }
    }

    // 명령은 다섯뿐이다: 세션에 입력 넣기, 세션 버퍼 읽기, 칸 목록, 칸별 마지막 줄, 세션의 변경 보기 · PR 창 열기. 그 밖의 것은 받지 않는다.
    private async Task<string> OnTestCommand(string op, JsonElement body)
    {
        string? Id() => body.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (op)
        {
            case "input":
                if (Find(Id()) is null || !body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String)
                    return """{"ok":false}""";
                _bridge.SimulateInput(Id()!, data.GetString()!);
                return """{"ok":true}""";
            case "text":
                return "{\"value\":" + await _bridge.ReadPageAsync($"window.__msm.text({JsonSerializer.Serialize(Id() ?? "")})") + "}";
            case "panes":
                return "{\"value\":" + await _bridge.ReadPageAsync("[...document.querySelectorAll('.pane')].map(p => [p.dataset.session, p.querySelector('.pane-title')?.textContent ?? ''])") + "}";
            case "snapshot":
                return "{\"value\":" + await _bridge.ReadPageAsync("window.__msm.snapshot()") + "}";
            case "open":
                // 줄의 메뉴 단추는 마우스를 올려야 나타나 화면 자동화로 누를 수 없다.
                if (Find(Id()) is not { } target || !body.TryGetProperty("window", out var which)) return """{"ok":false}""";
                SessionList.SelectedItem = target;
                switch (which.ToString())
                {
                    case "diff": OnShowDiff(null, null); return """{"ok":true}""";
                    case "pr": OnPullRequest(null, null); return """{"ok":true}""";
                    default: return """{"ok":false}""";
                }
            default:
                return """{"ok":false,"error":"unknown"}""";
        }
    }

    private Session? Selected => SessionList.SelectedItem as Session;

    private Session? Find(string? id) => id is null ? null : _manager?.Sessions.FirstOrDefault(s => s.Id == id);

    private void UpdateButtons()
    {
        var session = Selected;
        RenameButton.IsEnabled = session is not null;
        CloseButton.IsEnabled = session is not null;
        StopButton.IsEnabled = session?.IsRunning == true;
        RestartButton.IsEnabled = session is not null && !session.IsBusy;
    }

    // 상태줄은 포커스 칸의 세션을 보여 준다. 마지막으로 시작한 세션이 아니라 지금 보고 있는 세션이 기준이다.
    private void UpdateFocusStatus()
    {
        if (Find(Layout.FocusedSessionId) is { } session)
            SetStatus($"{session.Title} · {session.StatusText} · {session.WorkingDirectory}");
    }

    private void SetStatus(string text) => StatusBar.Text = text;

    // ── vault 표시 ─────────────────────────────────────────

    /// <summary>이 세션을 지금 띄우면 붙을 vault 모드의 짧은 이름. 안 붙으면 빈 글.</summary>
    private static string VaultBadgeText(Session session) =>
        Vault.VaultLaunch.ForSession(App.Settings, session.Record) is { } v ? VaultBadge(v.Mode) : "";

    // 키를 이어 붙이지 않고 그대로 적는다(번역 키 검사가 찾을 수 있게).
    private static string VaultBadge(Vault.VaultMode mode) => mode switch
    {
        Vault.VaultMode.ReadOnly => Loc.T("vault.badge.readonly"),
        Vault.VaultMode.Inbox => Loc.T("vault.badge.inbox"),
        Vault.VaultMode.ReadWrite => Loc.T("vault.badge.readwrite"),
        _ => "",
    };

    private void UpdateVaultStatus()
    {
        var mode = Vault.VaultOptions.ParseMode(App.Settings.VaultMode);
        if (mode == Vault.VaultMode.Off || string.IsNullOrWhiteSpace(App.Settings.VaultPath))
        {
            VaultStatus.Visibility = Visibility.Collapsed;
            return;
        }
        var name = VaultBadge(mode);
        VaultStatus.Content = Loc.F("vault.status", name.Replace("Vault ", ""));
        VaultStatus.ToolTip = Loc.F("vault.statusTip", App.Settings.VaultPath);
        VaultStatus.Foreground = (Brush)FindResource(mode == Vault.VaultMode.ReadWrite ? "NeedsInputBrush" : "SubtleTextBrush");
        System.Windows.Automation.AutomationProperties.SetName(VaultStatus, VaultStatus.Content.ToString());
        VaultStatus.Visibility = Visibility.Visible;
    }

    private void OnVaultStatus(object sender, RoutedEventArgs e) => OpenSettings();

    // vault 를 켠 상태에서, vault 를 붙일 수 있는 CLI 의 세션에만 "이 세션에 vault 붙이기" 를 보인다.
    private void OnSessionMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var inRepo = Selected is { } s && Git.GitWorktree.RepositoryRoot(s.WorkingDirectory) is not null;
        foreach (var gitItem in menu.Items.OfType<MenuItem>().Where(m => "worktree".Equals(m.Tag) || "diff".Equals(m.Tag)))
            gitItem.Visibility = inRepo ? Visibility.Visible : Visibility.Collapsed;
        UpdateDelegateMenu(menu, inRepo);
        var item = menu.Items.OfType<MenuItem>().FirstOrDefault(m => "vault".Equals(m.Tag));
        if (item is null) return;
        var on = Vault.VaultOptions.ParseMode(App.Settings.VaultMode) != Vault.VaultMode.Off && !string.IsNullOrWhiteSpace(App.Settings.VaultPath);
        var session = Selected;
        item.Visibility = on && session is not null && Vault.VaultLaunch.Supports(session.Record.Agent) ? Visibility.Visible : Visibility.Collapsed;
        item.IsChecked = session is not null && !session.Record.VaultDisabled;
    }

    private void OnToggleVault(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } session) return;
        session.Record.VaultDisabled = !session.Record.VaultDisabled;
        _manager!.Save();
        SetStatus(Loc.T("vault.toggleNote"));
    }

    private void UpdateStoreInfo()
    {
        if (_manager is null)
        {
            StoreButton.Visibility = Visibility.Collapsed;
            return;
        }
        var note = _storeSource switch
        {
            StoreSource.Environment => Loc.T("store.envNote"),
            StoreSource.ChosenMissing => Loc.T("store.missingNote"),
            _ => "",
        };
        StoreButton.ToolTip = Loc.F("store.tip", _manager.StoreFile, note);
    }

    // 상태줄 폴더 단추: 저장 위치 보기·바꾸기·되돌리기
    private void OnStoreButton(object sender, RoutedEventArgs e)
    {
        if (_manager is null) return;
        var canChange = _storeSource != StoreSource.Environment;
        var menu = new ContextMenu { PlacementTarget = StoreButton, Placement = PlacementMode.Top };
        menu.Items.Add(InfoEntry(_manager.StoreFile));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry(Loc.T("store.change"), "\uE8DE", canChange, OnChangeStore));
        menu.Items.Add(MenuEntry(Loc.T("store.openFolder"), "\uE838", true, (_, _) => OpenInExplorer(Path.GetDirectoryName(_manager.StoreFile)!)));
        menu.Items.Add(MenuEntry(Loc.T("store.reset"), "\uE777", canChange && _storeSource != StoreSource.Default,
            (_, _) => ChangeStore(SessionStore.DefaultFile)));
        if (!canChange)
            menu.Items.Add(InfoEntry(Loc.T("store.locked")));
        menu.IsOpen = true;
    }

    // 머리글의 '_' 는 단축키 표시로 먹힌다(경로·변수 이름이 깨진다). 글자 그대로 보이게 TextBlock 으로 넣는다.
    private static MenuItem InfoEntry(string text) => new() { Header = new TextBlock { Text = text }, IsEnabled = false };

    private static MenuItem MenuEntry(string header, string icon, bool enabled, RoutedEventHandler click)
    {
        var item = new MenuItem { Header = header, Icon = icon, IsEnabled = enabled };
        item.Click += click;
        return item;
    }

    private void OnChangeStore(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("store.pickFolder") };
        var current = Path.GetDirectoryName(_manager!.StoreFile);
        if (Directory.Exists(current)) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) != true) return;
        ChangeStore(Path.Combine(dialog.FolderName, "sessions.json"));
    }

    private void ChangeStore(string file)
    {
        var manager = _manager!;
        void Remember() => SessionStore.Remember(SessionStore.PointerFile, SessionStore.DefaultFile, file);
        try
        {
            if (SessionStore.SamePath(file, manager.StoreFile))
            {
                Remember(); // 고른 위치가 없어 기본 위치로 열었던 경우: 기록만 정리한다
            }
            else
            {
                var existing = File.Exists(file) ? new SessionStore(file).Load().Sessions.Count : 0;
                if (existing > 0)
                {
                    var open = ConfirmDialog.Choose(this, Loc.T("store.title"), Loc.F("store.existsHeading", existing),
                        Loc.T("store.existsBody"), Loc.T("store.openThat"), Loc.T("store.overwrite"));
                    if (open is null) return;
                    if (open == true)
                    {
                        Remember();
                        RestartApp();
                        return;
                    }
                }
                manager.MoveTo(file, Remember);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("저장 위치를 바꾸지 못했습니다", ex);
            SetStatus(Loc.F("store.failed", ex.Message));
            return;
        }
        _storeSource = SessionStore.SamePath(file, SessionStore.DefaultFile) ? StoreSource.Default : StoreSource.Chosen;
        AppLog.Info($"저장 위치 → {manager.StoreFile}");
        UpdateStoreInfo();
        SetStatus(Loc.F("store.moved", manager.StoreFile));
    }

    // 시험(E2E)은 첫 실행 안내 창에 막히지 않게 이 변수로 건너뛴다.
    private static bool SkipWelcome => Environment.GetEnvironmentVariable("MSM_SKIP_WELCOME") == "1";

    private static string AppVersion => "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "");

    // 마지막 환경 점검 결과. 피드백 창이 다시 점검하지 않고 쓴다.
    private IReadOnlyList<CliInfo>? _lastProbe;

    // 상태줄 톱니 단추: 설정 · 환경 점검 · 피드백 · 안내
    private void OnAppMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AppMenuButton, Placement = PlacementMode.Top };
        menu.Items.Add(MenuEntry(Loc.T("appmenu.settings"), "\uE713", true, (_, _) => OpenSettings()));
        menu.Items.Add(MenuEntry(Loc.T("appmenu.environment"), "\uE9D9", true, (_, _) => ShowEnvironment(welcome: false)));
        menu.Items.Add(MenuEntry(Loc.T("appmenu.feedback"), "\uED15", true, (_, _) => OpenFeedback()));
        menu.Items.Add(MenuEntry(Loc.T("chain.menu"), "\uE8AB", true, (_, _) => OpenChains()));
        menu.Items.Add(MenuEntry(Loc.T("schedule.menu"), "\uE823", true, (_, _) => OpenSchedules()));
        menu.Items.Add(MenuEntry(Loc.T("board.menu"), "\uE9D5", true, (_, _) => OpenBoard()));
        menu.Items.Add(MenuEntry(Loc.T("contest.menu"), "\uE7C1", true, (_, _) => OnContest(null, null)));
        menu.Items.Add(MenuEntry(Loc.T("slack.menu"), "\uE8BD", true, (_, _) => OpenSlack()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry(Loc.T("appmenu.guide"), "\uE897", true,
            (_, _) => Process.Start(new ProcessStartInfo(FeedbackReport.RepoUrl + "#readme") { UseShellExecute = true })));
        menu.Items.Add(MenuEntry(Loc.T("appmenu.learn"), "\uE7BE", true, (_, _) => OpenLearn()));
        menu.Items.Add(MenuEntry(Loc.T("update.check"), "\uE895", true, (_, _) => _ = CheckForUpdatesAsync(manual: true)));
        menu.Items.Add(MenuEntry(Loc.T("appmenu.logs"), "\uE838", true, (_, _) => OpenLogsFolder()));
        menu.Items.Add(new Separator());
        // 메뉴가 다 닫힌 뒤에 연다. 닫히는 메뉴가 포커스를 돌려주며 팔레트를 비활성으로 만들지 않게.
        var palette = MenuEntry(Loc.T("appmenu.palette"), "\uE8A7", true,
            (_, _) => Dispatcher.BeginInvoke(OpenPalette, System.Windows.Threading.DispatcherPriority.ApplicationIdle));
        palette.InputGestureText = "Ctrl+Shift+P";
        menu.Items.Add(palette);
        menu.IsOpen = true;
    }

    private void OpenLearn() => new LearnDialog { Owner = this }.ShowDialog();

    private void OpenLogsFolder()
    {
        Directory.CreateDirectory(AppLog.Directory);
        OpenInExplorer(AppLog.Directory);
    }

    private void ShowEnvironment(bool welcome)
    {
        var dialog = new EnvironmentDialog(welcome, App.Settings.PathFor) { Owner = this };
        dialog.ShowDialog();
        _lastProbe = dialog.Result ?? _lastProbe;
        if (welcome && !App.Settings.WelcomeShown)
        {
            App.Settings.WelcomeShown = true;
            SaveSettings();
        }
        if (dialog.OpenSettings)
            OpenSettings();
    }

    private void OpenSettings()
    {
        var hadAgyPlugin = App.Settings.AgyPlugin;
        var dialog = new SettingsDialog(App.Settings, _manager?.StoreFile ?? SessionStore.DefaultPath()) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        // vault 를 바꿨을 수도 있어 켜져 있으면 다시 쓴다.
        if (App.Settings.AgyPlugin || hadAgyPlugin)
        {
            App.Settings.AgyPluginAsked = true;
            if (!ApplyAgyPlugin(App.Settings.AgyPlugin, quiet: App.Settings.AgyPlugin == hadAgyPlugin))
                App.Settings.AgyPlugin = hadAgyPlugin;
        }
        if (!SaveSettings()) return;
        UpdateVaultStatus();
        ApplyUsageSetting();
        ApplyTraySetting();
        if (!dialog.NeedsRestart)
        {
            SetStatus(Loc.T("settings.savedNow"));
            return;
        }
        if (ConfirmDialog.Ask(this, Loc.T("settings.restartTitle"), Loc.T("settings.restartHeading"), Loc.T("settings.restartBody"), Loc.T("settings.restartOk")))
            RestartApp();
        else
            SetStatus(Loc.T("settings.saved"));
    }

    private bool SaveSettings()
    {
        try
        {
            App.Settings.Save(AppSettings.DefaultFile);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("설정을 저장하지 못했습니다", ex);
            SetStatus(ex.Message);
            return false;
        }
    }

    private async void OpenFeedback()
    {
        // 점검한 적이 없으면 지금 한다(몇 초). 그 사이 창이 멈춘 것처럼 보이지 않게 뒤에서 돈다.
        _lastProbe ??= await CliProbe.ProbeAllAsync(App.Settings.PathFor);
        new FeedbackDialog(AppVersion, _lastProbe) { Owner = this }.ShowDialog();
    }

    // 새 앱을 띄우고 이 창을 닫는다. 새 앱은 이 프로세스가 세션을 다 정리하고 끝날 때까지 기다렸다 뜬다.
    private void RestartApp()
    {
        if (Environment.ProcessPath is not { } exe) return;
        Process.Start(new ProcessStartInfo(exe, $"--after {Environment.ProcessId}") { UseShellExecute = false });
        _exiting = true;
        Close();
    }

    // 상태줄 오른쪽: 상태별 세션 수(있는 것만). 목록을 다 훑지 않아도 몇 개가 나를 기다리는지 보인다.
    private void ApplyUsageSetting()
    {
        if (!App.Settings.ShowUsage)
        {
            _usageTimer?.Stop();
            UsageText.Visibility = Visibility.Collapsed;
            return;
        }
        if (_usageTimer is null)
        {
            _usageTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            // 읽을 값이 없어도 1분마다 다시 그린다. 값이 낡거나 한도가 다시 찬 것을 시간이 지나며 보여야 한다.
            _usageTimer.Tick += async (_, _) => { UpdateUsage(); await PollUsageAsync(); };
        }
        _usageTimer.Start();
        UpdateUsage();
        _ = PollUsageAsync();
    }

    // Codex 는 기록 파일을 1분마다, agy 는 묻는 데 10초쯤 걸려 5분마다 읽는다. Claude 는 상태줄이 알아서 보내 온다.
    private async Task PollUsageAsync()
    {
        if (_usagePolling || !App.Settings.ShowUsage || _router is null) return;
        _usagePolling = true;
        try
        {
            if (_router.For("codex") is not null)
            {
                var dir = CodexAdapter.DefaultSessionsDirectory();
                if (await Task.Run(() => Usage.UsageMonitor.ReadCodex(dir, DateTimeOffset.Now)) is { } codex) _usage.Set(codex);
            }
            if (_router.For("agy") is AgyAdapter agy && DateTime.Now - _agyUsageAskedAt > TimeSpan.FromMinutes(5))
            {
                _agyUsageAskedAt = DateTime.Now;
                if (await Usage.UsageMonitor.ReadAgyAsync(agy.Executable, TimeSpan.FromSeconds(40)) is { } a) _usage.Set(a);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("사용량을 읽지 못했습니다", ex);
        }
        finally
        {
            _usagePolling = false;
        }
    }

    private static readonly System.Windows.Media.Brush StaleUsageBrush = MakeStaleUsageBrush();

    private static System.Windows.Media.Brush MakeStaleUsageBrush()
    {
        var b = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6A, 0x6A, 0x6A));
        b.Freeze();
        return b;
    }

    /// <summary>이 CLI 가 정한 비율 이상 한도를 썼으면 그 창. 사용량 표시가 꺼져 있으면(값을 모으지 않으면) 늘 null.</summary>
    private Usage.UsageLimit? UsageLimitFor(string agent) =>
        App.Settings.ShowUsage ? Usage.UsageGuard.Over(_usage.For(agent.ToLowerInvariant()), App.Settings.UsageLimitPercent, DateTimeOffset.Now) : null;

    private string? UsageLimitNote(Session session) =>
        UsageLimitFor(session.Record.Agent) is { } limit ? Usage.UsageGuard.Note(limit, DateTimeOffset.Now) : null;

    private void UpdateUsage()
    {
        if (!App.Settings.ShowUsage)
        {
            UsageText.Visibility = Visibility.Collapsed;
            return;
        }
        var now = DateTimeOffset.Now;
        var details = new List<string> { Loc.T("usage.tip") };
        var notes = new List<string>();
        var anyReset = false;
        UsageText.Inlines.Clear();
        foreach (var (agent, name) in new[] { ("claude", "Claude"), ("codex", "Codex"), ("agy", "agy") })
        {
            if (_usage.For(agent) is not { } snapshot) continue;
            var stale = Usage.UsageReport.IsStale(snapshot, now);
            if (UsageText.Inlines.Count > 0) UsageText.Inlines.Add(new System.Windows.Documents.Run("   "));
            // 낡은 값은 흐리게: 그 뒤 웹 · 다른 PC 에서 쓴 양이 빠져 있을 수 있다.
            var run = new System.Windows.Documents.Run(Usage.UsageReport.Format(name, snapshot, now));
            if (stale) run.Foreground = StaleUsageBrush;
            UsageText.Inlines.Add(run);
            details.Add(Usage.UsageReport.Describe(name, snapshot, now, stale ? Loc.T("usage.stale") : null));
            anyReset |= snapshot.Windows.Any(w => Usage.UsageReport.HasReset(w, now));
            if (agent == "codex") notes.Add(Loc.T("usage.codexNote"));
            if (agent == "agy") notes.Add(Loc.T("usage.agyNote"));
        }
        if (UsageText.Inlines.Count == 0) UsageText.Inlines.Add(new System.Windows.Documents.Run(Loc.T("usage.none")));
        if (anyReset) notes.Insert(0, Loc.T("usage.resetNote"));
        UsageText.ToolTip = string.Join("\n", details.Concat(notes.Count == 0 ? [] : ["", .. notes]));
        UsageText.Visibility = Visibility.Visible;
    }

    private void UpdateSummary()
    {
        var sessions = _manager?.Sessions ?? [];
        SessionCount.Text = sessions.Count.ToString();
        EmptyState.Visibility = _manager is not null && sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        SummaryPanel.Children.Clear();
        void Add(int count, string label, string brush)
        {
            if (count == 0) return;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };
            panel.Children.Add(new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = (Brush)FindResource(brush), Margin = new Thickness(0, 1, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = $"{label} {count}", FontSize = 11, Foreground = (Brush)FindResource("SubtleTextBrush"), VerticalAlignment = VerticalAlignment.Center });
            SummaryPanel.Children.Add(panel);
        }
        var running = sessions.Where(s => s.Status == SessionStatus.Running).ToList();
        Add(running.Count(s => s.Activity == AgentActivity.NeedsInput), Loc.T("status.needsInput"), "NeedsInputBrush");
        Add(running.Count(s => s.Activity == AgentActivity.Working), Loc.T("status.working"), "WorkingBrush");
        Add(running.Count(s => s.Activity == AgentActivity.Waiting), Loc.T("status.waiting"), "WaitingBrush");
        Add(running.Count(s => s.Activity == AgentActivity.Failed) + sessions.Count(s => s.Status == SessionStatus.Failed), Loc.T("status.failed"), "FailedBrush");
        UpdateTray();
    }

    // ── 트레이 · Windows 알림 ─────────────────────────────────

    /// <summary>설정대로 트레이 아이콘을 만들거나 걷는다. 최소화를 트레이로 하든 알림만 쓰든 아이콘은 있어야 한다.</summary>
    private void ApplyTraySetting()
    {
        var want = App.Settings.MinimizeToTray || App.Settings.CloseToTray || App.Settings.Notify;
        if (!want)
        {
            _tray?.Dispose();
            _tray = null;
            if (!IsVisible) ShowFromTray();
            return;
        }
        if (_tray is not null) return;
        try
        {
            _tray = new TrayIcon(this, (ImageSource)FindResource("AppIcon"));
            _tray.OpenRequested += ShowFromTray;
            _tray.NotificationClicked += tag =>
            {
                ShowFromTray();
                if (tag is Delegation.BoardEvent) OpenBoard();
                else if (Find(tag as string) is { } session) GoTo(session);
            };
            _tray.MenuItems = TrayMenu;
            _tray.MenuChosen += OnTrayMenu;
            UpdateTray();
        }
        catch (Exception ex)
        {
            // 아이콘을 못 만들어도 앱은 쓸 수 있다. 숨겨 둔 창을 꺼낼 길이 없어지지 않게 트레이로 숨기지도 않는다.
            AppLog.Error("트레이 아이콘을 만들지 못했습니다", ex);
            _tray = null;
        }
    }

    private void UpdateTray()
    {
        if (_tray is null) return;
        var waiting = _manager?.Sessions.Count(s => s.NeedsAttention) ?? 0;
        _tray.SetState(waiting > 0, waiting > 0 ? Loc.F("tray.tipAttention", waiting) : Loc.T("app.title"));
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            if (App.Settings.MinimizeToTray && _tray is not null) Hide();
        }
        else
        {
            _restoreState = WindowState;
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = _restoreState;
        Activate();
    }

    private const int TrayMenuLimit = 15;

    private IReadOnlyList<TrayIcon.TrayMenuItem> TrayMenu()
    {
        var items = new List<TrayIcon.TrayMenuItem> { new(Loc.T("tray.open"), "open", Bold: true) };
        var sessions = _manager?.Sessions.ToList() ?? [];
        if (sessions.Count > 0) items.Add(new("", null));
        // 답을 기다리는 세션을 위로. 많으면 잘라 낸다(메뉴가 화면을 넘지 않게).
        foreach (var s in sessions.OrderByDescending(s => s.NeedsAttention).Take(TrayMenuLimit))
            items.Add(new((s.NeedsAttention ? "● " : "") + $"{s.Title} — {s.StatusText}", s));
        items.Add(new("", null));
        items.Add(new(Loc.T("tray.exit"), "exit"));
        return items;
    }

    private void OnTrayMenu(object tag)
    {
        switch (tag)
        {
            case Session session when _manager?.Sessions.Contains(session) == true:
                ShowFromTray();
                GoTo(session);
                break;
            case "open":
                ShowFromTray();
                break;
            case "exit":
                _exiting = true;
                Close();
                break;
        }
    }
}
