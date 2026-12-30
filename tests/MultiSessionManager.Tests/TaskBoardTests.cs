using System.Text.Json.Nodes;
using MultiSessionManager.Delegation;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>작업판: 올리고 · 맡기고 · 답으로 끝나고 · 기다려 모으기.</summary>
public sealed class TaskBoardTests
{
    private sealed class Rig
    {
        public readonly AppSettings Settings = new();
        public readonly List<Session> Sessions = [];
        public readonly HashSet<string> Busy = [];
        public readonly List<(string To, string Text)> Delivered = [];
        public readonly SessionRelay Relay;
        public readonly TaskBoard Board;
        public readonly Session Planner;
        public readonly Session Worker;

        public Rig(string? file = null)
        {
            Settings.Delegate.SessionTool = true;
            Settings.Delegate.SessionToolConfirm = false;
            Planner = Add("planner", "claude");
            Worker = Add("worker", "codex");
            Relay = new SessionRelay(() => Settings, () => Sessions, s => !Busy.Contains(s.Id), (s, text) =>
            {
                Delivered.Add((s.Id, text));
                Busy.Add(s.Id);
                return Task.FromResult(true);
            }, _ => true);
            Board = new TaskBoard(Relay, file);
        }

        public Session Add(string title, string agent)
        {
            var s = new Session(new SessionRecord { Title = title, Agent = agent, WorkingDirectory = @"D:\w\" + title });
            Sessions.Add(s);
            return s;
        }

        public Task<(string Text, bool IsError)> Call(Session from, string tool, JsonObject args) =>
            Board.HandleAsync(from, tool, args, (_, _, _) => Task.FromResult(true));

        public async Task<string> AddTask(string title, string detail = "")
        {
            var (text, error) = await Call(Planner, TaskBoard.AddTool, new JsonObject { ["title"] = title, ["detail"] = detail });
            Assert.False(error, text);
            return System.Text.RegularExpressions.Regex.Match(text, @"t-[0-9a-f]{4}").Value;
        }

        public string RequestIn(Session s) =>
            System.Text.RegularExpressions.Regex.Match(Delivered.Last(d => d.To == s.Id).Text, @"r-[0-9a-f]{8}").Value;
    }

    [Fact]
    public async Task Assigned_task_becomes_done_with_the_answer()
    {
        var rig = new Rig();
        var id = await rig.AddTask("write tests for Parse()", "tests/ParseTests.cs, all green");
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        Assert.False(error, text);
        var typed = rig.Delivered.Single().Text;
        Assert.Contains(id, typed);
        Assert.Contains("write tests for Parse()", typed);
        Assert.Contains("tests/ParseTests.cs", typed);
        Assert.Equal(BoardStatus.Doing, rig.Board.Tasks[0].Status);
        Assert.Equal("worker", rig.Board.Tasks[0].AssigneeTitle);

        var (answer, aerr) = await rig.Relay.HandleAsync(rig.Worker, SessionRelay.AnswerTool,
            new JsonObject { ["request_id"] = rig.RequestIn(rig.Worker), ["answer"] = "12 tests, all pass" }, (_, _, _) => Task.FromResult(true));
        Assert.False(aerr, answer);
        Assert.Equal(BoardStatus.Done, rig.Board.Tasks[0].Status);
        Assert.Equal("12 tests, all pass", rig.Board.Tasks[0].Result);
    }

    [Fact]
    public async Task List_waits_until_assigned_tasks_finish()
    {
        var rig = new Rig();
        var id = await rig.AddTask("docs");
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = rig.Worker.Id });
        var waiting = rig.Call(rig.Planner, TaskBoard.ListTool, new JsonObject { ["wait_seconds"] = 10 });
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        rig.Busy.Remove(rig.Worker.Id);
        await rig.Relay.OnTurnEndedAsync(rig.Worker, TimeSpan.Zero);
        var (list, _) = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(id, list);
        Assert.Contains("worker", list);
        Assert.Equal(BoardStatus.Done, rig.Board.Tasks[0].Status);
        Assert.Contains("answer_request", rig.Board.Tasks[0].Result);
    }

    [Fact]
    public async Task Closed_session_blocks_the_task_and_todo_frees_it()
    {
        var rig = new Rig();
        var id = await rig.AddTask("refactor");
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        rig.Relay.Forget(rig.Worker);
        Assert.Equal(BoardStatus.Blocked, rig.Board.Tasks[0].Status);
        var (_, error) = await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = id, ["status"] = "todo" });
        Assert.False(error);
        Assert.Null(rig.Board.Tasks[0].AssigneeId);
    }

    [Fact]
    public async Task Assign_follows_relay_rules()
    {
        var rig = new Rig();
        var id = await rig.AddTask("x");
        rig.Busy.Add(rig.Worker.Id);
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        Assert.True(error);
        Assert.Equal(BoardStatus.Todo, rig.Board.Tasks[0].Status);
        Assert.Empty(rig.Delivered);
        rig.Busy.Clear();
        rig.Settings.Delegate.SessionTool = false;
        (text, error) = await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        Assert.True(error, text);
        Assert.Empty(rig.Delivered);
    }

    [Fact]
    public async Task Bad_input_is_refused()
    {
        var rig = new Rig();
        Assert.True((await rig.Call(rig.Planner, TaskBoard.AddTool, new JsonObject { ["title"] = " " })).IsError);
        Assert.True((await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = "t-zzzz", ["session"] = "worker" })).IsError);
        var id = await rig.AddTask("y");
        Assert.True((await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = id, ["status"] = "maybe" })).IsError);
        for (var i = 1; i < TaskBoard.MaxTasks; i++) await rig.AddTask("t" + i);
        Assert.True((await rig.Call(rig.Planner, TaskBoard.AddTool, new JsonObject { ["title"] = "one too many" })).IsError);
        Assert.Equal(0, rig.Board.ClearFinished());
    }

    [Fact]
    public async Task Board_survives_a_restart_and_in_progress_becomes_blocked()
    {
        var file = Path.Combine(Path.GetTempPath(), "msm-board-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var rig = new Rig(file);
            var a = await rig.AddTask("kept");
            var b = await rig.AddTask("was running");
            await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = b, ["session"] = "worker" });
            var again = new Rig(file);
            Assert.Equal(2, again.Board.Tasks.Count);
            Assert.Equal(BoardStatus.Todo, again.Board.Tasks.Single(t => t.Id == a).Status);
            Assert.Equal(BoardStatus.Blocked, again.Board.Tasks.Single(t => t.Id == b).Status);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static void FakeSpawn(Rig rig, List<string> prompts, Func<string?>? refuse = null) =>
        rig.Board.Spawn = (from, task, agent, message, promptFor) =>
        {
            if (refuse?.Invoke() is { } why) return Task.FromResult<(BoardSpawn?, string?)>((null, why));
            var s = rig.Add($"repo · {task.Id} · {agent}", agent);
            var branch = "msm/board-" + task.Id[2..];
            if (promptFor(s, branch) is not { } prompt) { rig.Sessions.Remove(s); return Task.FromResult<(BoardSpawn?, string?)>((null, null)); }
            prompts.Add(prompt);
            return Task.FromResult<(BoardSpawn?, string?)>((new BoardSpawn(s, @"D:\w\repo", @"D:\w\repo-worktrees\board-" + task.Id[2..], branch), null));
        };

    [Fact]
    public async Task New_session_gets_its_own_worktree_and_the_task_as_first_prompt()
    {
        var rig = new Rig();
        var prompts = new List<string>();
        FakeSpawn(rig, prompts);
        var id = await rig.AddTask("add a parser", "src/Parser.cs");
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["new_session"] = "Codex" });
        Assert.False(error, text);
        Assert.Empty(rig.Delivered); // 붙여 넣지 않고 첫 입력으로 준다
        var prompt = Assert.Single(prompts);
        Assert.Contains("add a parser", prompt);
        Assert.Contains("msm/board-" + id[2..], prompt);
        Assert.Contains(id, prompt);
        var task = rig.Board.Tasks[0];
        Assert.Equal(BoardStatus.Doing, task.Status);
        Assert.Equal("msm/board-" + id[2..], task.Branch);
        Assert.True(task.HasWorktree);
        Assert.Equal(1, rig.Board.OpenWorktrees);
        Assert.Contains("merge msm/board-" + id[2..], task.MergeCommand);
        Assert.Contains("msm/board-", rig.Board.Describe());

        var worker = rig.Sessions.Last();
        // 새 세션이 처음 뜰 때(StartSession 이 Forget 을 부른다) 첫 입력 요청이 지워지면 안 된다. 다시 시작하면 지운다.
        rig.Relay.Forget(worker, starting: true);
        Assert.Equal(BoardStatus.Doing, task.Status);
        var requestId = System.Text.RegularExpressions.Regex.Match(prompt, @"r-[0-9a-f]{8}").Value;
        var (answer, aerr) = await rig.Relay.HandleAsync(worker, SessionRelay.AnswerTool,
            new JsonObject { ["request_id"] = requestId, ["answer"] = "committed parser" }, (_, _, _) => Task.FromResult(true));
        Assert.False(aerr, answer);
        Assert.Equal(BoardStatus.Done, task.Status);
        Assert.Equal("committed parser", task.Result);
        Assert.Equal(0, rig.Board.OpenWorktrees);

        // 한 번 뜬 뒤에 다시 시작하면 보통 요청처럼 닫힌다.
        var id2 = await rig.AddTask("second");
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id2, ["new_session"] = "claude" });
        var w2 = rig.Sessions.Last();
        rig.Relay.Forget(w2, starting: true);
        rig.Relay.Forget(w2, starting: true);
        Assert.Equal(BoardStatus.Blocked, rig.Board.Get(id2)!.Status);

        rig.Board.MarkWorktreeRemoved(id);
        Assert.False(task.HasWorktree);
        Assert.Contains("msm/board-" + id[2..], rig.Board.Describe());
    }

    [Fact]
    public async Task New_session_refusals_leave_the_task_todo()
    {
        var rig = new Rig();
        var prompts = new List<string>();
        var id = await rig.AddTask("x");
        Assert.True((await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["new_session"] = "claude" })).IsError); // 앱이 안 줌(꺼짐)
        FakeSpawn(rig, prompts, () => "not a repo");
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["new_session"] = "claude" });
        Assert.True(error);
        Assert.Equal("not a repo", text);
        rig.Settings.Delegate.SessionTool = false;
        FakeSpawn(rig, prompts);
        Assert.True((await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["new_session"] = "claude" })).IsError);
        Assert.Empty(prompts);
        Assert.Equal(2, rig.Sessions.Count); // 세션을 만들지 않았다
        Assert.Equal(BoardStatus.Todo, rig.Board.Tasks[0].Status);
        Assert.Null(rig.Board.Tasks[0].Branch);
    }

    [Fact]
    public async Task Worktree_info_survives_a_restart()
    {
        var file = Path.Combine(Path.GetTempPath(), "msm-board-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var rig = new Rig(file);
            FakeSpawn(rig, []);
            var id = await rig.AddTask("y");
            await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["new_session"] = "claude" });
            var t = new Rig(file).Board.Tasks.Single();
            Assert.Equal(BoardStatus.Blocked, t.Status);
            Assert.True(t.HasWorktree);
            Assert.NotNull(t.MergeCommand);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Board_tools_are_offered_with_the_session_tools()
    {
        foreach (var tool in TaskBoard.Tools) Assert.True(TaskBoard.Handles(tool));
        Assert.Equal(MultiSessionManager.Messaging.SlackCommandKind.Board, MultiSessionManager.Messaging.SlackCommand.Parse("작업판").Kind);
    }

    // ── 검증 통과 조건 ──

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), what);
    }

    private static async Task Answer(Rig rig, string text)
    {
        var (answer, error) = await rig.Relay.HandleAsync(rig.Worker, SessionRelay.AnswerTool,
            new JsonObject { ["request_id"] = rig.RequestIn(rig.Worker), ["answer"] = text }, (_, _, _) => Task.FromResult(true));
        Assert.False(error, answer);
        // 답한 뒤 턴이 끝나 입력을 기다린다.
        rig.Busy.Remove(rig.Worker.Id);
    }

    private static Rig VerifyRig(Queue<VerifyResult> results, List<(string Folder, string Command)> runs, int retries = 2)
    {
        var rig = new Rig();
        rig.Board.RepoVerify = folder => Task.FromResult<string?>(folder == rig.Worker.WorkingDirectory ? "dotnet test" : null);
        rig.Board.RunVerify = (folder, command) =>
        {
            runs.Add((folder, command));
            return Task.FromResult(results.Dequeue());
        };
        rig.Board.VerifyRetries = () => retries;
        return rig;
    }

    [Fact]
    public async Task Task_is_done_only_after_the_repo_check_passes()
    {
        var runs = new List<(string, string)>();
        var rig = VerifyRig(new Queue<VerifyResult>([new VerifyResult(true, 0, false, "ok")]), runs);
        var id = await rig.AddTask("fix Parse()");
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        Assert.False(error, text);
        Assert.Contains("`dotnet test`", rig.Delivered.Single().Text);

        await Answer(rig, "fixed");
        await Until(() => rig.Board.Tasks[0].Status == BoardStatus.Done, "passes → done");
        Assert.Equal([(rig.Worker.WorkingDirectory, "dotnet test")], runs);
        Assert.Equal("fixed", rig.Board.Tasks[0].Result);
        Assert.Contains("dotnet test", rig.Board.Tasks[0].VerifyNote);
        Assert.False(rig.Board.Tasks[0].Verifying);
    }

    [Fact]
    public async Task Failed_check_goes_back_to_the_same_session_with_the_output()
    {
        var runs = new List<(string, string)>();
        var rig = VerifyRig(new Queue<VerifyResult>([new VerifyResult(false, 1, false, "ParseTests.Empty FAILED"), new VerifyResult(true, 0, false, "")]), runs);
        var id = await rig.AddTask("fix Parse()");
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        var first = rig.RequestIn(rig.Worker);
        await Answer(rig, "fixed");

        await Until(() => rig.Board.Tasks[0].Retries == 1, "handed back");
        Assert.Equal(2, rig.Delivered.Count);
        var again = rig.Delivered[1];
        Assert.Equal(rig.Worker.Id, again.To);
        Assert.Contains("ParseTests.Empty FAILED", again.Text);
        Assert.Contains("dotnet test", again.Text);
        Assert.Contains(id, again.Text);
        var task = rig.Board.Tasks[0];
        Assert.Equal(BoardStatus.Doing, task.Status);
        Assert.Equal(1, task.Retries);
        Assert.NotEqual(first, task.RequestId);

        await Answer(rig, "fixed the empty case");
        await Until(() => task.Status == BoardStatus.Done, "second check passes");
        Assert.Equal(2, runs.Count);
        Assert.Equal("fixed the empty case", task.Result);
        Assert.Contains("1", task.VerifyNote);
    }

    [Fact]
    public async Task Check_that_keeps_failing_blocks_after_the_set_retries()
    {
        var runs = new List<(string, string)>();
        var rig = VerifyRig(new Queue<VerifyResult>([new VerifyResult(false, 1, false, "red"), new VerifyResult(false, -1, true, "still red")]), runs, retries: 1);
        var id = await rig.AddTask("fix Parse()");
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        await Answer(rig, "fixed");
        await Until(() => rig.Board.Tasks[0].Retries == 1, "one retry");
        await Answer(rig, "fixed again");
        await Until(() => rig.Board.Tasks[0].Status == BoardStatus.Blocked, "blocked after the retries");
        Assert.Equal(2, rig.Delivered.Count);
        Assert.Contains("still red", rig.Board.Tasks[0].VerifyNote);
        Assert.Contains("still red", rig.Board.Describe());

        // 횟수 0: 다시 맡기지 않고 바로 막힘.
        var runs0 = new List<(string, string)>();
        var rig0 = VerifyRig(new Queue<VerifyResult>([new VerifyResult(false, 2, false, "")]), runs0, retries: 0);
        var id0 = await rig0.AddTask("x");
        await rig0.Call(rig0.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id0, ["session"] = "worker" });
        await Answer(rig0, "done");
        await Until(() => rig0.Board.Tasks[0].Status == BoardStatus.Blocked, "no retries");
        Assert.Single(rig0.Delivered);
    }

    [Fact]
    public async Task Task_verify_adds_to_the_repo_check_and_no_command_means_no_check()
    {
        var runs = new List<(string Folder, string Command)>();
        var rig = VerifyRig(new Queue<VerifyResult>([new VerifyResult(true, 0, false, ""), new VerifyResult(true, 0, false, "")]), runs);
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AddTool, new JsonObject { ["title"] = "lint", ["verify"] = "npm run lint" });
        Assert.False(error, text);
        var id = System.Text.RegularExpressions.Regex.Match(text, @"t-[0-9a-f]{4}").Value;
        Assert.Contains("npm run lint", rig.Board.Describe());
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        // 에이전트가 준 명령은 사람이 정한 저장소 명령을 대신하지 못한다. 둘 다 돈다.
        Assert.Contains("`dotnet test`, `npm run lint`", rig.Delivered.Single().Text);
        await Answer(rig, "clean");
        await Until(() => rig.Board.Tasks[0].Status == BoardStatus.Done, "done");
        Assert.Equal(["dotnet test", "npm run lint"], runs.Select(r => r.Command));

        // 저장소에 명령이 없으면 검증 없이 답으로 끝난다.
        var other = rig.Add("other", "agy");
        var id2 = await rig.AddTask("docs");
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id2, ["session"] = "other" });
        Assert.DoesNotContain("`", rig.Delivered.Last().Text.Split("\n\n")[1]);
        await rig.Relay.HandleAsync(other, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = rig.RequestIn(other), ["answer"] = "ok" }, (_, _, _) => Task.FromResult(true));
        Assert.Equal(BoardStatus.Done, rig.Board.Tasks[1].Status);
        Assert.Equal(2, runs.Count);
    }

    [Fact]
    public async Task Repo_check_failing_stops_before_the_task_check()
    {
        var runs = new List<(string Folder, string Command)>();
        var rig = VerifyRig(new Queue<VerifyResult>([new VerifyResult(false, 1, false, "repo red")]), runs, retries: 0);
        var (text, _) = await rig.Call(rig.Planner, TaskBoard.AddTool, new JsonObject { ["title"] = "lint", ["verify"] = "exit 0" });
        var id = System.Text.RegularExpressions.Regex.Match(text, @"t-[0-9a-f]{4}").Value;
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        await Answer(rig, "done");
        await Until(() => rig.Board.Tasks[0].Status == BoardStatus.Blocked, "repo check blocks");
        Assert.Equal("dotnet test", runs.Single().Command);
        Assert.Contains("dotnet test", rig.Board.Tasks[0].VerifyNote);
    }

    [Fact]
    public async Task Closed_session_during_a_check_blocks_and_removed_task_is_left_alone()
    {
        var gate = new TaskCompletionSource<VerifyResult>();
        var rig = new Rig();
        rig.Board.RepoVerify = _ => Task.FromResult<string?>("dotnet test");
        rig.Board.RunVerify = (_, _) => gate.Task;
        var id = await rig.AddTask("fix");
        await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = "worker" });
        await Answer(rig, "fixed");
        await Until(() => rig.Board.Tasks[0].VerifyNote?.Contains("dotnet test") == true && rig.Board.Tasks[0].Verifying, "checking");
        rig.Board.Remove(id);
        gate.SetResult(new VerifyResult(false, 1, false, "red"));
        await Task.Delay(100);
        Assert.Empty(rig.Board.Tasks);
        Assert.Single(rig.Delivered);
    }

    [Fact]
    public void Verify_commands_are_kept_per_repository()
    {
        var o = new DelegateOptions();
        o.SetVerifyCommand(@"D:\repo\", "dotnet test");
        Assert.Equal("dotnet test", o.VerifyCommandFor(@"d:/repo"));
        Assert.Null(o.VerifyCommandFor(@"D:\other"));
        o.SetVerifyCommand(@"D:\repo", "  ");
        Assert.Null(o.VerifyCommandFor(@"D:\repo"));
        o.BoardVerifyRetries = 9;
        o.Normalize();
        Assert.Equal(DelegateOptions.BoardVerifyRetriesLimit, o.BoardVerifyRetries);
    }

    [Fact]
    public async Task Runner_reports_exit_code_output_and_timeout()
    {
        var dir = Directory.CreateTempSubdirectory("msm-verify").FullName;
        try
        {
            var ok = await VerifyRunner.RunAsync(dir, "echo hello", TimeSpan.FromSeconds(30));
            Assert.True(ok.Passed);
            Assert.Contains("hello", ok.Output);
            var bad = await VerifyRunner.RunAsync(dir, "echo broken 1>&2 & exit /b 3", TimeSpan.FromSeconds(30));
            Assert.False(bad.Passed);
            Assert.Equal(3, bad.ExitCode);
            Assert.Contains("broken", bad.Output);
            var quoted = await VerifyRunner.RunAsync(dir, "if \"%MSM_VERIFY%\"==\"1\" (echo \"from board\") else (exit /b 5)", TimeSpan.FromSeconds(30));
            Assert.True(quoted.Passed, quoted.Output);
            Assert.Contains("\"from board\"", quoted.Output);
            var slow = await VerifyRunner.RunAsync(dir, "ping -n 30 127.0.0.1 >nul", TimeSpan.FromSeconds(1));
            Assert.True(slow.TimedOut);
            Assert.False(slow.Passed);
            Assert.False((await VerifyRunner.RunAsync(Path.Combine(dir, "nope"), "echo x", TimeSpan.FromSeconds(5))).Passed);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ── 일 사이 순서와 맡기기 예약 ──

    private static Task<(string Text, bool IsError)> Assign(Rig rig, string id, string session, bool wait = false) =>
        rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = id, ["session"] = session, ["wait"] = wait });

    private static async Task<string> AddAfter(Rig rig, string title, string after)
    {
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AddTool, new JsonObject { ["title"] = title, ["after"] = after });
        Assert.False(error, text);
        return System.Text.RegularExpressions.Regex.Match(text, @"t-[0-9a-f]{4}").Value;
    }

    [Fact]
    public async Task Task_waits_for_earlier_tasks_and_the_app_hands_it_over()
    {
        var rig = new Rig();
        var helper = rig.Add("helper", "agy");
        var a = await rig.AddTask("schema");
        var b = await AddAfter(rig, "api on the schema", a);
        Assert.Equal([a], rig.Board.Get(b)!.After);

        Assert.False((await Assign(rig, a, "worker")).IsError);
        var (queued, error) = await Assign(rig, b, "helper");
        Assert.False(error, queued);
        Assert.Contains(a, queued);
        Assert.DoesNotContain(rig.Delivered, d => d.To == helper.Id); // 아직 넣지 않았다
        Assert.Equal(BoardStatus.Todo, rig.Board.Get(b)!.Status);
        Assert.Contains("helper", rig.Board.Describe());

        await rig.Board.PumpAsync();
        Assert.DoesNotContain(rig.Delivered, d => d.To == helper.Id); // 앞선 일이 진행 중

        await Answer(rig, "schema done");
        await Until(() => rig.Delivered.Any(d => d.To == helper.Id), "끝나자마자 맡김");
        Assert.Contains("api on the schema", rig.Delivered.Last(d => d.To == helper.Id).Text);
        var task = rig.Board.Get(b)!;
        Assert.Equal(BoardStatus.Doing, task.Status);
        Assert.Equal("helper", task.AssigneeTitle);
        Assert.Null(task.Queue);
    }

    [Fact]
    public async Task Several_tasks_for_one_busy_session_run_one_after_another()
    {
        var rig = new Rig();
        var a = await rig.AddTask("first");
        var b = await rig.AddTask("second");
        Assert.False((await Assign(rig, a, "worker")).IsError);
        // wait 없이는 예전처럼 거절, wait 면 예약
        Assert.True((await Assign(rig, b, "worker")).IsError);
        var (text, error) = await Assign(rig, b, "worker", wait: true);
        Assert.False(error, text);
        Assert.Single(rig.Delivered);

        await Answer(rig, "first done");
        await rig.Board.PumpAsync();
        Assert.Equal(2, rig.Delivered.Count);
        Assert.Contains("second", rig.Delivered[1].Text);
        Assert.Equal(BoardStatus.Done, rig.Board.Get(a)!.Status);
        Assert.Equal(BoardStatus.Doing, rig.Board.Get(b)!.Status);
    }

    [Fact]
    public async Task Unknown_earlier_task_is_refused()
    {
        var rig = new Rig();
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AddTool, new JsonObject { ["title"] = "x", ["after"] = "t-zzzz" });
        Assert.True(error, text);
        Assert.Empty(rig.Board.Tasks);
        var a = await rig.AddTask("a");
        var b = await AddAfter(rig, "b", $"{a}, {a.ToUpperInvariant()}");
        Assert.Equal([a], rig.Board.Get(b)!.After);
    }

    [Fact]
    public async Task Removing_an_unfinished_earlier_task_drops_the_queue_but_a_finished_one_does_not()
    {
        var rig = new Rig();
        var helper = rig.Add("helper", "agy");
        var a = await rig.AddTask("a");
        var b = await AddAfter(rig, "b", a);
        await Assign(rig, b, "helper");
        rig.Board.Remove(a);
        var task = rig.Board.Get(b)!;
        Assert.Null(task.Queue);
        Assert.Empty(task.After);
        Assert.Contains(a, task.Result);

        var c = await rig.AddTask("c");
        var d = await AddAfter(rig, "d", c);
        await Assign(rig, d, "helper");
        Assert.False((await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = c, ["status"] = "done" })).IsError);
        await Until(() => rig.Delivered.Any(x => x.To == helper.Id), "손으로 끝남이 되어도 맡김");
        rig.Board.ClearFinished();
        Assert.Equal(BoardStatus.Doing, rig.Board.Get(d)!.Status);
    }

    [Fact]
    public async Task Blocked_earlier_task_holds_the_queue_and_update_drops_it()
    {
        var rig = new Rig();
        var helper = rig.Add("helper", "agy");
        var a = await rig.AddTask("a");
        var b = await AddAfter(rig, "b", a);
        await Assign(rig, b, "helper");
        await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = a, ["status"] = "blocked" });
        await rig.Board.PumpAsync();
        Assert.Empty(rig.Delivered);
        Assert.Contains(a, rig.Board.QueueText(rig.Board.Get(b)!));
        await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = b, ["status"] = "todo" });
        Assert.Null(rig.Board.Get(b)!.Queue);
        Assert.False(rig.Board.HasQueued);
    }

    [Fact]
    public async Task Queue_asks_once_when_queued_and_not_when_handed_over()
    {
        var rig = new Rig();
        rig.Settings.Delegate.SessionToolConfirm = true;
        rig.Add("helper", "agy");
        var asked = new List<string>();
        var a = await rig.AddTask("a");
        var b = await AddAfter(rig, "b", a);
        var (text, error) = await rig.Board.HandleAsync(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = b, ["session"] = "helper" },
            (_, to, message) => { asked.Add(to.Title); return Task.FromResult(false); });
        Assert.True(error, text);
        Assert.Null(rig.Board.Get(b)!.Queue);
        (text, error) = await rig.Board.HandleAsync(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = b, ["session"] = "helper" },
            (_, to, message) => { asked.Add(to.Title); return Task.FromResult(true); });
        Assert.False(error, text);
        await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = a, ["status"] = "done" });
        await Until(() => rig.Board.Get(b)!.Status == BoardStatus.Doing, "확인 없이 맡김");
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task Queued_new_session_starts_from_the_earlier_branch()
    {
        var rig = new Rig();
        var prompts = new List<string>();
        var starts = new List<string?>();
        FakeSpawn(rig, prompts);
        var inner = rig.Board.Spawn!;
        rig.Board.Spawn = (from, task, agent, message, promptFor) => { starts.Add(task.StartBranch); return inner(from, task, agent, message, promptFor); };
        var a = await rig.AddTask("model");
        var b = await AddAfter(rig, "view on the model", a);
        Assert.False((await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = a, ["new_session"] = "codex" })).IsError);
        var (text, error) = await rig.Call(rig.Planner, TaskBoard.AssignTool, new JsonObject { ["task_id"] = b, ["new_session"] = "claude" });
        Assert.False(error, text);
        Assert.Single(prompts);

        var worker = rig.Sessions.Last();
        var requestId = System.Text.RegularExpressions.Regex.Match(prompts[0], @"r-[0-9a-f]{8}").Value;
        await rig.Relay.HandleAsync(worker, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = requestId, ["answer"] = "committed" }, (_, _, _) => Task.FromResult(true));
        await Until(() => prompts.Count == 2, "새 세션으로 이어 맡김");
        Assert.Equal([null, "msm/board-" + a[2..]], starts);
        Assert.Contains("msm/board-" + a[2..], prompts[1]);
        Assert.Equal(BoardStatus.Doing, rig.Board.Get(b)!.Status);
        Assert.NotNull(rig.Board.Get(b)!.Branch);
    }

    [Fact]
    public async Task Order_and_queue_survive_a_restart()
    {
        var file = Path.Combine(Path.GetTempPath(), "msm-board-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var rig = new Rig(file);
            rig.Add("helper", "agy");
            var a = await rig.AddTask("a");
            var b = await AddAfter(rig, "b", a);
            await Assign(rig, b, "helper");
            var t = new Rig(file).Board.Get(b)!;
            Assert.Equal([a], t.After);
            Assert.NotNull(t.Queue);
            Assert.Equal(BoardStatus.Todo, t.Status);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // ── 작업판 알림 ──

    [Fact]
    public async Task Events_tell_done_retry_blocked_queued_and_all_done_once()
    {
        var runs = new List<(string, string)>();
        var rig = VerifyRig(new Queue<VerifyResult>([new VerifyResult(false, 1, false, "boom"), new VerifyResult(false, 1, false, "line\nstill broken")]), runs, retries: 1);
        var helper = rig.Add("helper", "agy");
        var events = new List<BoardEvent>();
        rig.Board.Event += events.Add;
        var a = await rig.AddTask("a");
        var b = await AddAfter(rig, "b", a);
        await Assign(rig, a, "worker");
        await Assign(rig, b, "helper");

        await Answer(rig, "did a");
        await Until(() => events.Any(e => e.Kind == BoardEventKind.Retry), "다시 맡김 알림");
        await Answer(rig, "fixed a");
        await Until(() => events.Any(e => e.Kind == BoardEventKind.Blocked), "막힘 알림");
        Assert.Equal(BoardStatus.Blocked, rig.Board.Get(a)!.Status);
        Assert.Contains("still broken", Messaging.SlackBoard.Body(events.Last(e => e.Kind == BoardEventKind.Blocked)));
        Assert.DoesNotContain(events, e => e.Kind == BoardEventKind.AllDone); // b 가 예약된 채 남았다

        // 사람이 a 를 손으로 끝냄 → 예약대로 b 를 맡김 → b 가 답하면 모두 끝남 한 번
        rig.Board.RepoVerify = _ => Task.FromResult<string?>(null);
        await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = a, ["status"] = "done" });
        await Until(() => events.Any(e => e.Kind == BoardEventKind.AutoAssigned), "예약대로 맡김 알림");
        var request = System.Text.RegularExpressions.Regex.Match(rig.Delivered.Last(d => d.To == helper.Id).Text, @"r-[0-9a-f]{8}").Value;
        await rig.Relay.HandleAsync(helper, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = request, ["answer"] = "did b" }, (_, _, _) => Task.FromResult(true));
        var all = Assert.Single(events, e => e.Kind == BoardEventKind.AllDone);
        Assert.Equal(2, all.Done);
        Assert.Equal(0, all.Blocked);
        Assert.Equal([BoardEventKind.Retry, BoardEventKind.Blocked, BoardEventKind.AutoAssigned, BoardEventKind.Done, BoardEventKind.AllDone], events.Select(e => e.Kind));

        var post = Messaging.SlackBoard.Post(events[3]);
        Assert.Contains(b, post.Text);
        Assert.Contains("did b", post.Blocks!.ToJsonString());
        Assert.Contains("helper", post.Blocks!.ToJsonString());
        Assert.DoesNotContain("<", Messaging.SlackBoard.Post(new BoardEvent(BoardEventKind.Done, new BoardTask { Id = "t-1", Title = "x", Result = "a<b>" })).Blocks!.ToJsonString().Replace("\\u003C", "<").Replace("&lt;", ""));
    }

    [Fact]
    public async Task Late_answer_to_a_finished_task_is_not_told_again()
    {
        var rig = new Rig();
        var events = new List<BoardEvent>();
        rig.Board.Event += events.Add;
        var id = await rig.AddTask("x");
        await Assign(rig, id, "worker");
        var request = rig.RequestIn(rig.Worker);
        rig.Busy.Remove(rig.Worker.Id);
        await rig.Relay.OnTurnEndedAsync(rig.Worker, TimeSpan.Zero);
        Assert.Equal([BoardEventKind.Done, BoardEventKind.AllDone], events.Select(e => e.Kind));
        await rig.Relay.HandleAsync(rig.Worker, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = request, ["answer"] = "late" }, (_, _, _) => Task.FromResult(true));
        Assert.Equal(2, events.Count);
        Assert.Equal("late", rig.Board.Get(id)!.Result);
    }

    // ── 일마다 시간과 토큰 ──

    [Fact]
    public async Task Finished_task_keeps_its_time_and_tokens_and_tells_after_counting()
    {
        var rig = new Rig();
        var clock = new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.FromHours(9));
        rig.Board.Now = () => clock;
        var measured = new List<(DateTimeOffset From, DateTimeOffset To)>();
        rig.Board.MeasureTokens = (task, from, to) =>
        {
            measured.Add((from, to));
            return Task.FromResult<MultiSessionManager.Usage.TaskTokens?>(new(1200, 34000, 560));
        };
        var events = new List<BoardEvent>();
        rig.Board.Event += events.Add;
        var id = await rig.AddTask("x");
        await Assign(rig, id, "worker");
        Assert.Contains("0초", rig.Board.Describe());
        clock = clock.AddMinutes(12).AddSeconds(3);
        await Answer(rig, "done");
        await Until(() => events.Count == 2, "센 뒤 알림");
        var task = rig.Board.Get(id)!;
        Assert.Equal(TimeSpan.FromSeconds(723), task.Elapsed(clock));
        Assert.Equal(new MultiSessionManager.Usage.TaskTokens(1200, 34000, 560), task.Tokens);
        Assert.Equal(task.StartedAt, measured.Single().From);
        var line = rig.Board.Describe();
        Assert.Contains("12분 3초", line);
        Assert.Contains("1,200", line);
        Assert.Contains("34,000", line);
        Assert.Contains("560", MultiSessionManager.Messaging.SlackBoard.Body(events[0]));
        var all = events[1];
        Assert.Equal(BoardEventKind.AllDone, all.Kind);
        Assert.Equal(TimeSpan.FromSeconds(723), all.Time);
        Assert.Equal(35760, all.Tokens!.Total);
        Assert.Contains("12분 3초", MultiSessionManager.Messaging.SlackBoard.Body(all));
        Assert.Contains("34,000", MultiSessionManager.Messaging.SlackBoard.Body(all));

        await rig.Call(rig.Planner, TaskBoard.UpdateTool, new JsonObject { ["task_id"] = id, ["status"] = "todo" });
        Assert.Null(task.StartedAt);
        Assert.Null(task.Tokens);
    }

    [Fact]
    public void Claude_transcript_counts_each_reply_once_inside_the_window()
    {
        var file = Path.Combine(Path.GetTempPath(), "msm-tokens-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            static string Line(string at, string id, int input, int create, int read, int output) =>
                $$$$"""{"type":"assistant","timestamp":"{{{{at}}}}","message":{"id":"{{{{id}}}}","usage":{"input_tokens":{{{{input}}}},"cache_creation_input_tokens":{{{{create}}}},"cache_read_input_tokens":{{{{read}}}},"output_tokens":{{{{output}}}}}}}""";
            File.WriteAllLines(file,
            [
                Line("2026-12-30T00:00:00Z", "m0", 9, 9, 9, 9),          // 구간 앞
                Line("2026-12-30T00:01:00Z", "m1", 2, 100, 1000, 50),
                Line("2026-12-30T00:01:01Z", "m1", 2, 100, 1000, 50),    // 같은 응답의 다음 조각
                "not json",
                Line("2026-12-30T00:02:00Z", "m2", 3, 0, 2000, 70),
                Line("2026-12-30T00:09:00Z", "m3", 9, 9, 9, 9),          // 구간 뒤
            ]);
            var t = MultiSessionManager.Usage.TaskUsage.Claude(file, DateTimeOffset.Parse("2026-12-30T00:00:30Z"), DateTimeOffset.Parse("2026-12-30T00:05:00Z"))!;
            Assert.Equal(new MultiSessionManager.Usage.TaskTokens(105, 3000, 120), t);
            Assert.Null(MultiSessionManager.Usage.TaskUsage.Claude(file + ".none", DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Codex_rollout_counts_the_growth_of_the_running_total()
    {
        var file = Path.Combine(Path.GetTempPath(), "msm-tokens-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            static string Line(string at, int input, int cached, int output) =>
                "{\"timestamp\":\"" + at + "\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"input_tokens\":" + input + ",\"cached_input_tokens\":" + cached + ",\"output_tokens\":" + output + "}}}}";
            File.WriteAllLines(file,
            [
                Line("2026-12-30T00:00:00Z", 1000, 800, 10),
                Line("2026-12-30T00:02:00Z", 5000, 3000, 300),
                Line("2026-12-30T00:03:00Z", 9000, 6000, 500),
                Line("2026-12-30T00:20:00Z", 99999, 9999, 9999),
            ]);
            var t = MultiSessionManager.Usage.TaskUsage.Codex(file, DateTimeOffset.Parse("2026-12-30T00:01:00Z"), DateTimeOffset.Parse("2026-12-30T00:10:00Z"))!;
            // 끝 (9000-6000, 6000, 500) - 앞 (1000-800, 800, 10)
            Assert.Equal(new MultiSessionManager.Usage.TaskTokens(2800, 5200, 490), t);
            Assert.Equal(new MultiSessionManager.Usage.TaskTokens(0, 0, 0),
                MultiSessionManager.Usage.TaskUsage.Codex(file, DateTimeOffset.Parse("2026-12-31T00:00:00Z"), DateTimeOffset.Parse("2026-12-31T01:00:00Z")));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Unanswered_task_asks_once_and_holds_later_tasks_until_confirmed()
    {
        var rig = new Rig();
        var helper = rig.Add("helper", "agy");
        var a = await rig.AddTask("a");
        var b = await AddAfter(rig, "b", a);
        await Assign(rig, a, "worker");
        await Assign(rig, b, "helper");

        // 답 없이 턴만 끝남 → 같은 세션에 답을 청함(아직 진행 중)
        rig.Busy.Remove(rig.Worker.Id);
        await rig.Relay.OnTurnEndedAsync(rig.Worker, TimeSpan.Zero);
        await Until(() => rig.Delivered.Count(d => d.To == rig.Worker.Id) == 2, "답 청함");
        Assert.Contains("answer_request", rig.Delivered.Last(d => d.To == rig.Worker.Id).Text);
        Assert.Equal(BoardStatus.Doing, rig.Board.Get(a)!.Status);

        // 또 답 없이 끝남 → 끝남(확인 전), 뒤의 일은 풀리지 않음
        rig.Busy.Remove(rig.Worker.Id);
        await rig.Relay.OnTurnEndedAsync(rig.Worker, TimeSpan.Zero);
        var first = rig.Board.Get(a)!;
        Assert.Equal(BoardStatus.Done, first.Status);
        Assert.True(first.Unconfirmed);
        await rig.Board.PumpAsync();
        Assert.DoesNotContain(rig.Delivered, d => d.To == helper.Id);
        Assert.Contains(a, rig.Board.QueueText(rig.Board.Get(b)!));
        Assert.Equal(2, rig.Delivered.Count(d => d.To == rig.Worker.Id)); // 한 번만 청한다

        // 사람이 끝남으로 확인 → 이어짐
        rig.Board.Update(a, "done", "");
        Assert.False(first.Unconfirmed);
        await Until(() => rig.Delivered.Any(d => d.To == helper.Id), "확인 뒤 맡김");
    }

    [Fact]
    public async Task Late_answer_confirms_an_unanswered_task()
    {
        var rig = new Rig();
        var id = await rig.AddTask("x");
        await Assign(rig, id, "worker");
        var request = rig.RequestIn(rig.Worker);
        rig.Busy.Remove(rig.Worker.Id);
        await rig.Relay.OnTurnEndedAsync(rig.Worker, TimeSpan.Zero);
        Assert.True(rig.Board.Get(id)!.Unconfirmed); // 뒤의 일이 없으면 청하지 않고 바로 끝남(확인 전)
        Assert.Single(rig.Delivered);
        await rig.Relay.HandleAsync(rig.Worker, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = request, ["answer"] = "late" }, (_, _, _) => Task.FromResult(true));
        Assert.False(rig.Board.Get(id)!.Unconfirmed);
    }

    // ── 일마다 토큰 상한 ──

    [Fact]
    public async Task Over_the_token_limit_the_turn_is_stopped_and_the_task_blocked()
    {
        var rig = new Rig();
        var used = new MultiSessionManager.Usage.TaskTokens(400, 900_000, 100);
        rig.Board.MeasureTokens = (_, _, _) => Task.FromResult<MultiSessionManager.Usage.TaskTokens?>(used);
        long limit = 1_000;
        rig.Board.TokenLimit = () => limit;
        var stopped = new List<string>();
        rig.Board.StopTurn = stopped.Add;
        var events = new List<BoardEvent>();
        rig.Board.Event += events.Add;
        var id = await rig.AddTask("big");
        await Assign(rig, id, "worker");
        // 맡기는 글에 상한이 적힌다.
        Assert.Contains("1,000", rig.Delivered.Single().Text);

        // 캐시 읽기는 세지 않는다: 500 은 상한 안. 지금까지 쓴 양만 판에 적는다.
        await rig.Board.CheckTokensAsync();
        var task = rig.Board.Get(id)!;
        Assert.Equal(BoardStatus.Doing, task.Status);
        Assert.Equal(used, task.Tokens);
        Assert.Empty(stopped);
        Assert.Contains("900,000", rig.Board.Describe());

        used = new MultiSessionManager.Usage.TaskTokens(800, 900_000, 300);
        var request = rig.RequestIn(rig.Worker);
        await rig.Board.CheckTokensAsync();
        Assert.Equal(BoardStatus.Blocked, task.Status);
        Assert.Equal([rig.Worker.Id], stopped);
        Assert.Contains("1,100", task.Result);
        Assert.NotNull(task.FinishedAt);
        Assert.Equal([BoardEventKind.Blocked, BoardEventKind.AllDone], events.Select(e => e.Kind));
        Assert.Contains("1,100", MultiSessionManager.Messaging.SlackBoard.Body(events[0]));

        // 멈춘 턴의 끝과 늦은 답은 막힘을 덮지 않는다.
        rig.Busy.Remove(rig.Worker.Id);
        await rig.Relay.OnTurnEndedAsync(rig.Worker, TimeSpan.Zero);
        await rig.Relay.HandleAsync(rig.Worker, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = request, ["answer"] = "half" }, (_, _, _) => Task.FromResult(true));
        Assert.Equal(BoardStatus.Blocked, task.Status);
        Assert.Contains("1,100", task.Result);
        Assert.Equal(2, events.Count);

        // 다시 세어도 막힌 일은 건드리지 않는다.
        await rig.Board.CheckTokensAsync();
        Assert.Single(stopped);
    }

    [Fact]
    public async Task Without_a_limit_tokens_are_only_recorded()
    {
        var rig = new Rig();
        rig.Board.MeasureTokens = (_, _, _) => Task.FromResult<MultiSessionManager.Usage.TaskTokens?>(new(5_000_000, 0, 5_000_000));
        rig.Board.TokenLimit = () => 0;
        var stopped = new List<string>();
        rig.Board.StopTurn = stopped.Add;
        var id = await rig.AddTask("x");
        await Assign(rig, id, "worker");
        Assert.DoesNotContain("입력 + 출력", rig.Delivered.Single().Text);
        await rig.Board.CheckTokensAsync();
        Assert.Equal(BoardStatus.Doing, rig.Board.Get(id)!.Status);
        Assert.Equal(10_000_000, TaskBoard.Counted(rig.Board.Get(id)!.Tokens!));
        Assert.Empty(stopped);
    }

    [Fact]
    public async Task Counting_skips_tasks_being_verified_and_clis_that_cannot_be_counted()
    {
        var rig = new Rig();
        var calls = 0;
        rig.Board.MeasureTokens = (_, _, _) => { calls++; return Task.FromResult<MultiSessionManager.Usage.TaskTokens?>(null); };
        rig.Board.TokenLimit = () => 10;
        var stopped = new List<string>();
        rig.Board.StopTurn = stopped.Add;
        var id = await rig.AddTask("x");
        await Assign(rig, id, "worker");
        await rig.Board.CheckTokensAsync();
        Assert.Equal(1, calls);
        Assert.Equal(BoardStatus.Doing, rig.Board.Get(id)!.Status);
        Assert.Null(rig.Board.Get(id)!.Tokens);
        rig.Board.Get(id)!.Verifying = true;
        await rig.Board.CheckTokensAsync();
        Assert.Equal(1, calls);
        Assert.Empty(stopped);
    }

    // ── Slack 에서 작업판 다루기 ──

    [Theory]
    [InlineData("작업판", "Board", "")]
    [InlineData("작업판 끝남 t-1a2b", "BoardDone", "t-1a2b")]
    [InlineData("작업판 다시 t-1a2b", "BoardRetry", "t-1a2b")]
    [InlineData("board done t-9", "BoardDone", "t-9")]
    [InlineData("board retry t-9", "BoardRetry", "t-9")]
    [InlineData("작업판 끝남", "BoardDone", "")]
    [InlineData("작업판 아무말", "Board", "")]
    public void Slack_board_commands(string text, string kind, string id)
    {
        var c = MultiSessionManager.Messaging.SlackCommand.Parse(text);
        Assert.Equal(kind, c.Kind.ToString());
        Assert.Equal(id, c.Argument);
        Assert.Equal(kind != "Board", c.IsBoardAction);
        Assert.False(c.IsInput);
    }

    private static readonly System.Text.Json.JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public async Task Slack_shows_buttons_only_for_tasks_that_need_a_hand()
    {
        var rig = new Rig();
        var done = await rig.AddTask("done one");
        await Assign(rig, done, "worker");
        await Answer(rig, "ok");
        rig.Busy.Remove(rig.Worker.Id);
        var blocked = await rig.AddTask("stuck one");
        await Assign(rig, blocked, "worker");
        rig.Board.Update(blocked, "blocked", "needs a key");

        var view = MultiSessionManager.Messaging.SlackBoard.View(rig.Board, buttons: true).Blocks!.ToJsonString(Plain);
        Assert.Contains("작업판 다시 " + blocked, view);
        Assert.Contains("작업판 끝남 " + blocked, view);
        Assert.DoesNotContain("작업판 다시 " + done, view);
        Assert.DoesNotContain("msm_board", MultiSessionManager.Messaging.SlackBoard.View(rig.Board, buttons: false).Blocks!.ToJsonString(Plain));

        var task = rig.Board.Get(blocked)!;
        Assert.Contains("msm_board_retry", MultiSessionManager.Messaging.SlackBoard.Post(new BoardEvent(BoardEventKind.Blocked, task), buttons: true).Blocks!.ToJsonString(Plain));
        Assert.DoesNotContain("msm_board", MultiSessionManager.Messaging.SlackBoard.Post(new BoardEvent(BoardEventKind.Blocked, task)).Blocks!.ToJsonString(Plain));
        Assert.DoesNotContain("msm_board", MultiSessionManager.Messaging.SlackBoard.Post(new BoardEvent(BoardEventKind.Done, rig.Board.Get(done)!), buttons: true).Blocks!.ToJsonString(Plain));
    }

    [Fact]
    public async Task A_blocked_task_can_be_handed_back_to_its_session()
    {
        var rig = new Rig();
        rig.Board.MeasureTokens = (_, _, _) => Task.FromResult<MultiSessionManager.Usage.TaskTokens?>(new(5_000, 0, 1_000));
        rig.Board.TokenLimit = () => 1_000;
        rig.Board.StopTurn = _ => { };
        var id = await rig.AddTask("big");
        await Assign(rig, id, "worker");
        await rig.Board.CheckTokensAsync();
        var task = rig.Board.Get(id)!;
        Assert.Equal(BoardStatus.Blocked, task.Status);

        // 세션이 아직 일하는 중이면 넣지 않는다.
        var (busy, busyError) = await rig.Board.RetryAsync(id, "slack");
        Assert.True(busyError);
        Assert.Contains("worker", busy);

        rig.Busy.Remove(rig.Worker.Id);
        await rig.Relay.OnTurnEndedAsync(rig.Worker, TimeSpan.Zero);
        var events = new List<BoardEvent>();
        rig.Board.Event += events.Add;
        rig.Board.TokenLimit = () => 0;
        var (text, error) = await rig.Board.RetryAsync(id, "slack");
        Assert.False(error, text);
        Assert.Equal(BoardStatus.Doing, task.Status);
        Assert.Null(task.Tokens);
        Assert.Null(task.Result);
        var sent = rig.Delivered.Last();
        Assert.Equal(rig.Worker.Id, sent.To);
        Assert.Contains("big", sent.Text);
        Assert.Contains("1,000", sent.Text);

        // 답하면 여느 때처럼 끝남.
        await Answer(rig, "finished the rest");
        await Until(() => task.Status == BoardStatus.Done, "다시 맡긴 일이 끝남");
        Assert.Equal("finished the rest", task.Result);
        await Until(() => events.Any(e => e.Kind == BoardEventKind.AllDone), "다시 모두 끝남 알림");

        var (again, againError) = await rig.Board.RetryAsync(id, "slack");
        Assert.True(againError);
        Assert.Contains(id, again);
        Assert.True((await rig.Board.RetryAsync("t-none", "slack")).IsError);
    }

    // ── 작업판 묶음 ──

    [Fact]
    public async Task A_set_saves_the_board_and_puts_it_back_with_new_ids_and_order()
    {
        var rig = new Rig();
        var a = await rig.AddTask("build");
        rig.Board.Add("planner", "test", "run all", "dotnet test", a);
        var b = rig.Board.Tasks[^1].Id;
        rig.Board.Add("planner", "docs", "", "", $"{a},{b}");
        rig.Board.Get(a)!.Status = BoardStatus.Done;
        rig.Board.Get(a)!.Result = "built";

        var set = BoardTemplate.From("release", rig.Board.Tasks);
        Assert.Equal(["build", "test", "docs"], set.Tasks.Select(t => t.Title));
        Assert.Equal([0], set.Tasks[1].After);
        Assert.Equal([0, 1], set.Tasks[2].After);
        Assert.Equal("dotnet test", set.Tasks[1].Verify);
        Assert.Equal("release (일 3개)", set.Label);

        // 설정 파일을 거쳐도 같다.
        var json = System.Text.Json.JsonSerializer.Serialize(new List<BoardTemplate> { set });
        var back = BoardTemplate.Normalize(System.Text.Json.JsonSerializer.Deserialize<List<BoardTemplate>>(json));
        Assert.Equal([0, 1], back.Single().Tasks[2].After);

        rig.Board.Clear();
        var (ids, error) = rig.Board.AddTemplate(back.Single(), "set");
        Assert.Null(error);
        Assert.Equal(3, ids.Count);
        Assert.Equal(3, rig.Board.Tasks.Count);
        Assert.All(rig.Board.Tasks, t => Assert.Equal(BoardStatus.Todo, t.Status));
        Assert.Null(rig.Board.Get(ids[0])!.Result);
        Assert.Equal([ids[0]], rig.Board.Get(ids[1])!.After);
        Assert.Equal([ids[0], ids[1]], rig.Board.Get(ids[2])!.After);
        Assert.Equal("dotnet test", rig.Board.Get(ids[1])!.Verify);
        Assert.Contains(ids[2], BoardTemplate.Goal(ids));
        Assert.Contains("board_add 로 더하지", BoardTemplate.Goal(ids));
    }

    [Fact]
    public void Set_order_only_points_backwards_and_bad_sets_are_dropped()
    {
        var sets = BoardTemplate.Normalize(
        [
            new() { Name = " ok ", Tasks = [new() { Title = "a", After = [0, 1, -1] }, new() { Title = "b", After = [0, 0, 1, 5] }, new() { Title = " " }] },
            new() { Name = "ok", Tasks = [new() { Title = "dup" }] },
            new() { Name = "", Tasks = [new() { Title = "x" }] },
            new() { Name = new string('n', BoardTemplate.MaxNameChars + 1), Tasks = [new() { Title = "x" }] },
            new() { Name = "empty", Tasks = [] },
            new() { Name = "long", Tasks = [new() { Title = "x", Verify = new string('v', TaskBoard.MaxVerifyChars + 1) }] },
        ]);
        Assert.Equal(["ok", "long"], sets.Select(s => s.Name));
        Assert.Equal(2, sets[0].Tasks.Count);
        Assert.Empty(sets[0].Tasks[0].After);
        Assert.Equal([0], sets[0].Tasks[1].After);
        Assert.Null(sets[1].Tasks[0].Verify);
        Assert.Equal(BoardTemplate.MaxTemplates, BoardTemplate.Normalize(Enumerable.Range(0, 30).Select(i => new BoardTemplate { Name = "s" + i, Tasks = [new() { Title = "x" }] })).Count);
    }

    [Fact]
    public async Task A_set_that_does_not_fit_is_not_put_on_the_board()
    {
        var rig = new Rig();
        for (var i = 0; i < TaskBoard.MaxTasks - 1; i++) rig.Board.Add("p", "t" + i, "");
        var (ids, error) = rig.Board.AddTemplate(new BoardTemplate { Name = "two", Tasks = [new() { Title = "a" }, new() { Title = "b" }] }, "set");
        Assert.Empty(ids);
        Assert.NotNull(error);
        Assert.Equal(TaskBoard.MaxTasks - 1, rig.Board.Tasks.Count);
        Assert.NotNull(rig.Board.AddTemplate(new BoardTemplate { Name = "none" }, "set").Error);
        await Task.CompletedTask;
    }
}
