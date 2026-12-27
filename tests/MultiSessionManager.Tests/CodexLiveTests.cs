using System.Text;
using Xunit.Abstractions;
using System.Text.RegularExpressions;
using MultiSessionManager.Agents;
using MultiSessionManager.Pty;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>
/// 실제 codex 로 처음 띄우기 → 한 번 묻기 → 대화 묶기 → resume 으로 이어 가기를 본다. 앱과 같은 어댑터·ConPTY 를 쓰고,
/// 화면(WebView2)만 빠진다. 짧은 질문 하나를 보내 사용량이 조금 들고, 끝나면 시험 대화를 codex delete 로 지운다.
/// MSM_CODEX_LIVE=1 일 때만 돈다.
/// </summary>
public sealed class CodexLiveTests
{
    private readonly ITestOutputHelper _out;

    public CodexLiveTests(ITestOutputHelper output) => _out = output;

    [CodexLiveFact]
    public void Codex_binds_then_resumes_the_same_conversation()
    {
        var exe = AgentProcess.Locate("codex", null) ?? throw new InvalidOperationException("codex 가 PATH 에 없습니다");
        // 시작 때 업데이트 안내가 뜨면 보낸 Enter 가 [지금 업데이트] 를 눌러 버린다(실제로 겪었다). 시험에서는 끈다.
        var codex = new CodexAdapter(exe) { ExtraArguments = ["-c", "check_for_update_on_startup=false"] };
        var work = Path.Combine(Path.GetTempPath(), "msm-codex-live-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var record = new SessionRecord { Agent = "codex", WorkingDirectory = work, Title = "codex-live" };
        codex.Initialize(record);
        string? bound = null;
        try
        {
            // 1) 처음: resume 없이 뜬다.
            var first = codex.Prepare(record, 120, 40);
            Assert.False(first.Resumes);
            record.LastStartedAt = DateTimeOffset.Now;
            using (var term = new LiveTerminal(first.StartInfo))
            {
                // 처음 여는 폴더는 신뢰 질문이 먼저 나온다. 기본값(믿음)으로 넘긴다.
                var screen = term.WaitFor(@"trust|Trust|context left|for shortcuts", TimeSpan.FromSeconds(60));
                _out.WriteLine("첫 화면 끝부분: " + Tail(screen));
                if (Regex.IsMatch(screen, "trust|Trust"))
                {
                    term.Write("\r");
                    term.WaitFor(@"context left|for shortcuts", TimeSpan.FromSeconds(30), since: screen.Length);
                }
                Assert.False(codex.Bind(record, new HashSet<string>()), "묻기 전에는 기록이 없어야 한다");

                var before = term.Text.Length;
                foreach (var ch in "What is 20000 plus 4321? Reply with the number only.")
                {
                    term.Write(ch.ToString());
                    Thread.Sleep(15);
                }
                Thread.Sleep(500);
                term.Write("\r");
                // 사용자 hooks.json 이 처음이면 Codex 가 훅 검토를 묻는다. 시험에서는 믿지 않고(훅 실행 없이) 계속한다.
                var next = term.WaitFor(@"24321|without.{0,3}trusting", TimeSpan.FromSeconds(60), since: before);
                if (Regex.IsMatch(next[before..], "without.{0,3}trusting"))
                {
                    term.Write("3");
                    Thread.Sleep(700);
                    if (Regex.IsMatch(term.Text[^400..], "without.{0,3}trusting")) term.Write("\r");
                }
                var answer = term.WaitFor("24321", TimeSpan.FromSeconds(120), since: before);
                _out.WriteLine("답 끝부분: " + Tail(answer));

                // 2) 기록이 생기면 묶인다.
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (!codex.Bind(record, new HashSet<string>()) && DateTime.UtcNow < deadline)
                    Thread.Sleep(1000);
                bound = codex.NeedsBinding(record) ? null : record.AgentSessionId;
                _out.WriteLine("묶은 ID: " + bound);
                Assert.NotNull(bound);
                Assert.True(codex.HasConversation(record));
            }

            // 3) 다시: resume <ID> 로 뜨고 앞 대화가 보인다.
            var second = codex.Prepare(record, 120, 40);
            Assert.True(second.Resumes);
            Assert.Contains(bound!, string.Join(" ", second.StartInfo.Arguments));
            using (var term = new LiveTerminal(second.StartInfo))
            {
                var screen = term.WaitFor(@"24321|without.{0,3}trusting", TimeSpan.FromSeconds(60));
                if (!screen.Contains("24321"))
                {
                    term.Write("3");
                    screen = term.WaitFor("24321", TimeSpan.FromSeconds(30));
                }
                _out.WriteLine("이어 간 화면 끝부분: " + Tail(screen));
            }
        }
        finally
        {
            if (bound is not null)
                RunQuiet(codex, ["delete", "--force", bound]);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    [CodexLiveFact]
    public void Codex_sends_terminal_notifications_for_turn_end_and_approval()
    {
        var exe = AgentProcess.Locate("codex", null) ?? throw new InvalidOperationException("codex 가 PATH 에 없습니다");
        // 승인 요청이 반드시 나오게: 읽기 전용 샌드박스에서 파일을 쓰려면 묻는다.
        var codex = new CodexAdapter(exe) { ExtraArguments = ["-c", "check_for_update_on_startup=false", "-c", "sandbox_mode=\"read-only\"", "-c", "approval_policy=\"on-request\""] };
        var work = Path.Combine(Path.GetTempPath(), "msm-codex-osc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var record = new SessionRecord { Agent = "codex", WorkingDirectory = work, Title = "codex-osc" };
        codex.Initialize(record);
        var launch = codex.Prepare(record, 120, 40);
        record.LastStartedAt = DateTimeOffset.Now;
        var scanner = new OscNotificationScanner();
        var seen = new List<string>();
        var states = new List<string>();
        try
        {
            using (var term = new LiveTerminal(launch.StartInfo, text =>
            {
                lock (seen)
                    foreach (var n in scanner.FeedAll(text))
                        if (n.Code == 9) seen.Add(n.Text);
                        else states.Add(n.Text);
            }))
            {
                var screen = term.WaitFor(@"trust|Trust|context left|for shortcuts", TimeSpan.FromSeconds(60));
                if (Regex.IsMatch(screen, "trust|Trust"))
                {
                    term.Write("\r");
                    term.WaitFor(@"context left|for shortcuts", TimeSpan.FromSeconds(30), since: screen.Length);
                }
                // 1) 답만 하는 턴 → 턴 끝 알림
                Ask(term, "What is 20000 plus 4321? Reply with the number only.", "24321");
                Assert.True(WaitSeen(seen, m => CodexNotifications.Classify(m) == AgentActivity.Waiting), "턴 끝 알림이 와야 한다: " + string.Join(" | ", seen));
                _out.WriteLine("턴 끝 알림: " + string.Join(" | ", seen));

                // 2) 명령을 돌려야 하는 턴 → 승인 요청 알림. 거절(Esc)하고 끝낸다.
                var before = seen.Count;
                Ask(term, "Run this shell command exactly: echo msm-osc-check > osc.txt", null);
                Assert.True(WaitSeen(seen, m => CodexNotifications.Classify(m) == AgentActivity.NeedsInput, before), "승인 요청 알림이 와야 한다: " + string.Join(" | ", seen));
                _out.WriteLine("승인 알림: " + string.Join(" | ", seen.Skip(before)));
                term.Write("\u001b");
                Thread.Sleep(4000);
                // Codex 0.180~ 의 OSC 7501 상태: 일 → 막힘(승인) → 그 뒤. 막힘이 풀린 뒤 무엇이 오는지 기록해 둔다.
                lock (seen) _out.WriteLine("상태 순서: " + string.Join(" | ", states));
            }
        }
        finally
        {
            codex.Bind(record, new HashSet<string>());
            if (!codex.NeedsBinding(record)) RunQuiet(codex, ["delete", "--force", record.AgentSessionId]);
            _out.WriteLine("지운 대화: " + record.AgentSessionId);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
        Assert.False(File.Exists(Path.Combine(work, "osc.txt")), "거절했으니 파일이 없어야 한다");
    }

    // 겨루기처럼 첫 지시를 실행 인자로 넘긴 턴도 끝을 알려야 한다.
    [CodexLiveFact]
    public void Codex_reports_the_end_of_a_turn_started_by_the_initial_prompt()
    {
        var exe = AgentProcess.Locate("codex", null) ?? throw new InvalidOperationException("codex 가 PATH 에 없습니다");
        var codex = new CodexAdapter(exe) { ExtraArguments = ["-c", "check_for_update_on_startup=false"] };
        // 앱처럼 msm_review MCP 서버를 붙여 본다(주소는 닿지 않아도 서버 프로세스는 뜬다).
        if (Environment.GetEnvironmentVariable("MSM_CODEX_WITH_MCP") is { Length: > 0 } app)
        {
            codex.VaultExecutable = app;
            codex.ReviewUrl = _ => "http://127.0.0.1:9/delegate/0000/x";
        }
        var work = Path.Combine(Environment.GetEnvironmentVariable("MSM_CODEX_WORK_ROOT") ?? Path.GetTempPath(), "msm-codex-init-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        // 겨루기 작업 트리처럼 git 저장소로 만든다(Codex 가 신뢰를 묻는다).
        RunGit(work, "init", "-q");
        var record = new SessionRecord { Agent = "codex", WorkingDirectory = work, Title = "codex-init", InitialPrompt = "What is 20000 plus 4321? Reply with the number only." };
        codex.Initialize(record);
        var launch = codex.Prepare(record, int.TryParse(Environment.GetEnvironmentVariable("MSM_CODEX_COLS"), out var cols) ? cols : 120, 40);
        record.LastStartedAt = DateTimeOffset.Now;
        var scanner = new OscNotificationScanner();
        var seen = new List<string>();
        try
        {
            using var term = new LiveTerminal(launch.StartInfo, text => { lock (seen) seen.AddRange(scanner.Feed(text)); });
            var deadline = DateTime.UtcNow.AddSeconds(120);
            var answered = 0;
            // 앱의 xterm 처럼 "이 터미널이 포커스를 받았다"(CSI I)를 알려 본다.
            if (Environment.GetEnvironmentVariable("MSM_CODEX_FOCUS") == "1") { Thread.Sleep(3000); term.Write("\u001b[I"); }
            while (DateTime.UtcNow < deadline && !Regex.IsMatch(term.Text, @"Worked\s*for"))
            {
                var tail = term.Text[Math.Max(0, term.Text.Length - 1500)..];
                // 훅 신뢰 질문: MSM_CODEX_HOOKS_ANSWER 로 고른다(기본 3 = 신뢰하지 않고 계속).
                if (answered < 3 && Regex.IsMatch(tail, @"without.{0,3}trusting|Continue\s*without\s*trusting")) { term.Write(Environment.GetEnvironmentVariable("MSM_CODEX_HOOKS_ANSWER") ?? "3"); answered++; Thread.Sleep(1500); }
                // 0.174 의 새 신뢰 질문은 글자를 띄어 쓰지 않고 그린다("Trust and continue" 가 "Trustandcontinue" 로 보일 수 있다).
                else if (answered < 3 && Regex.IsMatch(tail, @"Trust\s*and\s*continue|Do\s*you\s*trust|Trust\s*this|trust\s*the")) { term.Write("\r"); answered++; Thread.Sleep(1500); }
                Thread.Sleep(300);
            }
            _out.WriteLine($"신뢰 응답 {answered}번 · 화면 끝: " + term.Text[Math.Max(0, term.Text.Length - 600)..]);
            Assert.Matches(@"Worked\s*for", term.Text);
            Assert.True(WaitSeen(seen, m => CodexNotifications.Classify(m) == AgentActivity.Waiting), "첫 지시 턴의 끝 알림이 와야 한다: " + string.Join(" | ", seen));
            _out.WriteLine("알림: " + string.Join(" | ", seen));
        }
        finally
        {
            ForgetTrust(Path.GetFileName(work));
            codex.Bind(record, new HashSet<string>());
            if (!codex.NeedsBinding(record)) RunQuiet(codex, ["delete", "--force", record.AgentSessionId]);
            _out.WriteLine("지운 대화: " + record.AgentSessionId);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    // 신뢰를 고르면 ~/.codex/config.toml 에 [projects."<폴더>"] 가 남는다. 이 시험이 만든 폴더 것만 뺀다.
    private static void ForgetTrust(string mark)
    {
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");
        if (!File.Exists(config)) return;
        var text = File.ReadAllText(config);
        var pattern = @"(?ms)^\[projects\.[^\]\n]*" + Regex.Escape(mark) + @"[^\]\n]*\]\r?\n(?:(?!^\[).*\n?)*";
        var cleaned = Regex.Replace(text, pattern, "");
        if (cleaned != text) File.WriteAllText(config, cleaned);
    }

    private static void RunGit(string dir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit(15000);
    }

    private static void Ask(LiveTerminal term, string prompt, string? expect)
    {
        var before = term.Text.Length;
        foreach (var ch in prompt)
        {
            term.Write(ch.ToString());
            Thread.Sleep(15);
        }
        Thread.Sleep(500);
        term.Write("\r");
        var next = term.WaitFor(expect is null ? @"without.{0,3}trusting|Approval|approve|Allow|Run" : expect + @"|without.{0,3}trusting", TimeSpan.FromSeconds(90), since: before);
        if (Regex.IsMatch(next[before..], "without.{0,3}trusting"))
        {
            term.Write("3");
            Thread.Sleep(700);
            if (Regex.IsMatch(term.Text[^400..], "without.{0,3}trusting")) term.Write("\r");
            if (expect is not null) term.WaitFor(expect, TimeSpan.FromSeconds(90), since: before);
        }
    }

    private static bool WaitSeen(List<string> seen, Func<string, bool> match, int from = 0)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            lock (seen)
                if (seen.Skip(from).Any(match)) return true;
            Thread.Sleep(300);
        }
        return false;
    }

    private static string Tail(string s) => s.Length <= 300 ? s : s[^300..];

    private static void RunQuiet(CodexAdapter _, IReadOnlyList<string> args)
    {
        var exe = AgentProcess.Locate("codex", null)!;
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        if (!p.WaitForExit(20000)) p.Kill(entireProcessTree: true);
    }

    /// <summary>ConPTY 로 띄우고 출력을 모은다. 터미널 질의(커서 위치)에는 xterm 처럼 답한다.</summary>
    internal sealed class LiveTerminal : IDisposable
    {
        private readonly StringBuilder _raw = new();
        private readonly ProcessJob _job = new();
        private readonly PseudoConsoleProcess _process;

        private readonly Action<string>? _tap;

        public LiveTerminal(PtyStartInfo info, Action<string>? tap = null)
        {
            _tap = tap;
            _process = PseudoConsoleProcess.Start(info, _job, OnOutput);
        }

        private void OnOutput(string text)
        {
            _tap?.Invoke(text);
            lock (_raw) _raw.Append(text);
            if (text.Contains("\u001b[6n")) _process?.Write("\u001b[1;1R");
        }

        /// <summary>제어 문자를 뺀 글자.</summary>
        public string Text
        {
            get
            {
                string raw;
                lock (_raw) raw = _raw.ToString();
                return Regex.Replace(raw, @"\u001b\[[0-9;?<>=]*[ -/]*[@-~]|\u001b\][^\u0007\u001b]*(\u0007|\u001b\\)|\u001b[()][0-9A-Za-z]|\u001b[=>78MDEHc]", "");
            }
        }

        public void Write(string text) => _process.Write(text);

        public string WaitFor(string pattern, TimeSpan timeout, int since = 0)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var text = Text;
                if (Regex.IsMatch(text.Length > since ? text[since..] : "", pattern)) return text;
                Thread.Sleep(300);
            }
            var dump = Path.Combine(Path.GetTempPath(), "msm-codex-live.txt");
            File.WriteAllText(dump, Text);
            throw new TimeoutException($"'{pattern}' 가 {timeout.TotalSeconds}초 안에 나오지 않았습니다. 전체 화면: {dump} 끝부분: {Tail(Text)}");
        }

        public void Dispose()
        {
            _process.Dispose();
            _job.Dispose();
        }
    }
}

public sealed class CodexLiveFactAttribute : FactAttribute
{
    public CodexLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MSM_CODEX_LIVE") != "1") Skip = "MSM_CODEX_LIVE=1 일 때만 실제 codex 로 돕니다";
    }
}
