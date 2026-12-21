using System.Text.RegularExpressions;
using Xunit.Abstractions;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>
/// 실제 agy 로 처음 띄우기 → 한 번 묻기 → 대화 묶기 → --conversation 으로 이어 가기를 본다.
/// 짧은 질문 하나를 보내 사용량이 조금 들고, 끝나면 시험 대화를 agy conversations clean 으로 지운다.
/// 처음 여는 폴더라 agy 가 신뢰를 묻고 "예" 를 누른다. agy 설정의 trustedWorkspaces 에 임시 폴더가 남으니 시험 뒤 지운다.
/// MSM_AGY_LIVE=1 일 때만 돈다.
/// </summary>
public sealed class AgyLiveTests
{
    private readonly ITestOutputHelper _out;

    public AgyLiveTests(ITestOutputHelper output) => _out = output;

    [AgyLiveFact]
    public void Agy_binds_then_resumes_the_same_conversation()
    {
        var exe = AgyAdapter.Locate() ?? throw new InvalidOperationException("agy 를 찾지 못했습니다");
        var agy = new AgyAdapter(exe);
        var work = Path.Combine(Path.GetTempPath(), "msm-agy-live-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var record = new SessionRecord { Agent = "agy", WorkingDirectory = work, Title = "agy-live" };
        agy.Initialize(record);
        string? bound = null;
        try
        {
            var first = agy.Prepare(record, 120, 40);
            Assert.False(first.Resumes);
            Assert.Empty(first.StartInfo.Arguments);
            record.LastStartedAt = DateTimeOffset.Now;
            using (var term = new CodexLiveTests.LiveTerminal(first.StartInfo))
            {
                var screen = term.WaitFor(@"trust this folder", TimeSpan.FromSeconds(90));
                term.Write("\r");
                Thread.Sleep(6000);
                _out.WriteLine("신뢰 뒤 화면: " + Tail(term.Text));

                var before = term.Text.Length;
                foreach (var ch in "What is 20000 plus 4321? Reply with the number only.")
                {
                    term.Write(ch.ToString());
                    Thread.Sleep(15);
                }
                Thread.Sleep(500);
                term.Write("\r");
                var answer = term.WaitFor("24321", TimeSpan.FromSeconds(120), since: before + 60);
                _out.WriteLine("답 끝부분: " + Tail(answer));

                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (!agy.Bind(record, new HashSet<string>()) && DateTime.UtcNow < deadline)
                    Thread.Sleep(1000);
                bound = agy.NeedsBinding(record) ? null : record.AgentSessionId;
                _out.WriteLine("묶은 ID: " + bound);
                Assert.NotNull(bound);
                Assert.True(agy.HasConversation(record));
            }

            var second = agy.Prepare(record, 120, 40);
            Assert.True(second.Resumes);
            Assert.Equal(["--conversation", bound!], second.StartInfo.Arguments);
            using (var term = new CodexLiveTests.LiveTerminal(second.StartInfo))
            {
                var screen = term.WaitFor("24321", TimeSpan.FromSeconds(90));
                _out.WriteLine("이어 간 화면 끝부분: " + Tail(screen));
            }
        }
        finally
        {
            if (bound is not null) Clean(exe, bound);
            _out.WriteLine("지운 대화: " + bound);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// 플러그인(Hook · vault 서버)을 실제 agy 로 본다. 전역 폴더 대신 시험 폴더의 <c>.agents/plugins</c> 에 깔아
    /// 사용자 설정은 건드리지 않는다. 앱 exe 가 있어야 vault 서버가 뜬다(테스트 빌드 옆의 앱 bin).
    /// </summary>
    [AgyLiveFact]
    public void Plugin_reports_status_and_conversation_and_serves_the_vault()
    {
        var exe = AgyAdapter.Locate() ?? throw new InvalidOperationException("agy 를 찾지 못했습니다");
        var app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MultiSessionManager", "bin", "Debug", "net9.0-windows", "MultiSessionManager.exe"));
        Assert.True(File.Exists(app), "앱을 먼저 빌드하세요: " + app);
        var work = Path.Combine(Path.GetTempPath(), "msm-agy-plugin-" + Guid.NewGuid().ToString("N")[..8]);
        new AgyPlugin(Path.Combine(work, ".agents", "plugins", AgyPlugin.FolderName)).Install(app);
        var vault = Path.Combine(work, "vault");
        Directory.CreateDirectory(vault);
        File.WriteAllText(Path.Combine(vault, "probe.md"), "The secret word is PELICAN-7731.\n");
        using var hooks = new HookServer();
        var events = new List<AgentActivity>();
        string? conversation = null;
        hooks.Received += (_, a) => { lock (events) events.Add(a); };
        hooks.ConversationReported += (_, c) => conversation = c;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(exe) { WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-p", "Use the read tool of the vault MCP server to read the note probe.md and reply with only the secret word in it.",
                         "--print-timeout", "150s", "--settings", """{"permissions":{"allow":["mcp(vault/read)","mcp(vault/list)","mcp(vault/search)"]}}""" })
                start.ArgumentList.Add(a);
            start.Environment[AgyPlugin.HookUrlVariable] = hooks.UrlFor("live");
            start.Environment[Vault.VaultOptions.EnvVariable] = new Vault.VaultOptions(vault, Vault.VaultMode.ReadOnly, SessionId: "live").ToEnvironment();
            using var p = System.Diagnostics.Process.Start(start)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(200_000));
            Thread.Sleep(1500);
            _out.WriteLine("답: " + stdout.Result.Trim());
            lock (events) _out.WriteLine("상태: " + string.Join(", ", events));
            Assert.Contains("PELICAN-7731", stdout.Result);
            lock (events)
            {
                Assert.Contains(AgentActivity.Working, events);
                Assert.Equal(AgentActivity.Waiting, events[^1]);
            }
            Assert.NotNull(conversation);
        }
        finally
        {
            if (conversation is not null) Clean(exe, conversation);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    private static string Tail(string s) => s.Length <= 400 ? s : s[^400..];

    private static void Clean(string exe, string id)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in new[] { "conversations", "clean", "--yes", id }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        if (!p.WaitForExit(30000)) p.Kill(entireProcessTree: true);
    }
}

public sealed class AgyLiveFactAttribute : FactAttribute
{
    public AgyLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MSM_AGY_LIVE") != "1") Skip = "MSM_AGY_LIVE=1 일 때만 실제 agy 로 돕니다";
    }
}
