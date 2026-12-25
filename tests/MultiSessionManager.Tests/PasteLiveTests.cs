using System.Text.RegularExpressions;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;
using Xunit.Abstractions;
using static MultiSessionManager.Tests.CodexLiveTests;

namespace MultiSessionManager.Tests;

/// <summary>
/// 맡기기 결과를 세션에 넣는 방식(bracketed paste + 따로 보내는 Enter)을 실제 CLI 로 본다.
/// 여러 줄을 붙여 넣어도 Enter 전에는 보내지지 않고, Enter 한 번에 전부 한 메시지로 가는지.
/// MSM_CODEX_LIVE=1 · MSM_CLAUDE_LIVE=1 일 때만 돈다. Claude 는 clone_config.py 로 만든 시험용 설정과 토큰을 쓴다.
/// </summary>
public sealed class PasteLiveTests(ITestOutputHelper output)
{
    // 첫 줄만 먼저 보내지면 "알겠다" 류의 답이 나오고, 셋째 줄의 지시는 다음 턴이 된다.
    private const string Message = "첫째 줄: 비밀 숫자는 7입니다.\n둘째 줄: 비밀 숫자에 5를 더하세요.\n셋째 줄: Reply with the resulting number only, nothing else.";

    private const string Busy = @"esc to interrupt|Esc to interrupt|Working \(";

    private void PasteThenSubmit(LiveTerminal term)
    {
        var before = term.Text.Length;
        term.Write(Session.PasteSequence(Message));
        Thread.Sleep(2500);
        var afterPaste = term.Text[before..];
        output.WriteLine("붙여 넣은 뒤: " + Tail(afterPaste));
        Assert.False(Regex.IsMatch(afterPaste, Busy), "Enter 전에 보내지면 안 된다");
        term.Write("\r");
        var from = before + afterPaste.Length;
        // Codex 는 사용자 hooks.json 을 처음 보면 훅 검토를 묻는다. 믿지 않고(훅 실행 없이) 계속한다.
        var next = term.WaitFor(@"(?<![0-9])12(?![0-9])|without.{0,3}trusting|need review", TimeSpan.FromSeconds(120), since: from);
        if (Regex.IsMatch(next[from..], "without.{0,3}trusting"))
        {
            term.Write("3");
            Thread.Sleep(700);
            if (Regex.IsMatch(term.Text[^400..], "without.{0,3}trusting")) term.Write("\r");
        }
        else if (Regex.IsMatch(next[from..], "need review"))
        {
            // 0.174 는 훅 검토 화면을 띄운다. 닫고(esc), 남은 메시지를 다시 보낸다.
            term.Write("\u001b");
            Thread.Sleep(1500);
            output.WriteLine("훅 검토 닫은 뒤: " + Tail(term.Text));
            if (!Regex.IsMatch(term.Text[from..], Busy)) term.Write("\r");
        }
        // 답 줄은 글머리 표(Claude ● · Codex •) 뒤에 온다. 진행 표시의 숫자와 헷갈리지 않게 표까지 본다.
        var answer = term.WaitFor(@"[●•⏺]\s*12(?![0-9])", TimeSpan.FromSeconds(120), since: from);
        output.WriteLine("답 끝부분: " + Tail(answer));
    }

    [CodexLiveFact]
    public void Codex_takes_a_multi_line_paste_as_one_message()
    {
        var exe = AgentProcess.Locate("codex", null) ?? throw new InvalidOperationException("codex 가 PATH 에 없습니다");
        var codex = new CodexAdapter(exe) { ExtraArguments = ["-c", "check_for_update_on_startup=false"] };
        var work = Path.Combine(Path.GetTempPath(), "msm-paste-codex-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var record = new SessionRecord { Agent = "codex", WorkingDirectory = work, Title = "paste" };
        codex.Initialize(record);
        try
        {
            using var term = new LiveTerminal(codex.Prepare(record, 120, 40).StartInfo);
            var screen = term.WaitFor(@"trust|Trust|context left|for shortcuts", TimeSpan.FromSeconds(60));
            if (Regex.IsMatch(screen, "trust|Trust"))
            {
                term.Write("\r");
                term.WaitFor(@"context left|for shortcuts", TimeSpan.FromSeconds(30), since: screen.Length);
            }
            Thread.Sleep(1000);
            PasteThenSubmit(term);
        }
        finally
        {
            codex.Bind(record, new HashSet<string>());
            if (!codex.NeedsBinding(record)) RunCodex(["delete", "--force", record.AgentSessionId]);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    [ClaudeLiveFact]
    public void Claude_takes_a_multi_line_paste_as_one_message()
    {
        var exe = AgentProcess.Locate("claude", null) ?? throw new InvalidOperationException("claude 가 PATH 에 없습니다");
        var config = Path.Combine(Path.GetTempPath(), "msm-e2e-config");
        var token = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".msm-e2e-token")).Trim();
        var work = Path.Combine(Path.GetTempPath(), "msm-paste-claude-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        TrustFolder(config, work);
        var oldConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var oldToken = Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN");
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", config);
        Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", token);
        try
        {
            var claude = new ClaudeAdapter(exe);
            var record = new SessionRecord { Agent = "claude", WorkingDirectory = work, Title = "paste" };
            ((IAgentAdapter)claude).Initialize(record);
            using var term = new LiveTerminal(claude.Prepare(record, 120, 40).StartInfo);
            // 처음 여는 폴더면 신뢰 질문, 처음 쓰는 설정이면 안내 화면이 먼저 나온다.
            var ready = @"for shortcuts|\? for|bypass permissions|accept edits|plan mode|shift\+tab to cycle";
            var screen = term.WaitFor(@"trust|Trust|" + ready + "|Press Enter|Esc to", TimeSpan.FromSeconds(90));
            var seen = 0;
            for (var i = 0; i < 5; i++)
            {
                var fresh = term.Text[seen..];
                if (Regex.IsMatch(fresh, ready) && !Regex.IsMatch(fresh, "trust|Trust|Press Enter|esc to close")) break;
                seen = term.Text.Length;
                // 공지 창(예: Autocompact 안내)은 고르지 않고 닫는다.
                if (Regex.IsMatch(fresh, "esc to close"))
                {
                    term.Write("\u001b");
                    Thread.Sleep(2000);
                    continue;
                }
                // 신뢰 질문은 기본 선택이 "No, exit" 다(2.1.3xx). 아래로 옮겨 "Yes" 를 고른다. 안내 화면은 Enter 로 넘긴다.
                if (Regex.IsMatch(fresh, "Trust this folder|trust the files"))
                {
                    var yes = Regex.IsMatch(fresh, @"❯\s*(1\.\s*)?Yes");
                    if (!yes) term.Write("\u001b[B");
                    Thread.Sleep(400);
                }
                term.Write("\r");
                Thread.Sleep(3000);
            }
            output.WriteLine("준비 화면: " + Tail(term.Text));
            Thread.Sleep(1500);
            PasteThenSubmit(term);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", oldConfig);
            Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", oldToken);
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    // 신뢰 질문을 건너뛰게 시험용 설정에 폴더를 미리 넣는다(clone_config.py 의 신뢰 폴더와 같은 방식).
    private static void TrustFolder(string config, string folder)
    {
        var file = Path.Combine(config, ".claude.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.Exists(file) ? File.ReadAllText(file) : "{}")!.AsObject();
        var projects = root["projects"] as System.Text.Json.Nodes.JsonObject ?? [];
        root["projects"] = projects;
        projects[folder.Replace('\\', '/')] = new System.Text.Json.Nodes.JsonObject { ["hasTrustDialogAccepted"] = true, ["allowedTools"] = new System.Text.Json.Nodes.JsonArray() };
        File.WriteAllText(file, root.ToJsonString());
    }

    private static string Tail(string s) => s.Length <= 400 ? s : s[^400..];

    private static void RunCodex(IReadOnlyList<string> args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(AgentProcess.Locate("codex", null)!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        if (!p.WaitForExit(20000)) p.Kill(entireProcessTree: true);
    }
}

public sealed class ClaudeLiveFactAttribute : FactAttribute
{
    public ClaudeLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MSM_CLAUDE_LIVE") != "1") Skip = "MSM_CLAUDE_LIVE=1 일 때만 실제 claude 로 돕니다(시험용 설정 · 토큰 필요)";
    }
}
