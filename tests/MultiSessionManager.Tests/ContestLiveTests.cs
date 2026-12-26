using System.Text.RegularExpressions;
using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Sessions;
using Xunit.Abstractions;

namespace MultiSessionManager.Tests;

/// <summary>
/// 겨루기 참가자를 실제 CLI 로 띄운다: 첫 지시가 띄울 때 바로 돌고, Hook 으로 온 상태로 "끝남" 이 잡히는지.
/// MSM_CLAUDE_LIVE=1 · MSM_CODEX_LIVE=1 일 때만 돈다(Claude 는 시험용 설정 · 토큰).
/// </summary>
public sealed class ContestLiveTests(ITestOutputHelper output)
{
    [ClaudeLiveFact]
    public void Claude_runs_the_first_instruction_at_launch_and_is_seen_finishing()
    {
        var exe = AgentProcess.Locate("claude", null) ?? throw new InvalidOperationException("claude 가 PATH 에 없습니다");
        var config = Path.Combine(Path.GetTempPath(), "msm-e2e-config");
        var token = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".msm-e2e-token")).Trim();
        var work = Path.Combine(Path.GetTempPath(), "msm-contest-claude-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var settingsDir = Path.Combine(work, ".msm");
        TrustFolder(config, work);
        var oldConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var oldToken = Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN");
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", config);
        Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", token);
        using var hooks = new HookServer();
        try
        {
            var record = new SessionRecord { Agent = "claude", WorkingDirectory = work, Title = "race" };
            var contest = new Contest { Name = "race", Task = "x", Root = work };
            contest.Contestants.Add(new Contestant { Kind = "claude", SessionId = record.Id, Folder = work, Branch = "msm/race-claude" });
            var events = new List<AgentActivity>();
            hooks.Received += (id, a) =>
            {
                lock (events)
                {
                    events.Add(a);
                    contest.OnActivity(id, a, DateTimeOffset.Now);
                }
            };
            var claude = new ClaudeAdapter(exe) { Hooks = hooks, HookSettingsDirectory = settingsDir };
            ((IAgentAdapter)claude).Initialize(record);
            record.InitialPrompt = Contest.Prompt("Compute 17 * 23 and reply with the number only. Do not use any tools.", 2);
            using var term = new CodexLiveTests.LiveTerminal(claude.Prepare(record, 120, 40).StartInfo);
            var answer = term.WaitFor(@"[●•⏺][^\n]{0,30}391(?![0-9])", TimeSpan.FromSeconds(150));
            output.WriteLine("화면 끝: " + (answer.Length > 400 ? answer[^400..] : answer));
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (contest.For(record.Id)!.State != ContestantState.Done && DateTime.UtcNow < deadline) Thread.Sleep(500);
            lock (events) output.WriteLine("상태: " + string.Join(", ", events));
            Assert.Equal(ContestantState.Done, contest.For(record.Id)!.State);
            Assert.True(contest.AllFinished);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", oldConfig);
            Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", oldToken);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [CodexLiveFact]
    public void Codex_runs_the_first_instruction_at_launch()
    {
        var exe = AgentProcess.Locate("codex", null) ?? throw new InvalidOperationException("codex 가 PATH 에 없습니다");
        var codex = new CodexAdapter(exe) { ExtraArguments = ["-c", "check_for_update_on_startup=false"] };
        var work = Path.Combine(Path.GetTempPath(), "msm-contest-codex-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var record = new SessionRecord { Agent = "codex", WorkingDirectory = work, Title = "race" };
        codex.Initialize(record);
        record.InitialPrompt = Contest.Prompt("Compute 17 * 23 and reply with the number only. Do not run any commands.", 2);
        try
        {
            var start = codex.Prepare(record, 120, 40).StartInfo;
            output.WriteLine("인자 끝: " + start.Arguments[^1][..40]);
            using var term = new CodexLiveTests.LiveTerminal(start);
            var seen = 0;
            for (var i = 0; i < 6; i++)
            {
                var screen = term.WaitFor(@"trust|Trust|need review|without.{0,3}trusting|[●•⏺][^\n]{0,30}391(?![0-9])", TimeSpan.FromSeconds(120), since: seen);
                var fresh = screen[seen..];
                seen = screen.Length;
                if (System.Text.RegularExpressions.Regex.IsMatch(fresh, @"[●•⏺][^\n]{0,30}391(?![0-9])")) break;
                // 처음 여는 폴더의 신뢰 질문 · 훅 검토는 앞의 붙여넣기 시험과 같이 넘긴다.
                if (System.Text.RegularExpressions.Regex.IsMatch(fresh, "without.{0,3}trusting")) term.Write("3");
                else if (System.Text.RegularExpressions.Regex.IsMatch(fresh, "need review")) term.Write("\u001b");
                else term.Write("\r");
                Thread.Sleep(1500);
            }
            Assert.Matches(@"[●•⏺][^\n]{0,30}391(?![0-9])", term.Text);
        }
        finally
        {
            codex.Bind(record, new HashSet<string>());
            if (!codex.NeedsBinding(record))
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
                foreach (var a in new[] { "delete", "--force", record.AgentSessionId }) psi.ArgumentList.Add(a);
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.StandardInput.Close();
                if (!p.WaitForExit(20000)) p.Kill(entireProcessTree: true);
            }
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void TrustFolder(string config, string folder)
    {
        var file = Path.Combine(config, ".claude.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.Exists(file) ? File.ReadAllText(file) : "{}")!.AsObject();
        var projects = root["projects"] as System.Text.Json.Nodes.JsonObject ?? [];
        root["projects"] = projects;
        projects[folder.Replace('\\', '/')] = new System.Text.Json.Nodes.JsonObject { ["hasTrustDialogAccepted"] = true, ["allowedTools"] = new System.Text.Json.Nodes.JsonArray() };
        File.WriteAllText(file, root.ToJsonString());
    }
}
