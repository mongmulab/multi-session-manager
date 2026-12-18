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
