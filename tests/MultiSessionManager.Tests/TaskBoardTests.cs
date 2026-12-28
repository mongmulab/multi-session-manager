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

    [Fact]
    public void Board_tools_are_offered_with_the_session_tools()
    {
        foreach (var tool in TaskBoard.Tools) Assert.True(TaskBoard.Handles(tool));
        Assert.Equal(MultiSessionManager.Messaging.SlackCommandKind.Board, MultiSessionManager.Messaging.SlackCommand.Parse("작업판").Kind);
    }
}
