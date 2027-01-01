using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>같은 과제 겨루기: 참가자 상태 · 교차 리뷰어 · 첫 지시를 넘기는 인자.</summary>
public sealed class ContestTests : TempDirTest
{
    private static Contest Race(params string[] kinds)
    {
        var c = new Contest { Name = "race-1", Task = "add Parse()", Root = @"D:\work\api" };
        foreach (var k in kinds)
            c.Contestants.Add(new Contestant { Kind = k, SessionId = "s-" + k, Folder = @"D:\work\api-worktrees\race-1-" + k, Branch = "msm/race-1-" + k });
        return c;
    }

    [Fact]
    public void Leftovers_are_the_contestants_not_picked_and_not_yet_removed()
    {
        var c = Race("claude", "codex", "agy");
        Assert.Empty(c.Leftovers);
        c.PickedSessionId = "s-codex";
        Assert.Equal(["claude", "agy"], c.Leftovers.Select(x => x.Kind));
        c.For("s-claude")!.Removed = true;
        Assert.Equal(["agy"], c.Leftovers.Select(x => x.Kind));
    }

    [Fact]
    public void Contestants_finish_on_waiting_after_work_and_Codex_on_its_turn_end_alone()
    {
        var c = Race("claude", "codex", "agy");
        var now = DateTimeOffset.Now;
        // Claude: 일을 보기 전의 대기(첫 화면)는 끝이 아니다.
        Assert.False(c.OnActivity("s-claude", AgentActivity.Waiting, now));
        Assert.Equal(ContestantState.Starting, c.For("s-claude")!.State);
        c.OnActivity("s-claude", AgentActivity.Working, now);
        c.OnActivity("s-claude", AgentActivity.NeedsInput, now);
        Assert.Equal(ContestantState.Working, c.For("s-claude")!.State);
        c.OnActivity("s-claude", AgentActivity.Waiting, now);
        Assert.Equal(ContestantState.Done, c.For("s-claude")!.State);
        // 끝난 뒤에 오는 상태는 무시한다(사용자가 그 세션에서 더 일해도).
        Assert.False(c.OnActivity("s-claude", AgentActivity.Working, now));

        // Codex 는 시작 신호가 없어 턴 끝 알림만 온다.
        c.OnActivity("s-codex", AgentActivity.Waiting, now);
        Assert.Equal(ContestantState.Done, c.For("s-codex")!.State);
        Assert.False(c.AllFinished);
        Assert.Equal(2, c.FinishedCount);

        c.OnActivity("s-agy", AgentActivity.Failed, now);
        Assert.True(c.AllFinished);
        Assert.False(c.OnActivity("nobody", AgentActivity.Working, now));
    }

    [Fact]
    public void Each_is_reviewed_by_the_others_that_finished()
    {
        var c = Race("claude", "codex", "agy");
        var now = DateTimeOffset.Now;
        c.OnActivity("s-claude", AgentActivity.Working, now);
        c.OnActivity("s-claude", AgentActivity.Waiting, now);
        c.OnActivity("s-codex", AgentActivity.Waiting, now);
        c.OnGone("s-agy", now);
        Assert.Equal(["codex"], c.ReviewersFor(c.For("s-claude")!));
        Assert.Equal(["claude"], c.ReviewersFor(c.For("s-codex")!));
        Assert.Equal(ContestantState.Gone, c.For("s-agy")!.State);

        Assert.Equal("codex", Reviewers.NameFor(["codex"]));
        Assert.Equal("both", Reviewers.NameFor(["agy", "codex"]));
        Assert.Equal("agy+claude", Reviewers.NameFor(["claude", "agy"]));
        Assert.Equal("all", Reviewers.NameFor(["claude", "agy", "codex"]));
        Assert.Null(Reviewers.NameFor([]));
    }

    [Fact]
    public void Elapsed_counts_from_the_first_work_and_the_line_shows_only_what_is_known()
    {
        var c = Race("codex").Contestants[0];
        Assert.Equal("", Contest.NumbersText(c));
        var race = Race("claude", "codex");
        var t0 = DateTimeOffset.Now;
        race.OnActivity("s-claude", AgentActivity.Working, t0);
        race.OnActivity("s-claude", AgentActivity.Working, t0.AddSeconds(30));
        race.OnActivity("s-claude", AgentActivity.Waiting, t0.AddSeconds(95));
        var claude = race.For("s-claude")!;
        Assert.Equal(TimeSpan.FromSeconds(95), Contest.Elapsed(claude));
        claude.Lines = (2, 40, 3);
        claude.Tokens = new Usage.TaskTokens(1200, 0, 56);
        var text = Contest.NumbersText(claude);
        Assert.Contains("+40 -3", text);
        Assert.Contains("1,200", text);
        // 시작을 못 본 Codex 는 시간을 지어내지 않는다.
        race.OnActivity("s-codex", AgentActivity.Waiting, t0);
        Assert.Null(Contest.Elapsed(race.For("s-codex")!));
    }

    [Fact]
    public async Task Checks_run_one_at_a_time_and_only_for_those_that_finished()
    {
        var race = Race("claude", "codex", "agy");
        race.For("s-claude")!.State = race.For("s-codex")!.State = ContestantState.Done;
        race.For("s-agy")!.State = ContestantState.Failed;
        int now = 0, most = 0;
        var folders = new List<string>();
        var checker = new ContestChecker(async (folder, _, _) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref now));
            lock (folders) folders.Add(folder);
            await Task.Delay(50);
            Interlocked.Decrement(ref now);
            var ok = folder.EndsWith("claude");
            return new VerifyResult(ok, ok ? 0 : 3, false, "out");
        });
        await Task.WhenAll(race.Contestants.Select(c => checker.CheckAsync(c, "test")));
        Assert.Equal(1, most);
        Assert.Equal(2, folders.Count);
        Assert.Equal(ContestCheck.Passed, race.For("s-claude")!.Check);
        Assert.Equal(ContestCheck.Failed, race.For("s-codex")!.Check);
        Assert.Contains("3", Contest.CheckText(race.For("s-codex")!));
        Assert.Equal(ContestCheck.None, race.For("s-agy")!.Check);
        Assert.Equal(2, race.CheckSummary().Split(" · ").Length);
        await checker.CheckAsync(race.For("s-claude")!, "  ");
        Assert.Equal(2, folders.Count);
    }

    [Fact]
    public async Task Stopping_a_check_waits_for_it_to_end_and_frees_the_next()
    {
        var race = Race("claude", "codex");
        foreach (var c in race.Contestants) c.State = ContestantState.Done;
        var ended = false;
        var started = new TaskCompletionSource();
        var checker = new ContestChecker(async (folder, _, ct) =>
        {
            if (folder.EndsWith("codex")) return new VerifyResult(true, 0, false, "");
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { ended = true; }
            throw new InvalidOperationException();
        });
        var first = checker.CheckAsync(race.Contestants[0], "test");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = checker.CheckAsync(race.Contestants[1], "test");
        Assert.Equal(ContestCheck.Queued, race.Contestants[1].Check);
        await checker.StopAsync(race.Contestants[0]).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(ended);
        Assert.False(checker.IsRunning(race.Contestants[0]));
        Assert.Equal(ContestCheck.None, race.Contestants[0].Check);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ContestCheck.Passed, race.Contestants[1].Check);
    }

    [Fact]
    public void The_prompt_tells_every_CLI_the_verify_command_only_when_there_is_one()
    {
        Assert.Contains("dotnet test", Contest.Prompt("x", 2, "dotnet test"));
        Assert.DoesNotContain("`", Contest.Prompt("x", 2));
    }

    [Fact]
    public void Prompt_and_merge_command()
    {
        var c = Race("claude", "codex");
        var prompt = Contest.Prompt("  add Parse()\n", 2);
        Assert.Contains("add Parse()", prompt);
        Assert.Contains("2", prompt.Split('\n')[0]);
        Assert.Equal("git -C \"D:\\work\\api\" merge msm/race-1-codex", c.MergeCommand(c.For("s-codex")!));
        Assert.Equal("race-1-agy", Contest.WorktreeName("race-1", "agy"));
        Assert.True(Git.GitWorktree.IsValidName(Contest.WorktreeName(Contest.SuggestName(DateTime.Now), "claude")));
    }

    [Fact]
    public void The_first_instruction_is_passed_once_where_each_CLI_reads_it()
    {
        var env = () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var record = new SessionRecord { Title = "api", WorkingDirectory = Dir, InitialPrompt = "fix it\nplease" };
        var claude = new ClaudeAdapter(@"C:\tools\claude.exe", Path.Combine(Dir, "claude"), env)
        {
            HookSettingsDirectory = Dir,
            VaultExecutable = @"C:\app\msm.exe",
            ReviewUrl = s => "http://127.0.0.1:1/delegate/t/" + s.Id,
        };
        var args = claude.Prepare(record, 80, 24).StartInfo.Arguments.ToList();
        var at = args.IndexOf("fix it\nplease");
        Assert.True(at >= 0);
        Assert.True(at < args.IndexOf("--mcp-config"), "the prompt must come before the variadic options");
        Assert.True(at < args.IndexOf("--allowedTools"));
        Assert.Null(record.InitialPrompt);
        Assert.DoesNotContain("fix it\nplease", claude.Prepare(record, 80, 24).StartInfo.Arguments);

        var codexRecord = new SessionRecord { WorkingDirectory = Dir, InitialPrompt = "fix it" };
        var codex = new CodexAdapter(@"C:\tools\codex.exe", Path.Combine(Dir, "codex"), env);
        Assert.Equal("fix it", codex.Prepare(codexRecord, 80, 24).StartInfo.Arguments[^1]);

        var agyRecord = new SessionRecord { WorkingDirectory = Dir, InitialPrompt = "-fix it" };
        var agy = new AgyAdapter(@"C:\tools\agy.exe", Path.Combine(Dir, "agy"), env);
        Assert.Contains("--prompt-interactive= -fix it", agy.Prepare(agyRecord, 80, 24).StartInfo.Arguments);
    }

    [Fact]
    public void Multi_line_arguments_are_flattened_when_cmd_runs_the_CLI()
    {
        Assert.Equal("a b", AgentProcess.CmdSafe("a\r\nb"));
        Assert.Equal("plain", AgentProcess.CmdSafe("plain"));
        var info = AgentProcess.StartInfo(@"C:\npm\codex.cmd", ["one\ntwo"], Dir, new Dictionary<string, string>(), 80, 24);
        Assert.DoesNotContain('\n', info.Arguments[^1]);
        Assert.Contains("one two", info.Arguments[^1]);
    }
}
