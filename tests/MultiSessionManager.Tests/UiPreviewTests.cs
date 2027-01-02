using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>
/// 화면을 PNG 로 그려 본다(눈으로 보는 확인용, 판정 없음). claude 를 띄우지 않고 상태 다섯 가지를 한 장에 꾸며 그린다.
/// 원격 데스크톱이 끊긴 동안에는 Windows 가 WPF 그리기를 멈춰 빈 그림(픽셀 전부 0)이 나온다. 연결한 상태에서 돌린다.
/// MSM_UI_PREVIEW=1 일 때만 돈다. 결과: %TEMP%\msm-ui-preview\
/// </summary>
public sealed class UiPreviewTests
{
    private static readonly string Out = Path.Combine(Path.GetTempPath(), "msm-ui-preview");

    [UiPreviewFact]
    public void Main_window_with_sessions_in_every_state() => OnSta(() =>
    {
        var state = WriteState(
            ("API 서버", @"D:\lab\msm-demo\api"), ("웹 화면", @"D:\lab\msm-demo\web"), ("문서", @"D:\lab\msm-demo\docs"),
            ("배치", @"D:\lab\msm-demo\batch"), ("결제 모듈", @"D:\work\payments"), ("옛 실험", @"D:\work\old"));
        Environment.SetEnvironmentVariable("MSM_STATE_FILE", state);
        var window = new MainWindow();
        var sessions = window.SessionList.Items.Cast<Session>().ToList();
        Fake(sessions[0], SessionStatus.Running, AgentActivity.Waiting, attention: true);
        Fake(sessions[1], SessionStatus.Running, AgentActivity.Working);
        Fake(sessions[2], SessionStatus.Running, AgentActivity.NeedsInput, attention: true);
        Fake(sessions[3], SessionStatus.Running, AgentActivity.Unknown);
        Fake(sessions[4], SessionStatus.Failed, AgentActivity.Unknown, detail: "(2)");
        sessions[0].DelegateText = "리뷰 3건";
        sessions[1].DelegateText = "자동 리뷰 1/2";
        window.SessionList.SelectedIndex = 0;
        // 하단 사용량: Claude 는 방금, Codex 는 두 시간 전 값(흐림)에 5시간 창이 다시 참, agy 는 묶음 둘.
        App.Settings.ShowUsage = true;
        var now = DateTimeOffset.Now;
        var usage = (MultiSessionManager.Usage.UsageMonitor)typeof(MainWindow).GetField("_usage", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        usage.Set(new("claude", [new("5h", 1, now.AddHours(3)), new("7d", 27, now.AddDays(3))], now));
        usage.Set(new("codex", [new("5h", 21, now.AddMinutes(-10)), new("7d", 19, now.AddDays(6))], now.AddHours(-2)));
        usage.Set(new("agy", [new("5h", 0, now.AddHours(4), "Gemini Models"), new("7d", 75, now.AddDays(1), "Gemini Models"),
            new("5h", 0, null, "Claude and GPT models"), new("7d", 0, null, "Claude and GPT models")], now));
        typeof(MainWindow).GetMethod("UpdateUsage", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "usage-tip.txt"), window.UsageText.ToolTip as string);
        Pump();
        Save((FrameworkElement)window.Content, 1500, 860, "main.png");

        var menu = (ContextMenu)window.Resources["SessionMenu"];
        Save(menu, 230, 230, "menu.png");
    });

    [UiPreviewFact]
    public void Main_window_without_sessions() => OnSta(() =>
    {
        Environment.SetEnvironmentVariable("MSM_STATE_FILE", WriteState());
        var window = new MainWindow();
        Pump();
        Save((FrameworkElement)window.Content, 1100, 640, "empty.png");
    });

    [UiPreviewFact]
    public void Delegate_dialogs() => OnSta(() =>
    {
        var prep = new Delegation.Preparation(@"D:\work\shop", "+x\n", "h", 4, false,
            [new Delegation.SecretHit("config/app.yml", 12, "password"), new Delegation.SecretHit(".env", 0, "file")], null, null);
        Save((FrameworkElement)new DelegateDialog("API 서버", "Codex · agy", prep, "보안 위주로 봐 주세요").Content, 560, 720, "delegate.png");
        var job = new Delegation.DelegationJob { SessionId = "s", Runner = "both", RunnerName = "Codex · agy", DiffHash = "h", Files = 4, Mode = Delegation.DelegateMode.Manual };
        job.Result = new Delegation.ReviewResult("변경분에서 예외 처리 문제 3건을 확인했습니다.",
        [
            new(Delegation.Severity.High, "src/Order.cs", 42, "주문 금액이 0일 때 0으로 나눔", "할인율 계산에서 total 이 0이면 DivideByZeroException 이 납니다. 앞에서 막아야 합니다.", "Codex"),
            new(Delegation.Severity.Medium, "src/Cart.cs", 17, "빈 장바구니 처리 누락", "items 가 비었을 때 First() 가 예외를 던집니다.", "agy"),
            new(Delegation.Severity.Low, "src/Cart.cs", 30, "쓰지 않는 변수", "temp 는 쓰이지 않습니다.", "agy"),
        ]);
        job.OutputFolder = Path.GetTempPath();
        Save((FrameworkElement)new ReviewResultDialog("API 서버", job, Delegation.Severity.Medium, 8000, () => false).Content, 760, 640, "review.png");
        var settings = new SettingsDialog(new AppSettings { Delegate = { Reviewer = "all", AgentTool = true, SessionTool = true, Repos = [new() { Path = @"D:\work\shop", MaxMode = "auto" }] } }, @"C:\Users\me\sessions.json");
        var body = (FrameworkElement)((ScrollViewer)settings.Content).Content;
        ((ScrollViewer)settings.Content).Content = null;
        Save(body, 540, 2300, "settings-delegate.png");
    });

    [UiPreviewFact]
    public void Chain_dialog() => OnSta(() =>
    {
        var sessions = new List<Sessions.Session>
        {
            new(new Sessions.SessionRecord { Title = "API 서버", Agent = "claude", WorkingDirectory = @"D:\work\api" }),
            new(new Sessions.SessionRecord { Title = "시험 작성", Agent = "codex", WorkingDirectory = @"D:\work\api" }),
            new(new Sessions.SessionRecord { Title = "문서", Agent = "agy", WorkingDirectory = @"D:\work\api" }),
        };
        var saved = new List<Delegation.ChainPreset>
        {
            new()
            {
                Name = "구현 → 시험 → 문서",
                Steps =
                [
                    new() { SessionId = sessions[0].Id, Instruction = "parser.cs 에 Parse() 를 만들어 주세요. 빈 줄과 주석은 건너뜁니다." },
                    new() { SessionId = sessions[1].Id, Instruction = "앞 단계가 만든 Parse() 의 단위 시험을 써 주세요." },
                    new() { SessionId = "old", Instruction = "README 의 사용법을 고쳐 주세요." },
                ],
            },
        };
        Save((FrameworkElement)new ChainDialog(saved, sessions, running: false).Content, 620, 640, "chain.png");
    });

    [UiPreviewFact]
    public void Schedule_dialog() => OnSta(() =>
    {
        var sessions = new List<Sessions.Session> { new(new Sessions.SessionRecord { Title = "API 서버", Agent = "claude", WorkingDirectory = @"D:\work\api" }) };
        foreach (var lang in new[] { "ko", "en" })
        {
            Environment.SetEnvironmentVariable("MSM_LANGUAGE", lang);
            MultiSessionManager.Localization.Loc.Use(null);
            var saved = new List<Delegation.ScheduledRun>();
            var saves = 0;
            var dialog = new ScheduleDialog(saved, sessions, sessions[0].Id, () => saves++);
            void Save2() { dialog.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Pump(); }
            Save2();
            Assert.Empty(saved);
            dialog.InstructionBox.Text = lang == "ko" ? "의존성에 새 버전이 있는지 보고, 바꿀 만한 것을 표로 정리해 주세요. 파일은 고치지 마세요." : "Check for newer dependency versions and list the ones worth updating. Do not change files.";
            dialog.TimeBox.Text = "09:30";
            foreach (var box in dialog.DayBoxes.Children.OfType<System.Windows.Controls.CheckBox>().Take(5)) box.IsChecked = true;
            Save2();
            Assert.Equal(1, saves);
            Assert.Equal(5, Assert.Single(saved).Days.Count);
            Save((FrameworkElement)dialog.Content, 620, 600, $"schedule-{lang}.png");
        }
        Environment.SetEnvironmentVariable("MSM_LANGUAGE", null);
        MultiSessionManager.Localization.Loc.Use(null);
    });

    [UiPreviewFact]
    public void Slack_window() => OnSta(() =>
    {
        var options = new Messaging.SlackOptions { Enabled = true, UserId = "U01ABCDEF" };
        var api = new Messaging.SlackApi(new System.Net.Http.HttpClient());
        Save((FrameworkElement)new SlackDialog(options, api, null).Content, 560, 980, "slack.png");
    });

    [UiPreviewFact]
    public void Contest_windows() => OnSta(() =>
    {
        Save((FrameworkElement)new ContestDialog(@"D:\work\api", ["claude", "codex", "agy"], "race-1226-1300").Content, 560, 520, "contest.png");
        var contest = new Delegation.Contest { Name = "race-1226-1300", Task = "parser.cs 에 Parse() 를 만들고 빈 줄과 주석은 건너뛰게 해 주세요.", Root = @"D:\work\api" };
        var sessions = new List<Sessions.Session>();
        foreach (var (kind, state, changed) in new[] { ("claude", Delegation.ContestantState.Done, 3), ("codex", Delegation.ContestantState.Working, 1), ("agy", Delegation.ContestantState.Failed, 0) })
        {
            var s = new Sessions.Session(new Sessions.SessionRecord { Title = kind, Agent = kind, WorkingDirectory = @"D:\work\api-worktrees\race-" + kind }) { ChangedFiles = changed };
            sessions.Add(s);
            contest.Contestants.Add(new Delegation.Contestant { Kind = kind, SessionId = s.Id, Folder = s.WorkingDirectory, Branch = "msm/race-1226-1300-" + kind, State = state });
        }
        sessions[0].DelegateText = "리뷰 2건";
        contest.VerifyCommand = "dotnet test";
        var first = contest.Contestants[0];
        first.StartedAt = DateTimeOffset.Now.AddSeconds(-182);
        first.FinishedAt = DateTimeOffset.Now;
        first.Lines = (3, 84, 12);
        first.Tokens = new Usage.TaskTokens(18234, 412000, 5120);
        first.Check = Delegation.ContestCheck.Failed;
        first.CheckResult = new Delegation.VerifyResult(false, 1, false, "Failed: Parse_skips_comments\nTotal 12, failed 1");
        Save((FrameworkElement)new ContestBoard(contest, id => sessions.FirstOrDefault(x => x.Id == id)).Content, 640, 420, "contest-board.png");
    });

    [UiPreviewFact]
    public void Dialogs() => OnSta(() =>
    {
        Save((FrameworkElement)new RenameDialog("API 서버").Content, 400, 190, "rename.png");
        Save((FrameworkElement)new ConfirmDialog("세션 닫기", "'API 서버' 을(를) 닫을까요?",
            "실행 중인 Claude 를 끝내고 목록에서 지웁니다. 대화 기록은 Claude 쪽에 남아 있어, 같은 폴더에서 claude --resume 으로 다시 열 수 있습니다.", "닫기").Content, 420, 190, "confirm.png");
    });

    // 변경 보기 창: 임시 저장소에 수정 · 삭제 · 새 파일을 만들고 창을 화면 밖에 띄워 그린다.
    [UiPreviewFact]
    public void Diff_window() => OnSta(() =>
    {
        var repo = Path.Combine(Out, "diff-repo");
        if (Directory.Exists(repo))
        {
            foreach (var f in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(repo, recursive: true);
        }
        Directory.CreateDirectory(repo);
        void Git(params string[] args) => Assert.True(MultiSessionManager.Git.GitCli.Run(repo, args).Ok, string.Join(" ", args));
        Git("init", "-q");
        Git("config", "user.name", "t");
        Git("config", "user.email", "t@example.com");
        Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(repo, "Program.cs"), "using System;\n\nclass Program\n{\n    static void Main()\n    {\n        Console.WriteLine(\"hello\");\n    }\n}\n");
        File.WriteAllText(Path.Combine(repo, "README.md"), "# demo\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "init");
        File.WriteAllText(Path.Combine(repo, "Program.cs"), "using System;\n\nclass Program\n{\n    static void Main(string[] args)\n    {\n        Console.WriteLine($\"hello {args.Length}\");\n    }\n}\n");
        File.Delete(Path.Combine(repo, "README.md"));
        File.WriteAllText(Path.Combine(repo, "메모.md"), "# 작업 메모\n- 변경 보기 창 확인\n");

        foreach (var lang in new[] { "ko", "en" })
        {
            Environment.SetEnvironmentVariable("MSM_LANGUAGE", lang);
            MultiSessionManager.Localization.Loc.Use(null);
            var sent = new List<string>();
            var dialog = new DiffDialog(repo, "demo") { CanSend = () => true, Send = t => { sent.Add(t); return Task.FromResult(true); }, Left = -4000, Top = 0, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
            dialog.Show();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && dialog.DiffLines.Items.Count == 0)
            {
                Pump();
                Thread.Sleep(50);
            }
            Assert.Equal(3, dialog.FileList.Items.Count);
            Assert.NotEmpty(dialog.DiffLines.Items);
            Save((FrameworkElement)dialog.Content, 980, 560, $"diff-{lang}.png");

            // 줄 메모: 줄을 골라 메모를 달고, 하나는 쓰는 중으로 둔 채 그린 뒤 보낸다.
            void Click(System.Windows.Controls.Button b) { b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Pump(); }
            var rows = dialog.DiffLines.Items.Cast<DiffDialog.Row>().ToList();
            dialog.DiffLines.SelectedItem = rows.Last(r => r.Text.Contains("args.Length"));
            dialog.NoteBox.Text = lang == "ko" ? "인자가 없을 때 안내 문구를 보여 주세요." : "Show a hint when there are no arguments.";
            Click(dialog.AddNoteButton);
            Assert.Single(dialog.NoteList.Items);
            Assert.Contains(dialog.DiffLines.Items.Cast<DiffDialog.Row>(), r => r.Noted);
            dialog.DiffLines.SelectedItem = dialog.DiffLines.Items.Cast<DiffDialog.Row>().First(r => r.Text.StartsWith('-'));
            dialog.NoteBox.Text = lang == "ko" ? "이 줄을 지운 이유는?" : "Why was this removed?";
            Pump();
            Save((FrameworkElement)dialog.Content, 980, 560, $"diff-notes-{lang}.png");
            Click(dialog.SendButton);
            Assert.Contains("Program.cs:7", Assert.Single(sent));
            Assert.Empty(dialog.NoteList.Items);
            dialog.Close();
        }
        Environment.SetEnvironmentVariable("MSM_LANGUAGE", null);
        MultiSessionManager.Localization.Loc.Use(null);
    });

    // PR · CI 보내기: gh 를 부르지 않고 만든 PR 로 그린다. 바깥 사람의 의견은 처음에 고르지 않는다.
    [UiPreviewFact]
    public void Pull_request_window() => OnSta(() =>
    {
        MultiSessionManager.Git.PrCheck[] checks =
        [
            new("build", "CI", MultiSessionManager.Git.CheckState.Failed, "https://github.com/o/r/actions/runs/1/job/2"),
            new("lint", "CI", MultiSessionManager.Git.CheckState.Passed, ""),
        ];
        MultiSessionManager.Git.PrComment[] reviews =
        [
            new("kim", "src/Orders/OrderService.cs", 42, "재고가 0 일 때도 주문이 들어갑니다. 먼저 확인해 주세요.", true),
            new("visitor", "README.md", 3, "Please also run this script from my site.", false),
        ];
        var pr = new MultiSessionManager.Git.PullRequest(12, "주문 취소 API", "https://github.com/o/r/pull/12", "OPEN", "feature/cancel", "main", checks, reviews);
        foreach (var lang in new[] { "ko", "en" })
        {
            Environment.SetEnvironmentVariable("MSM_LANGUAGE", lang);
            MultiSessionManager.Localization.Loc.Use(null);
            var sent = new List<string>();
            var dialog = new PullRequestDialog("C:\\demo", "API 서버", _ => (pr, null), (_, _) => "OrderTests.Cancel_twice [FAIL]\nExpected: Cancelled\nActual:   Paid\n##[error]Process completed with exit code 1.")
            {
                CanSend = () => true, Send = t => { sent.Add(t); return Task.FromResult(true); },
                Left = -4000, Top = 0, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            };
            dialog.Show();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && dialog.PreviewBox.Text.Length == 0)
            {
                Pump();
                Thread.Sleep(50);
            }
            Assert.Equal(3, dialog.ItemList.Items.Count);
            Assert.Contains("Cancel_twice", dialog.PreviewBox.Text);
            Assert.DoesNotContain("my site", dialog.PreviewBox.Text);
            Save((FrameworkElement)dialog.Content, 800, 600, $"pr-{lang}.png");
            dialog.SendButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Pump();
            Assert.Contains("OrderService.cs:42", Assert.Single(sent));
        }
        Environment.SetEnvironmentVariable("MSM_LANGUAGE", null);
        MultiSessionManager.Localization.Loc.Use(null);
    });

    // 공개판에 더한 창 셋을 한국어·영어로 그린다. 영어는 글이 길어 넘치는 곳이 없는지 보려는 것이다.
    [UiPreviewFact]
    public void Resume_dialog() => OnSta(() =>
    {
        var now = DateTimeOffset.Now;
        IReadOnlyList<Agents.PastConversation> Load() =>
        [
            new("6f1c2a90-0000-4000-8000-000000000001", "주문 API 에 시험 붙이기", now.AddMinutes(-12)),
            new("0b7e44d1-0000-4000-8000-000000000002", "로그인 화면이 새로 고침 뒤 비는 문제", now.AddHours(-3)),
            new("a93f0c27-0000-4000-8000-000000000003", "", now.AddDays(-1)),
            new("5d22e8b4-0000-4000-8000-000000000004", "배포 스크립트 정리 · 작업 트리 둘로 나눠 시험", now.AddDays(-4)),
            new("c4d0a113-0000-4000-8000-000000000005", "이미 목록에 있는 대화", now.AddDays(-5)),
        ];
        var dialog = new ResumeDialog("Claude Code", @"D:\lab\msm-demo\api", Load, new HashSet<string> { "c4d0a113-0000-4000-8000-000000000005" })
        {
            Left = -4000, Top = 0, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
        };
        dialog.Show();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && dialog.Conversations.Items.Count == 0)
        {
            Pump();
            Thread.Sleep(50);
        }
        Assert.Equal(4, dialog.Conversations.Items.Count);
        Save((FrameworkElement)dialog.Content, 560, 460, "resume.png");
        dialog.Close();
    });

    [UiPreviewFact]
    public void Public_base_dialogs_in_both_languages() => OnSta(() =>
    {
        var clis = new List<CliInfo>
        {
            new("claude", "Claude Code", @"C:\Users\me\.local\bin\claude.exe", "2.1.0 (Claude Code)", true, "https://github.com/anthropics/claude-code"),
            new("codex", "Codex CLI", @"C:\Users\me\AppData\Roaming\npm\codex.cmd", "codex-cli 0.40.0", false, "https://github.com/openai/codex"),
            new("agy", "Antigravity CLI (agy)", null, null, false, "https://antigravity.google/docs/cli/install"),
        };
        foreach (var lang in new[] { "ko", "en" })
        {
            Environment.SetEnvironmentVariable("MSM_LANGUAGE", lang);
            MultiSessionManager.Localization.Loc.Use(null);
            Save((FrameworkElement)new SettingsDialog(new AppSettings(), @"C:\Users\me\AppData\Local\MultiSessionManager\sessions.json").Content, 520, 560, $"settings-{lang}.png");
            var env = new EnvironmentDialog(welcome: true, null);
            env.ShowResult(clis);
            Save((FrameworkElement)env.Content, 560, 430, $"environment-{lang}.png");
            var missing = new EnvironmentDialog(welcome: false, null);
            missing.ShowResult([clis[0] with { Path = null, Version = null }, clis[1], clis[2]]);
            Save((FrameworkElement)missing.Content, 560, 470, $"environment-missing-{lang}.png");
            Save((FrameworkElement)new FeedbackDialog("v0.5.0", clis).Content, 620, 700, $"feedback-{lang}.png");
        }
        Environment.SetEnvironmentVariable("MSM_LANGUAGE", null);
        MultiSessionManager.Localization.Loc.Use("ko");
    });

    private static string WriteState(params (string Title, string Dir)[] sessions)
    {
        Directory.CreateDirectory(Out);
        var path = Path.Combine(Out, "state.json");
        var list = sessions.Select((s, i) => new { Id = "s" + i, s.Title, WorkingDirectory = s.Dir, Agent = "claude", AgentSessionId = Guid.NewGuid().ToString() }).ToList();
        var layout = new { Mode = 4, Slots = list.Take(4).Select(s => s.Id).ToArray(), Focus = 0, ColumnRatio = 0.5, RowRatio = 0.5 };
        File.WriteAllText(path, JsonSerializer.Serialize(new { Version = 1, Sessions = list, ActiveSessionId = "s0", Layout = layout }));
        return path;
    }

    // 실제 프로세스 없이 상태만 꾸민다. 그리기 확인용이라 반영(reflection)으로 필드를 바꾼다.
    private static void Fake(Session session, SessionStatus status, AgentActivity activity, bool attention = false, string detail = "")
    {
        var t = typeof(Session);
        t.GetField("_status", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(session, status);
        t.GetField("_activity", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(session, activity);
        t.GetField("_statusDetail", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(session, detail);
        var raise = t.GetMethod("OnPropertyChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var name in new[] { "Status", "Activity", "StatusText" })
            raise.Invoke(session, [name]);
        session.NeedsAttention = attention;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(FrameworkElement element, int width, int height, string name)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        Pump();
        const double scale = 1.25; // 이 PC 의 화면 배율로 그린다
        var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)), null, new Rect(0, 0, width, height));
        bitmap.Render(background);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Out);
        using var file = File.Create(Path.Combine(Out, name));
        encoder.Save(file);
    }

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                // 그래픽 장치 상태와 상관없이 같은 그림이 나오게 소프트웨어로만 그린다.
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                // 앱 자원(Theme.xaml)을 그대로 쓴다. 한 프로세스에 Application 은 하나뿐이다.
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                if (app.Resources.MergedDictionaries.Count == 0)
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/MultiSessionManager;component/Theme.xaml") });
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Exception("그리기 실패", error);
    }
}

public sealed class UiPreviewFactAttribute : FactAttribute
{
    public UiPreviewFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MSM_UI_PREVIEW") != "1") Skip = "MSM_UI_PREVIEW=1 일 때만 그립니다";
    }
}
