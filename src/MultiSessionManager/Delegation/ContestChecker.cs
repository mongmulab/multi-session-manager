namespace MultiSessionManager.Delegation;

/// <summary>
/// 비교 실행 참가자의 작업 트리에서 검증 명령을 돌린다. 시험 묶음이 겹쳐 PC 를 붙들거나 서로의 포트 · 파일을 건드리지 않게 한 번에 하나씩만.
/// 같은 참가자를 다시 검증하면 돌던 것을 멈추고 새로 시작한다. 모두 같은 스레드(UI)에서 부른다.
/// </summary>
public sealed class ContestChecker(Func<string, string, CancellationToken, Task<VerifyResult>> run)
{
    private sealed record Entry(CancellationTokenSource Cancel, Task Done);

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Dictionary<Contestant, Entry> _running = [];

    /// <summary>참가자의 검증 상태가 바뀌었다.</summary>
    public event Action<Contestant>? Changed;

    public bool IsRunning(Contestant c) => _running.ContainsKey(c);

    /// <summary>검증이 끝나거나 멈출 때까지. 명령이 비었거나 끝까지 가지 않은 참가자면 아무것도 하지 않는다.</summary>
    public async Task CheckAsync(Contestant c, string command)
    {
        if (command.Trim().Length == 0 || !Contest.CanCheck(c)) return;
        await StopAsync(c);
        // 멈추기를 기다리는 사이 지워졌거나 다른 호출이 먼저 시작했을 수 있다.
        if (!Contest.CanCheck(c) || _running.ContainsKey(c)) return;
        var cancel = new CancellationTokenSource();
        var gate = new TaskCompletionSource();
        _running[c] = new Entry(cancel, gate.Task);
        try
        {
            await RunAsync(c, command.Trim(), cancel.Token);
        }
        finally
        {
            _running.Remove(c);
            cancel.Dispose();
            gate.SetResult();
        }
    }

    private async Task RunAsync(Contestant c, string command, CancellationToken ct)
    {
        var entered = false;
        try
        {
            Set(c, ContestCheck.Queued, null);
            await _one.WaitAsync(ct);
            entered = true;
            Set(c, ContestCheck.Running, null);
            var result = await run(c.Folder, command, ct);
            Set(c, result.Passed ? ContestCheck.Passed : ContestCheck.Failed, result);
        }
        catch (OperationCanceledException)
        {
            Set(c, ContestCheck.None, null);
        }
        finally
        {
            if (entered) _one.Release();
        }
    }

    /// <summary>돌거나 기다리는 검증을 멈추고 프로세스가 끝날 때까지 기다린다(작업 트리를 지우기 전에).</summary>
    public async Task StopAsync(Contestant c)
    {
        if (!_running.TryGetValue(c, out var entry)) return;
        entry.Cancel.Cancel();
        await entry.Done;
    }

    private void Set(Contestant c, ContestCheck state, VerifyResult? result)
    {
        c.Check = state;
        c.CheckResult = result;
        Changed?.Invoke(c);
    }
}
