using System.Text.Json;
using System.Text.Json.Nodes;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Delegation;

public enum JobState { Running, Done, Returned, Discarded, Failed }

/// <summary>맡긴 작업 하나.</summary>
public sealed class DelegationJob
{
    public string Id { get; } = DateTime.Now.ToString("yyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
    public required string SessionId { get; init; }
    public required string Runner { get; init; }
    public required string RunnerName { get; init; }
    public required string DiffHash { get; init; }
    public required int Files { get; init; }
    public required DelegateMode Mode { get; init; }
    public int Round { get; init; }
    /// <summary>세션 안의 에이전트가 MCP 도구로 맡겼다. 결과 창을 저절로 열지 않고 에이전트가 가져간다.</summary>
    public bool ByAgent { get; init; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; set; }
    public JobState State { get; set; } = JobState.Running;
    public ReviewResult? Result { get; set; }
    public string? Error { get; set; }
    public string? OutputFolder { get; set; }
    public CancellationTokenSource Cancel { get; } = new();
}

/// <summary>리뷰를 맡기기 전에 모은 것: 무엇을 어디로 보내는지, 보내도 되는지.</summary>
public sealed record Preparation(
    string? RepoKey,
    string Diff,
    string DiffHash,
    int Files,
    bool Truncated,
    IReadOnlyList<SecretHit> Secrets,
    DelegateRepo? Allowed,
    string? Error)
{
    public bool HasChanges => Files > 0 && Diff.Length > 0;
}

/// <summary>자동 반복 한 번의 상태.</summary>
public sealed class AutoRun
{
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public int Round { get; set; }
    public HashSet<string> PreviousKeys { get; set; } = [];
    public string? ReviewedHash { get; set; }
    /// <summary>돌려보낸 뒤 반영 턴이 끝나기를 기다리는 중.</summary>
    public bool AwaitingFix { get; set; }
}

/// <summary>
/// 세션마다 맡긴 작업과 자동 반복을 다룬다. 모든 메서드는 UI 스레드에서 부른다.
/// 판단은 <see cref="DelegatePolicy"/> 에 있고, 여기는 순서와 상태만 들고 있다.
/// </summary>
public sealed class Delegator
{
    private readonly Func<AppSettings> _settings;
    private readonly Func<string, IReviewRunner> _runnerFor;
    private readonly Dictionary<string, DelegationJob> _current = [];
    private readonly Dictionary<string, DelegationJob> _latest = [];
    private readonly Dictionary<string, string> _reviewedHash = [];
    private readonly Dictionary<string, AutoRun> _auto = [];
    private readonly Dictionary<string, StopReason> _stopped = [];
    private readonly Dictionary<string, CancellationTokenSource> _pendingStart = [];
    private readonly Dictionary<string, List<DateTimeOffset>> _agentRequests = [];
    private readonly Dictionary<string, List<TaskCompletionSource<DelegationJob>>> _waiters = [];

    /// <summary>시계. 시험에서 바꾼다.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    /// <param name="runnerFor">설정의 리뷰어 이름(codex · agy · both)으로 실행기를 고른다. 맡길 때마다 다시 묻는다.</param>
    public Delegator(Func<AppSettings> settings, Func<string, IReviewRunner> runnerFor)
    {
        _settings = settings;
        _runnerFor = runnerFor;
    }

    public Delegator(Func<AppSettings> settings, IReviewRunner runner) : this(settings, _ => runner) { }

    /// <summary>지금 설정에서 고른 리뷰어.</summary>
    public IReviewRunner Runner => _runnerFor(ReviewerFilter(Options.Reviewer));

    /// <summary>설정의 리뷰어 묶음에서 지금 쓸 것을 고른다(한도에 가까운 CLI 를 뺀다). 기본은 그대로.</summary>
    public Func<string, string> ReviewerFilter { get; set; } = name => name;

    /// <summary>리뷰가 끝났다(성공이든 실패든). 알림 · 결과 창은 받는 쪽이 정한다.</summary>
    public event Action<Session, DelegationJob>? Finished;

    /// <summary>자동 반복이 멈췄다.</summary>
    public event Action<Session, StopReason>? AutoStopped;

    /// <summary>자동 반복이 결과를 돌려보내기 전에 사용자 확인이 필요하다(설정에서 켰을 때).</summary>
    public event Action<Session, DelegationJob>? ConfirmReturn;

    /// <summary>표시가 바뀌었다(상태줄 · 목록 갱신용).</summary>
    public event Action? Changed;

    private DelegateOptions Options => _settings().Delegate;

    public DelegateMode ModeFor(Session session, string? repoKey) =>
        DelegatePolicy.Effective(Options.Mode, session.Record.DelegateMode, DelegatePolicy.FindRepo(Options.Repos, repoKey)?.MaxMode);

    public bool IsRunning(Session session) => _current.ContainsKey(session.Id);
    public DelegationJob? Latest(Session session) => _latest.GetValueOrDefault(session.Id);
    public bool IsAuto(Session session) => _auto.ContainsKey(session.Id);
    public int AutoCount => _auto.Count;
    public int RunningCount => _current.Count;

    /// <summary>보낼 변경분을 만들고 보내도 되는지 본다. git 을 부르므로 스레드풀에서 돈다.</summary>
    public async Task<Preparation> PrepareAsync(Session session)
    {
        var dir = session.WorkingDirectory;
        var root = session.RepoRoot;
        var baseline = session.Baseline;
        var options = Options;
        return await Task.Run(() =>
        {
            try
            {
                root ??= Git.GitWorktree.RepositoryRoot(dir);
                if (root is null) return new Preparation(null, "", "", 0, false, [], null, "not-git");
                var key = Git.GitDiff.MainRepository(root) ?? root;
                var (text, files, truncated, error) = Git.GitDiff.UnifiedText(root, baseline, 200_000);
                if (error is not null) return new Preparation(key, "", "", 0, false, [], null, error);
                return new Preparation(key, text, text.Length == 0 ? "" : DelegatePolicy.Hash(text), files, truncated,
                    DelegatePolicy.ScanSecrets(text), DelegatePolicy.FindRepo(options.Repos, key), null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new Preparation(null, "", "", 0, false, [], null, ex.Message);
            }
        });
    }

    /// <summary>리뷰를 시작한다. 이미 돌고 있으면 false.</summary>
    /// <param name="reviewer">이번 한 번만 쓸 리뷰어(비교 실행의 교차 리뷰). null 이면 설정의 리뷰어.</param>
    public bool Start(Session session, Preparation prep, DelegateMode mode, string? extraInstructions = null, bool byAgent = false, IReviewRunner? reviewer = null)
    {
        var runner = reviewer ?? Runner;
        if (_current.ContainsKey(session.Id) || !prep.HasChanges || !runner.Available) return false;
        _auto.TryGetValue(session.Id, out var auto);
        var job = new DelegationJob
        {
            SessionId = session.Id,
            Runner = runner.Kind,
            RunnerName = runner.DisplayName,
            DiffHash = prep.DiffHash,
            Files = prep.Files,
            Mode = mode,
            Round = auto?.Round + 1 ?? 0,
            ByAgent = byAgent,
        };
        _current[session.Id] = job;
        _stopped.Remove(session.Id);
        if (auto is not null)
        {
            auto.Round++;
            auto.AwaitingFix = false;
        }
        _reviewedHash[session.Id] = prep.DiffHash;
        UpdateBadge(session);
        var options = Options;
        var prompt = DelegatePolicy.BuildPrompt(prep.Diff, extraInstructions ?? options.ExtraInstructions, prep.Truncated);
        AppLog.Info($"맡기기 시작 {session.Id} {job.Id} {mode} 회차 {job.Round} 파일 {prep.Files} diff {prep.Diff.Length}자");
        _ = RunAsync(session, job, runner, new ReviewRequest(job.Id, session.WorkingDirectory, prompt, TimeSpan.FromMinutes(options.ReviewTimeoutMinutes)));
        Changed?.Invoke();
        return true;
    }

    private async Task RunAsync(Session session, DelegationJob job, IReviewRunner runner, ReviewRequest request)
    {
        ReviewOutcome outcome;
        try
        {
            outcome = await runner.RunAsync(request, job.Cancel.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            outcome = new ReviewOutcome(null, ex.Message, -1, "");
        }
        _current.Remove(session.Id);
        job.FinishedAt = DateTimeOffset.Now;
        job.OutputFolder = outcome.OutputFolder;
        job.Result = outcome.Result;
        job.Error = outcome.Error;
        job.State = outcome.Result is null ? JobState.Failed : JobState.Done;
        _latest[session.Id] = job;
        AppLog.Info($"맡기기 끝 {session.Id} {job.Id} {job.State} 지적 {outcome.Result?.Findings.Count ?? 0} {outcome.Error}");
        UpdateBadge(session);
        Finished?.Invoke(session, job);
        if (_waiters.Remove(session.Id, out var waiters))
            foreach (var w in waiters) w.TrySetResult(job);
        await AfterReviewAsync(session, job);
        Changed?.Invoke();
    }

    // ── 자동 반복 ──

    private async Task AfterReviewAsync(Session session, DelegationJob job)
    {
        if (!_auto.TryGetValue(session.Id, out var auto)) return;
        if (job.Result is null)
        {
            StopAuto(session, StopReason.ReviewFailed);
            return;
        }
        var options = Options;
        var relevant = DelegatePolicy.AtLeast(job.Result.Findings, DelegatePolicy.ParseSeverity(options.MinSeverity));
        var reason = DelegatePolicy.AfterReview(relevant, auto.PreviousKeys, options.AutoStopOnRepeat);
        if (reason != StopReason.None)
        {
            StopAuto(session, reason);
            return;
        }
        auto.PreviousKeys = relevant.Select(f => f.Key).ToHashSet();
        auto.ReviewedHash = job.DiffHash;
        if (options.AutoConfirmReturn)
        {
            ConfirmReturn?.Invoke(session, job);
            return;
        }
        if (!await ReturnAsync(session, job, relevant))
            StopAuto(session, StopReason.NeedsConfirm);
    }

    /// <summary>결과를 원래 세션에 넣는다. 세션이 입력을 기다리고 쓰던 글이 없을 때만. 넣었으면 true.</summary>
    public async Task<bool> ReturnAsync(Session session, DelegationJob job, IReadOnlyList<Finding> findings, string? text = null)
    {
        if (!CanReturn(session)) return false;
        text ??= DelegatePolicy.BuildReturnText(job.RunnerName, findings, Options.MaxReturnChars, Loc.Language);
        if (!await session.PasteAndSubmitAsync(text, TimeSpan.FromMilliseconds(400))) return false;
        job.State = JobState.Returned;
        if (_auto.TryGetValue(session.Id, out var auto)) auto.AwaitingFix = true;
        AppLog.Info($"맡기기 결과 돌려보냄 {session.Id} {job.Id} {text.Length}자");
        UpdateBadge(session);
        Changed?.Invoke();
        return true;
    }

    public static bool CanReturn(Session session) =>
        session.Status == SessionStatus.Running
        && session.Activity is Agents.AgentActivity.Waiting or Agents.AgentActivity.Unknown
        && !session.HasPendingInput;

    public void Discard(Session session, DelegationJob job)
    {
        job.State = JobState.Discarded;
        UpdateBadge(session);
        Changed?.Invoke();
    }

    /// <summary>
    /// 턴이 정상으로 끝났거나(Stop · 터미널 알림) 오류로 끝났다. 반자동 · 자동이면 리뷰를 시작하거나 자동 반복을 잇는다.
    /// Esc · Ctrl+C 로 끊은 턴은 여기 오지 않는다(앱이 상태만 바꾸고 Hook 은 오지 않는다).
    /// </summary>
    public async Task OnTurnEndedAsync(Session session, bool failed)
    {
        if (_current.ContainsKey(session.Id)) return;
        var options = Options;
        if (_auto.TryGetValue(session.Id, out var auto) && auto.AwaitingFix)
        {
            var prep = await PrepareAsync(session);
            if (!_auto.ContainsKey(session.Id)) return;
            var reason = DelegatePolicy.AfterFixTurn(auto.Round, options.AutoMaxRounds, DateTimeOffset.Now - auto.StartedAt,
                TimeSpan.FromMinutes(options.AutoTimeLimitMinutes), prep.DiffHash, auto.ReviewedHash, failed, options.AutoStopOnFailure);
            if (reason == StopReason.None && (prep.Allowed is null || prep.Secrets.Count > 0)) reason = StopReason.NeedsConfirm;
            if (reason != StopReason.None)
            {
                StopAuto(session, reason);
                return;
            }
            Start(session, prep, DelegateMode.Auto);
            return;
        }
        if (failed) return;
        if (!await WaitQuietAsync(session, TimeSpan.FromSeconds(options.StartDelaySeconds))) return;
        var p = await PrepareAsync(session);
        var mode = DelegatePolicy.Effective(options.Mode, session.Record.DelegateMode, p.Allowed?.MaxMode);
        var allowed = p.Allowed is not null && p.Secrets.Count == 0 && Runner.Available;
        if (!DelegatePolicy.ShouldAutoStart(mode, true, p.DiffHash, _reviewedHash.GetValueOrDefault(session.Id), _current.ContainsKey(session.Id), allowed))
        {
            if (mode >= DelegateMode.Semi && p.HasChanges && p.Secrets.Count > 0)
                AppLog.Info($"맡기기 자동 시작 안 함(비밀값 의심 {p.Secrets.Count}) {session.Id}");
            return;
        }
        if (mode == DelegateMode.Auto) _auto[session.Id] = new AutoRun();
        Start(session, p, mode);
    }

    // 턴 끝 뒤 잠깐 기다린다. 그 사이 사용자가 치면 시작하지 않는다.
    private async Task<bool> WaitQuietAsync(Session session, TimeSpan delay)
    {
        if (_pendingStart.Remove(session.Id, out var old)) old.Cancel();
        if (delay <= TimeSpan.Zero) return true;
        var cts = new CancellationTokenSource();
        _pendingStart[session.Id] = cts;
        try
        {
            await Task.Delay(delay, cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (_pendingStart.TryGetValue(session.Id, out var c) && c == cts) _pendingStart.Remove(session.Id);
        }
    }

    /// <summary>사용자가 세션에 입력했다. 시작 대기를 거두고, 설정이 켜져 있으면 자동 반복을 멈춘다.</summary>
    public void OnUserInput(Session session)
    {
        if (_pendingStart.Remove(session.Id, out var cts)) cts.Cancel();
        if (session.Activity == Agents.AgentActivity.NeedsInput) return;
        if (_auto.ContainsKey(session.Id) && Options.AutoStopOnInput) StopAuto(session, StopReason.UserInput);
    }

    public void StopAuto(Session session, StopReason reason)
    {
        if (!_auto.Remove(session.Id)) return;
        _stopped[session.Id] = reason;
        AppLog.Info($"자동 맡기기 멈춤 {session.Id} {reason}");
        UpdateBadge(session);
        AutoStopped?.Invoke(session, reason);
        Changed?.Invoke();
    }

    /// <summary>모든 자동 반복을 멈추고 돌고 있는 리뷰를 끝낸다. 세션 수준은 반자동으로 내린다.</summary>
    public void StopAll(IEnumerable<Session> sessions)
    {
        foreach (var session in sessions)
        {
            if (_current.TryGetValue(session.Id, out var job)) job.Cancel.Cancel();
            if (session.Record.DelegateMode == "auto") session.Record.DelegateMode = "semi";
            StopAuto(session, StopReason.UserStopped);
        }
        Changed?.Invoke();
    }

    public void Cancel(Session session)
    {
        if (_current.TryGetValue(session.Id, out var job)) job.Cancel.Cancel();
        StopAuto(session, StopReason.UserStopped);
    }

    public StopReason LastStop(Session session) => _stopped.GetValueOrDefault(session.Id);

    /// <summary>세션을 닫거나 다시 시작하면 그 세션의 맡기기 상태를 비운다.</summary>
    public void Forget(Session session)
    {
        if (_current.Remove(session.Id, out var job)) job.Cancel.Cancel();
        if (_pendingStart.Remove(session.Id, out var cts)) cts.Cancel();
        _auto.Remove(session.Id);
        _latest.Remove(session.Id);
        _stopped.Remove(session.Id);
        _reviewedHash.Remove(session.Id);
        _agentRequests.Remove(session.Id);
        if (_waiters.Remove(session.Id, out var waiters))
            foreach (var w in waiters) w.TrySetCanceled();
        session.DelegateText = "";
        Changed?.Invoke();
    }

    public void UpdateBadge(Session session)
    {
        string text;
        if (_current.TryGetValue(session.Id, out var running))
            text = _auto.ContainsKey(session.Id)
                ? Loc.F("delegate.badge.autoRunning", running.Round, Options.AutoMaxRounds)
                : Loc.T("delegate.badge.running");
        else if (_latest.TryGetValue(session.Id, out var last) && last.State == JobState.Done)
            text = last.Result is { } r ? Loc.F("delegate.badge.result", DelegatePolicy.AtLeast(r.Findings, DelegatePolicy.ParseSeverity(Options.MinSeverity)).Count) : "";
        else if (_latest.TryGetValue(session.Id, out var failed) && failed.State == JobState.Failed)
            text = Loc.T("delegate.badge.failed");
        else if (_auto.TryGetValue(session.Id, out var auto))
            text = Loc.F("delegate.badge.auto", auto.Round, Options.AutoMaxRounds);
        else text = "";
        session.DelegateText = text;
    }

    // ── 에이전트가 MCP 도구로 맡기기 ──

    /// <summary>
    /// 에이전트가 맡기기 전에 사용자에게 묻는다. 시작해도 되면 덧붙일 지시문(사용자가 고친 것)을, 거절이면 null 을 돌려준다.
    /// 저장소 허락은 이 안에서 받는다(허락하면 설정에 넣는 것까지).
    /// </summary>
    public delegate Task<string?> AgentConfirm(Session session, Preparation prep, string extraInstructions);

    /// <summary>이 세션이 지난 한 시간에 맡긴 횟수와, 다음에 맡길 수 있게 되기까지 남은 시간.</summary>
    public (int Used, TimeSpan Wait) AgentQuota(Session session)
    {
        var now = Now();
        var list = _agentRequests.GetValueOrDefault(session.Id) ?? [];
        list.RemoveAll(t => now - t >= TimeSpan.FromHours(1));
        var wait = list.Count >= Options.AgentMaxPerHour ? list.Min() + TimeSpan.FromHours(1) - now : TimeSpan.Zero;
        return (list.Count, wait);
    }

    /// <summary>
    /// MCP 도구 호출 하나를 처리한다(UI 스레드). 답은 에이전트가 읽는 글과 오류 여부.
    /// 허락 · 비밀값 · 횟수 · 확인을 여기서 모두 거른다. 에이전트는 저장소를 허락하거나 비밀값 경고를 넘길 수 없다.
    /// </summary>
    public async Task<(string Text, bool IsError)> HandleAgentAsync(Session session, string tool, JsonObject arguments, AgentConfirm confirm)
    {
        var options = Options;
        if (!options.AgentTool || DelegatePolicy.Parse(options.Mode) == DelegateMode.Off) return (Loc.T("agent.off"), true);
        switch (tool)
        {
            case DelegateMcpServer.RequestTool:
                return await AgentRequestAsync(session, Text(arguments, "focus", 1000), confirm);
            case DelegateMcpServer.StatusTool:
                return (AgentStatus(session), false);
            case DelegateMcpServer.ResultTool:
                var wait = Math.Clamp(Int(arguments, "wait_seconds"), 0, DelegateMcpServer.MaxWaitSeconds);
                return await AgentResultAsync(session, TimeSpan.FromSeconds(wait));
            default:
                return ("Unknown tool: " + tool, true);
        }
    }

    private async Task<(string, bool)> AgentRequestAsync(Session session, string focus, AgentConfirm confirm)
    {
        var options = Options;
        if (_current.ContainsKey(session.Id)) return (Loc.T("agent.busy"), true);
        if (_auto.ContainsKey(session.Id)) return (Loc.T("agent.autoRunning"), true);
        var (_, wait) = AgentQuota(session);
        if (wait > TimeSpan.Zero) return (Loc.F("agent.quota", options.AgentMaxPerHour, Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))), true);
        var runner = Runner;
        if (!runner.Available) return (Loc.T("agent.noRunner"), true);
        var prep = await PrepareAsync(session);
        if (prep.Error == "not-git") return (Loc.T("agent.notGit"), true);
        if (prep.Error is not null) return (Loc.F("agent.prepFailed", prep.Error), true);
        if (!prep.HasChanges) return (Loc.T("agent.noChanges"), true);
        var extra = string.Join("\n", new[] { options.ExtraInstructions, focus.Length == 0 ? "" : "Focus asked by the session's agent: " + focus }
            .Where(x => x.Length > 0));
        // 확인을 끄더라도 허락하지 않은 저장소 · 비밀값 의심은 사람이 본다.
        if (options.AgentToolConfirm || prep.Allowed is null || prep.Secrets.Count > 0)
        {
            var answer = await confirm(session, prep, extra);
            if (answer is null) return (Loc.T("agent.declined"), true);
            extra = answer;
            // 확인하는 동안 사용자가 직접 맡겼을 수 있다.
            if (_current.ContainsKey(session.Id)) return (Loc.T("agent.busy"), true);
        }
        if (!Start(session, prep, DelegateMode.Manual, extra, byAgent: true)) return (Loc.T("agent.busy"), true);
        _agentRequests.TryAdd(session.Id, []);
        _agentRequests[session.Id].Add(Now());
        return (Loc.F("agent.started", runner.DisplayName, prep.Files), false);
    }

    private string AgentStatus(Session session)
    {
        if (_current.TryGetValue(session.Id, out var running))
            return Loc.F("agent.status.running", running.RunnerName, (int)(Now() - running.StartedAt).TotalSeconds);
        if (_latest.GetValueOrDefault(session.Id) is not { } job) return Loc.T("agent.status.none");
        return job.State switch
        {
            JobState.Failed => Loc.F("agent.status.failed", job.RunnerName, job.Error ?? ""),
            JobState.Discarded => Loc.T("agent.result.discarded"),
            JobState.Returned => Loc.F("agent.status.returned", job.RunnerName),
            _ => Loc.F("agent.status.done", job.RunnerName, job.Result?.Findings.Count ?? 0,
                DelegatePolicy.AtLeast(job.Result?.Findings ?? [], DelegatePolicy.ParseSeverity(Options.MinSeverity)).Count),
        };
    }

    private async Task<(string, bool)> AgentResultAsync(Session session, TimeSpan wait)
    {
        if (_current.TryGetValue(session.Id, out var running))
        {
            if (wait <= TimeSpan.Zero) return (Loc.F("agent.result.running", (int)(Now() - running.StartedAt).TotalSeconds), false);
            var tcs = new TaskCompletionSource<DelegationJob>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.TryAdd(session.Id, []);
            _waiters[session.Id].Add(tcs);
            try
            {
                await tcs.Task.WaitAsync(wait);
            }
            catch (TimeoutException)
            {
                _waiters.GetValueOrDefault(session.Id)?.Remove(tcs);
                return (Loc.F("agent.result.running", (int)(Now() - running.StartedAt).TotalSeconds), false);
            }
            catch (TaskCanceledException)
            {
                return (Loc.T("agent.status.none"), true);
            }
        }
        if (_latest.GetValueOrDefault(session.Id) is not { } job) return (Loc.T("agent.status.none"), true);
        if (job.State == JobState.Discarded) return (Loc.T("agent.result.discarded"), true);
        if (job.Result is not { } result) return (Loc.F("agent.status.failed", job.RunnerName, job.Error ?? ""), true);
        var options = Options;
        var min = DelegatePolicy.ParseSeverity(options.MinSeverity);
        var picked = DelegatePolicy.AtLeast(result.Findings, min);
        var text = picked.Count == 0
            ? Loc.F("agent.result.none", DelegatePolicy.SeverityLabel(min, Loc.Language != "en"), result.Summary)
            : DelegatePolicy.BuildReturnText(job.RunnerName, picked, options.MaxReturnChars, Loc.Language);
        if (job.Error is { Length: > 0 } partial) text += "\n" + Loc.F("agent.result.partial", partial);
        job.State = JobState.Returned;
        AppLog.Info($"맡기기 결과를 에이전트가 가져감 {session.Id} {job.Id} {text.Length}자");
        UpdateBadge(session);
        Changed?.Invoke();
        return (text, false);
    }

    private static string Text(JsonObject o, string name, int max)
    {
        var v = o[name] is JsonValue j && j.TryGetValue<string>(out var s) ? s.Trim() : "";
        return v.Length > max ? v[..max] : v;
    }

    private static int Int(JsonObject o, string name) =>
        o[name] is not JsonValue j ? 0
        : j.TryGetValue<int>(out var i) ? i
        : j.TryGetValue<double>(out var d) && !double.IsNaN(d) ? (int)Math.Clamp(d, int.MinValue, int.MaxValue)
        : 0;

    /// <summary>MCP 서버가 보낸 요청 본문(<c>{"tool": …, "arguments": {…}}</c>)을 읽는다.</summary>
    public static (string Tool, JsonObject Arguments)? ParseAgentRequest(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject o || o["tool"] is not JsonValue t || !t.TryGetValue<string>(out var tool)) return null;
            return (tool, o["arguments"] as JsonObject is { } a ? (JsonObject)a.DeepClone() : new JsonObject());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string AgentAnswer(string text, bool isError) =>
        new JsonObject { ["text"] = text, ["isError"] = isError }.ToJsonString();

    public static string ReasonText(StopReason reason) => reason switch
    {
        StopReason.NoFindings => Loc.T("delegate.stop.noFindings"),
        StopReason.MaxRounds => Loc.T("delegate.stop.maxRounds"),
        StopReason.TimeLimit => Loc.T("delegate.stop.timeLimit"),
        StopReason.Repeated => Loc.T("delegate.stop.repeated"),
        StopReason.NoChange => Loc.T("delegate.stop.noChange"),
        StopReason.TurnFailed => Loc.T("delegate.stop.turnFailed"),
        StopReason.ReviewFailed => Loc.T("delegate.stop.reviewFailed"),
        StopReason.UserInput => Loc.T("delegate.stop.userInput"),
        StopReason.UserStopped => Loc.T("delegate.stop.userStopped"),
        StopReason.NeedsConfirm => Loc.T("delegate.stop.needsConfirm"),
        _ => "",
    };

    /// <summary>수준 이름(off · manual · semi · auto, null 이면 기본값 따르기)을 화면 글로.</summary>
    public static string ModeLabel(string? name) => name switch
    {
        null or "" => Loc.T("delegate.mode.default"),
        "off" => Loc.T("delegate.mode.off"),
        "semi" => Loc.T("delegate.mode.semi"),
        "auto" => Loc.T("delegate.mode.auto"),
        _ => Loc.T("delegate.mode.manual"),
    };
}
