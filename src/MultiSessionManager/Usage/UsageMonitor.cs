using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace MultiSessionManager.Usage;

/// <summary>
/// CLI 별 사용량의 마지막 값을 들고 있는다. 사용 한도는 계정 단위라 세션마다 따로 두지 않는다.
/// - Claude: 상태줄 중계가 보내 오는 값(<see cref="ReportClaude"/>)
/// - Codex: 세션 기록(rollout) 파일의 마지막 한도 줄
/// - agy: <c>agy usage --json</c> (한 번에 10초쯤 걸려 드물게 묻는다)
/// </summary>
public sealed class UsageMonitor
{
    private readonly ConcurrentDictionary<string, UsageSnapshot> _latest = new();

    /// <summary>값이 바뀌었다. 부른 스레드에서 불린다.</summary>
    public event Action? Changed;

    public UsageSnapshot? For(string agent) => _latest.TryGetValue(agent, out var s) ? s : null;

    public void Set(UsageSnapshot snapshot)
    {
        _latest[snapshot.Agent] = snapshot;
        Changed?.Invoke();
    }

    public void ReportClaude(string statusJson)
    {
        if (UsageReport.FromClaudeStatus(statusJson, DateTimeOffset.Now) is { } s) Set(s);
    }

    /// <summary>가장 최근에 바뀐 rollout 파일 몇 개의 끝부분에서 한도 줄을 찾는다.</summary>
    public static UsageSnapshot? ReadCodex(string sessionsDirectory, DateTimeOffset now, int files = 5)
    {
        if (!Directory.Exists(sessionsDirectory)) return null;
        IEnumerable<FileInfo> recent;
        try
        {
            // 날짜 폴더(YYYY/MM/DD)라 최근 폴더부터 몇 개만 본다. 전체를 뒤지면 기록이 많을 때 느리다.
            var days = Directory.EnumerateDirectories(sessionsDirectory)
                .SelectMany(y => Directory.EnumerateDirectories(y))
                .SelectMany(m => Directory.EnumerateDirectories(m))
                .OrderByDescending(d => d, StringComparer.Ordinal)
                .Take(7);
            recent = days.SelectMany(d => new DirectoryInfo(d).EnumerateFiles("rollout-*.jsonl"))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(files)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        foreach (var file in recent)
        {
            if (ReadTail(file.FullName, 256 * 1024) is { } tail && UsageReport.FromCodexText(tail, now) is { } found)
                return found;
        }
        return null;
    }

    public static async Task<UsageSnapshot?> ReadAgyAsync(string executable, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(executable) { ArgumentList = { "usage", "--json" } };
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            using var cts = new CancellationTokenSource(timeout);
            var output = p.StandardOutput.ReadToEndAsync(cts.Token);
            _ = p.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return UsageReport.FromAgyUsage(await output, DateTimeOffset.Now);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
    }

    private static string? ReadTail(string path, int bytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, fs.Length - bytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[fs.Length - start];
            fs.ReadExactly(buffer);
            return Encoding.UTF8.GetString(buffer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
