using MultiSessionManager.Agents;
using MultiSessionManager.Delegation;
using MultiSessionManager.Git;
using Xunit.Abstractions;

namespace MultiSessionManager.Tests;

/// <summary>
/// 리뷰어를 실제 CLI 로 돌린다. 지적이 나오는지, 파일을 고치지 않는지, agy 는 대화를 남기지 않는지.
/// MSM_AGY_LIVE=1 · MSM_CODEX_LIVE=1 일 때만 돈다.
/// </summary>
public sealed class ReviewLiveTests(ITestOutputHelper output) : TempDirTest
{
    private const string Changed = "def add(a, b):\n    return a - b\n\n\ndef div(a, b):\n    return a / b\n";

    private string Repo => Path.Combine(Dir, "app");

    private string Prepare()
    {
        Directory.CreateDirectory(Repo);
        GitCli.Run(Repo, "init", "-q");
        GitCli.Run(Repo, "config", "user.name", "t");
        GitCli.Run(Repo, "config", "user.email", "t@example.com");
        GitCli.Run(Repo, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Repo, "m.py"), "def add(a, b):\n    return a + b\n");
        GitCli.Run(Repo, "add", "-A");
        GitCli.Run(Repo, "commit", "-q", "-m", "init");
        File.WriteAllText(Path.Combine(Repo, "m.py"), Changed);
        var (diff, files, truncated, error) = GitDiff.UnifiedText(Repo, null, 200_000);
        Assert.Null(error);
        Assert.Equal(1, files);
        return DelegatePolicy.BuildPrompt(diff, "", truncated);
    }

    private static int Conversations() =>
        Directory.Exists(AgyAdapter.DefaultConversationsDirectory())
            ? Directory.GetFiles(AgyAdapter.DefaultConversationsDirectory(), "*.db").Length
            : 0;

    private async Task<ReviewOutcome> Run(IReviewRunner runner)
    {
        var prompt = Prepare();
        var outcome = await runner.RunAsync(new ReviewRequest("live-" + Guid.NewGuid().ToString("N")[..8], Repo, prompt, TimeSpan.FromMinutes(5)), default);
        output.WriteLine($"{runner.DisplayName}: {outcome.Error} {outcome.OutputFolder}");
        foreach (var f in outcome.Result?.Findings ?? []) output.WriteLine($"[{f.Severity}·{f.Reviewer}] {f.File}:{f.Line} {f.Title}");
        Assert.Equal(Changed, File.ReadAllText(Path.Combine(Repo, "m.py")));
        Assert.Equal(["m.py"], Directory.GetFiles(Repo).Select(Path.GetFileName));
        return outcome;
    }

    [AgyLiveFact]
    public async Task Agy_reviews_read_only_and_leaves_no_conversation()
    {
        using var job = new Pty.ProcessJob();
        var before = Conversations();
        var outcome = await Run(new AgyReviewRunner(AgyAdapter.Locate(), job));
        Assert.Null(outcome.Error);
        Assert.NotEmpty(outcome.Result!.Findings);
        Assert.All(outcome.Result.Findings, f => Assert.Equal("agy", f.Reviewer));
        Assert.Equal(before, Conversations());
    }

    [AgyLiveFact]
    public async Task Both_reviewers_return_findings_from_each()
    {
        if (Environment.GetEnvironmentVariable("MSM_CODEX_LIVE") != "1") return;
        using var job = new Pty.ProcessJob();
        var outcome = await Run(Reviewers.Create("both", new AppSettings(), job));
        Assert.Null(outcome.Error);
        Assert.Equal(["Codex", "agy"], outcome.Result!.Findings.Select(f => f.Reviewer).Distinct().Order(StringComparer.Ordinal));
    }
}
