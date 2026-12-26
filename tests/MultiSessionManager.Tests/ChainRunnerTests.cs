using System.Text.Json.Nodes;
using MultiSessionManager.Delegation;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

/// <summary>작업 사슬: 단계마다 세션에 넣고, 턴이 끝나면 다음 단계로.</summary>
public sealed class ChainRunnerTests
{
    private sealed class Rig
    {
        public readonly AppSettings Settings = new();
        public readonly List<Session> Sessions = [];
        public readonly HashSet<string> Busy = [];
        public readonly List<(string To, string Text)> Delivered = [];
        public readonly SessionRelay Relay;
        public readonly ChainRunner Runner;
        public readonly TaskCompletionSource<ChainRun> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly SemaphoreSlim DeliveredSignal = new(0);

        public Rig()
        {
            Relay = new SessionRelay(() => Settings, () => Sessions, s => !Busy.Contains(s.Id), (s, text) =>
            {
                lock (Delivered) Delivered.Add((s.Id, text));
                Busy.Add(s.Id);
                DeliveredSignal.Release();
                return Task.FromResult(true);
            }, isRunning: _ => true);
            Runner = new ChainRunner(Relay, id => Sessions.FirstOrDefault(s => s.Id == id)) { PollInterval = TimeSpan.FromMilliseconds(20) };
            Runner.Finished += run => Done.TrySetResult(run);
        }

        public Session Add(string title)
        {
            var s = new Session(new SessionRecord { Title = title, Agent = "claude", WorkingDirectory = @"D:\w" });
            Sessions.Add(s);
            return s;
        }

        public async Task<string> NextDelivery()
        {
            Assert.True(await DeliveredSignal.WaitAsync(TimeSpan.FromSeconds(5)), "nothing delivered");
            lock (Delivered) return Delivered[^1].Text;
        }

        /// <summary>받은 세션이 답하고 턴을 마친다.</summary>
        public async Task Finish(Session s, string? answer, bool failed = false)
        {
            var text = Delivered.Last(d => d.To == s.Id).Text;
            var id = System.Text.RegularExpressions.Regex.Match(text, @"r-[0-9a-f]{8}").Value;
            if (answer is not null)
            {
                Settings.Delegate.SessionTool = true;
                var (reply, error) = await Relay.HandleAsync(s, SessionRelay.AnswerTool, new JsonObject { ["request_id"] = id, ["answer"] = answer }, (_, _, _) => Task.FromResult(true));
                Assert.False(error, reply);
            }
            Busy.Remove(s.Id);
            await Relay.OnTurnEndedAsync(s, TimeSpan.Zero, failed);
        }
    }

    private static ChainPreset Preset(params (Session S, string Text)[] steps) => new()
    {
        Name = "build",
        Steps = steps.Select(x => new ChainStep { SessionId = x.S.Id, Instruction = x.Text }).ToList(),
    };

    [Fact]
    public async Task Steps_run_in_order_and_carry_the_previous_answer()
    {
        var rig = new Rig();
        var a = rig.Add("impl");
        var b = rig.Add("tests");
        var c = rig.Add("docs");
        var run = rig.Runner.Start(Preset((a, "implement Parse()"), (b, "write tests"), (c, "update README")))!;
        Assert.NotNull(run);
        Assert.Null(rig.Runner.Start(Preset((a, "again"))));

        var first = await rig.NextDelivery();
        Assert.Contains("implement Parse()", first);
        Assert.Contains("1/3", first);
        Assert.Contains("answer_request", first);
        await rig.Finish(a, "Parse() added in parser.cs");

        var second = await rig.NextDelivery();
        Assert.Contains("write tests", second);
        Assert.Contains("2/3", second);
        Assert.Contains("Parse() added in parser.cs", second);
        await rig.Finish(b, null); // 답 없이 끝나도 다음 단계로 간다.

        var third = await rig.NextDelivery();
        Assert.Contains("update README", third);
        Assert.DoesNotContain("Parse() added", third);
        await rig.Finish(c, "done");

        var ended = await rig.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ChainEnd.Done, ended.End);
        Assert.Equal(["Parse() added in parser.cs", null, "done"], ended.Answers);
        Assert.False(rig.Runner.IsRunning);
    }

    [Fact]
    public async Task Waits_for_a_busy_session_then_sends()
    {
        var rig = new Rig();
        var a = rig.Add("impl");
        rig.Busy.Add(a.Id);
        rig.Runner.Start(Preset((a, "x")));
        await Task.Delay(100);
        Assert.Empty(rig.Delivered);
        rig.Busy.Remove(a.Id);
        await rig.NextDelivery();
        await rig.Finish(a, null);
        Assert.Equal(ChainEnd.Done, (await rig.Done.Task.WaitAsync(TimeSpan.FromSeconds(5))).End);
    }

    [Fact]
    public async Task Stops_when_a_turn_fails()
    {
        var rig = new Rig();
        var a = rig.Add("impl");
        var b = rig.Add("tests");
        rig.Runner.Start(Preset((a, "x"), (b, "y")));
        await rig.NextDelivery();
        await rig.Finish(a, null, failed: true);
        var ended = await rig.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ChainEnd.StepFailed, ended.End);
        Assert.Equal("impl", ended.EndSession);
        Assert.Single(rig.Delivered);
    }

    [Fact]
    public async Task Stops_on_user_request_missing_session_and_closed_session()
    {
        var rig = new Rig();
        var a = rig.Add("impl");
        rig.Runner.Start(Preset((a, "x")));
        await rig.NextDelivery();
        rig.Runner.Stop();
        Assert.Equal(ChainEnd.UserStopped, (await rig.Done.Task.WaitAsync(TimeSpan.FromSeconds(5))).End);

        var rig2 = new Rig();
        rig2.Runner.Start(new ChainPreset { Name = "n", Steps = [new ChainStep { SessionId = "gone", Instruction = "x" }] });
        Assert.Equal(ChainEnd.MissingSession, (await rig2.Done.Task.WaitAsync(TimeSpan.FromSeconds(5))).End);

        var rig3 = new Rig();
        var b = rig3.Add("tests");
        rig3.Runner.Start(Preset((b, "x")));
        await rig3.NextDelivery();
        rig3.Relay.Forget(b);
        Assert.Equal(ChainEnd.SessionGone, (await rig3.Done.Task.WaitAsync(TimeSpan.FromSeconds(5))).End);
    }

    [Fact]
    public async Task A_session_that_stays_busy_ends_the_chain_at_the_time_limit()
    {
        var busy = new Rig();
        var b = busy.Add("tests");
        busy.Busy.Add(b.Id);
        var t = DateTimeOffset.Now;
        busy.Runner.Now = () => t;
        var p = Preset((b, "x"));
        p.StepTimeoutMinutes = 1;
        busy.Runner.Start(p);
        await Task.Delay(60);
        t += TimeSpan.FromMinutes(2);
        var end = await busy.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ChainEnd.Busy, end.End);
        Assert.Empty(busy.Delivered);
    }

    [Fact]
    public void Presets_are_cleaned_when_read()
    {
        var p = new ChainPreset
        {
            Name = "  n ",
            StepTimeoutMinutes = 0,
            Steps = [new ChainStep { SessionId = "a", Instruction = "x" }, new ChainStep { SessionId = "", Instruction = "y" }, new ChainStep { SessionId = "b", Instruction = " " }],
        };
        p.Normalize();
        Assert.Equal("n", p.Name);
        Assert.Equal(1, p.StepTimeoutMinutes);
        Assert.Single(p.Steps);
        Assert.Empty(new AppSettings().Chains);
    }
}
