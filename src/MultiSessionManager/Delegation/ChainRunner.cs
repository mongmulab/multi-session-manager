using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Delegation;

/// <summary>작업 사슬의 한 단계: 어느 세션에 무엇을 시킬지.</summary>
public sealed class ChainStep
{
    public string SessionId { get; set; } = "";
    public string Instruction { get; set; } = "";
}

/// <summary>저장해 두는 작업 사슬. settings.json 의 Chains 칸.</summary>
public sealed class ChainPreset
{
    public string Name { get; set; } = "";
    public List<ChainStep> Steps { get; set; } = [];

    /// <summary>앞 단계가 보낸 답(answer_request)을 다음 단계 지시 끝에 붙인다.</summary>
    public bool CarryAnswer { get; set; } = true;

    /// <summary>한 단계의 시간 상한(분). 받는 세션이 바빠 기다리는 시간도 들어간다.</summary>
    public int StepTimeoutMinutes { get; set; } = 30;

    public const int MaxSteps = 10;

    public void Normalize()
    {
        Name = (Name ?? "").Trim();
        Steps ??= [];
        Steps.RemoveAll(s => s is null || string.IsNullOrWhiteSpace(s.SessionId) || string.IsNullOrWhiteSpace(s.Instruction));
        if (Steps.Count > MaxSteps) Steps.RemoveRange(MaxSteps, Steps.Count - MaxSteps);
        StepTimeoutMinutes = Math.Clamp(StepTimeoutMinutes, 1, 240);
    }

    public ChainPreset Copy() => new()
    {
        Name = Name,
        CarryAnswer = CarryAnswer,
        StepTimeoutMinutes = StepTimeoutMinutes,
        Steps = Steps.Select(s => new ChainStep { SessionId = s.SessionId, Instruction = s.Instruction }).ToList(),
    };
}

public enum ChainEnd
{
    Done,
    UserStopped,
    MissingSession,
    Busy,
    Timeout,
    StepFailed,
    SessionGone,
    UsageLimit,
}

/// <summary>돌고 있거나 끝난 사슬 하나.</summary>
public sealed class ChainRun
{
    public required ChainPreset Preset { get; init; }
    public string Id { get; } = "c-" + Guid.NewGuid().ToString("N")[..6];
    /// <summary>지금 단계(0부터).</summary>
    public int Current { get; set; }
    public ChainEnd? End { get; set; }
    /// <summary>멈춘 단계의 세션 제목(알림용).</summary>
    public string? EndSession { get; set; }
    /// <summary>한도로 멈췄을 때 어느 한도였는지.</summary>
    public string? EndNote { get; set; }
    public List<string?> Answers { get; } = [];
    public CancellationTokenSource Cancel { get; } = new();
    public bool Running => End is null;
}

/// <summary>
/// 작업 사슬: 단계마다 정한 세션에 지시를 넣고, 그 세션의 턴이 끝나면 다음 단계로 간다.
/// 넣는 길 · 턴 끝 · 답은 <see cref="SessionRelay"/> 를 그대로 쓴다. 한 번에 사슬 하나만 돈다.
/// </summary>
public sealed class ChainRunner
{
    private readonly SessionRelay _relay;
    private readonly Func<string, Session?> _find;

    /// <summary>받는 세션이 바쁘면 이만큼마다 다시 본다.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    /// <summary>세션의 CLI 가 한도에 가까우면 그 설명, 아니면 null. 그 단계 앞에서 멈춘다(한도를 넘겨 중간에 끊기기보다 낫다).</summary>
    public Func<Session, string?> LimitNote { get; set; } = _ => null;

    public ChainRun? Current { get; private set; }

    public event Action<ChainRun, int, Session>? StepStarted;
    public event Action<ChainRun>? Finished;

    public ChainRunner(SessionRelay relay, Func<string, Session?> find)
    {
        _relay = relay;
        _find = find;
    }

    public bool IsRunning => Current?.Running == true;

    /// <summary>사슬을 시작한다. 이미 돌고 있으면 null.</summary>
    public ChainRun? Start(ChainPreset preset)
    {
        if (IsRunning) return null;
        var copy = preset.Copy();
        copy.Normalize();
        if (copy.Steps.Count == 0) return null;
        var run = new ChainRun { Preset = copy };
        Current = run;
        _ = RunAsync(run);
        return run;
    }

    public void Stop()
    {
        if (Current is { Running: true } run) run.Cancel.Cancel();
    }

    /// <summary>앞 단계의 답을 붙인 지시.</summary>
    public static string StepText(ChainPreset preset, int index, string? previousAnswer, string? previousTitle)
    {
        var text = preset.Steps[index].Instruction.Trim();
        if (index > 0 && preset.CarryAnswer && previousAnswer is not null)
            text += "\n\n" + Loc.F("chain.previous", previousTitle ?? "") + "\n" + previousAnswer;
        return text;
    }

    private async Task RunAsync(ChainRun run)
    {
        var preset = run.Preset;
        var timeout = TimeSpan.FromMinutes(preset.StepTimeoutMinutes);
        string? previousTitle = null;
        try
        {
            for (var i = 0; i < preset.Steps.Count; i++)
            {
                run.Current = i;
                var step = preset.Steps[i];
                if (_find(step.SessionId) is not { } session)
                {
                    Finish(run, ChainEnd.MissingSession, null);
                    return;
                }
                if (LimitNote(session) is { } note)
                {
                    run.EndNote = note;
                    Finish(run, ChainEnd.UsageLimit, session.Title);
                    return;
                }
                // 받는 세션이 바쁘면 시간 상한까지 기다린다.
                var started = Now();
                RelayRequest? request = null;
                while (true)
                {
                    run.Cancel.Token.ThrowIfCancellationRequested();
                    if (_relay.CanReceive(session))
                    {
                        var head = Loc.F("chain.head", preset.Name, i + 1, preset.Steps.Count);
                        request = await _relay.SendAsync(run.Id, session, StepText(preset, i, run.Answers.LastOrDefault(), previousTitle), head);
                        if (request is not null) break;
                    }
                    if (Now() - started >= timeout)
                    {
                        Finish(run, ChainEnd.Busy, session.Title);
                        return;
                    }
                    await Task.Delay(PollInterval, run.Cancel.Token);
                }
                StepStarted?.Invoke(run, i, session);
                var settled = await _relay.WaitAsync(request, timeout - (Now() - started), run.Cancel.Token);
                _relay.Drop(request);
                if (!settled)
                {
                    Finish(run, ChainEnd.Timeout, session.Title);
                    return;
                }
                if (request.Gone)
                {
                    Finish(run, ChainEnd.SessionGone, session.Title);
                    return;
                }
                if (request.Failed && request.Answer is null)
                {
                    Finish(run, ChainEnd.StepFailed, session.Title);
                    return;
                }
                run.Answers.Add(request.Answer);
                previousTitle = session.Title;
            }
            Finish(run, ChainEnd.Done, null);
        }
        catch (OperationCanceledException)
        {
            Finish(run, ChainEnd.UserStopped, null);
        }
    }

    private void Finish(ChainRun run, ChainEnd end, string? sessionTitle)
    {
        run.End = end;
        run.EndSession = sessionTitle;
        AppLog.Info($"작업 사슬 끝 {run.Id} {end} 단계 {run.Current + 1}/{run.Preset.Steps.Count}");
        Finished?.Invoke(run);
    }

    public static string EndText(ChainRun run) => run.End switch
    {
        ChainEnd.Done => Loc.F("chain.end.done", run.Preset.Name, run.Preset.Steps.Count),
        ChainEnd.UserStopped => Loc.F("chain.end.stopped", run.Preset.Name, run.Current + 1),
        ChainEnd.MissingSession => Loc.F("chain.end.missing", run.Preset.Name, run.Current + 1),
        ChainEnd.Busy => Loc.F("chain.end.busy", run.Preset.Name, run.Current + 1, run.EndSession ?? ""),
        ChainEnd.Timeout => Loc.F("chain.end.timeout", run.Preset.Name, run.Current + 1, run.EndSession ?? ""),
        ChainEnd.StepFailed => Loc.F("chain.end.failed", run.Preset.Name, run.Current + 1, run.EndSession ?? ""),
        ChainEnd.SessionGone => Loc.F("chain.end.gone", run.Preset.Name, run.Current + 1, run.EndSession ?? ""),
        ChainEnd.UsageLimit => Loc.F("chain.end.limit", run.Preset.Name, run.Current + 1, run.EndSession ?? "", run.EndNote ?? ""),
        _ => "",
    };
}
