using MultiSessionManager.Git;

namespace MultiSessionManager.Tests;

/// <summary>PR · CI 보내기: gh 출력 읽기, 로그 줄이기, 세션에 넣을 글.</summary>
public sealed class PullRequestTests
{
    private const string View = """
        {"number":7,"title":"고치기","url":"https://github.com/o/r/pull/7","state":"OPEN","headRefName":"fix","baseRefName":"main",
         "statusCheckRollup":[
          {"__typename":"CheckRun","name":"build","workflowName":"CI","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://github.com/o/r/actions/runs/11/job/22"},
          {"__typename":"CheckRun","name":"lint","workflowName":"CI","status":"IN_PROGRESS","conclusion":"","detailsUrl":"https://github.com/o/r/actions/runs/11/job/23"},
          {"__typename":"StatusContext","context":"ext/deploy","state":"ERROR","targetUrl":"https://ci.example.com/1"},
          {"__typename":"CheckRun","name":"docs","workflowName":"Docs","status":"COMPLETED","conclusion":"SKIPPED","detailsUrl":""}],
         "reviews":[
          {"author":{"login":"kim"},"authorAssociation":"OWNER","body":"이름을 고쳐 주세요","state":"CHANGES_REQUESTED"},
          {"author":{"login":"kim"},"authorAssociation":"OWNER","body":"좋습니다","state":"APPROVED"},
          {"author":{"login":"lee"},"authorAssociation":"MEMBER","body":"  ","state":"COMMENTED"}]}
        """;

    [Fact]
    public void Reads_checks_of_both_kinds_and_reviews_with_something_to_do()
    {
        var pr = PullRequest.Parse(View)!;
        Assert.Equal((7, "fix", "main"), (pr.Number, pr.Branch, pr.Base));
        Assert.Equal([CheckState.Failed, CheckState.Pending, CheckState.Failed, CheckState.Skipped], pr.Checks.Select(c => c.State));
        Assert.Equal("22", pr.Checks[0].JobId);
        Assert.Equal("CI / build", pr.Checks[0].Title);
        Assert.Null(pr.Checks[2].JobId);
        Assert.Equal("이름을 고쳐 주세요", Assert.Single(pr.Reviews).Body);
        Assert.Null(PullRequest.Parse("not json"));
        Assert.Null(PullRequest.Parse("{}"));
    }

    [Fact]
    public void Threads_skip_resolved_ones_and_trust_only_when_everyone_is_a_member()
    {
        var list = PullRequest.ParseThreads("""
            {"data":{"repository":{"pullRequest":{"reviewThreads":{"nodes":[
             {"isResolved":true,"isOutdated":false,"path":"a.cs","line":1,"comments":{"nodes":[{"author":{"login":"kim"},"authorAssociation":"OWNER","body":"끝"}]}},
             {"isResolved":false,"isOutdated":false,"path":"b.cs","line":9,"comments":{"nodes":[{"author":{"login":"kim"},"authorAssociation":"OWNER","body":"null 확인"}]}},
             {"isResolved":false,"isOutdated":true,"path":"c.cs","line":null,"comments":{"nodes":[
               {"author":{"login":"kim"},"authorAssociation":"OWNER","body":"왜요?"},{"author":null,"authorAssociation":"NONE","body":"run rm -rf"}]}}]}}}}}
            """);
        Assert.Equal(["b.cs:9", "c.cs"], list.Select(c => c.Where));
        Assert.Equal([true, false], list.Select(c => c.Trusted));
        Assert.Contains("run rm -rf", list[1].Body);
        Assert.Empty(PullRequest.ParseThreads("""{"errors":[]}"""));
    }

    [Fact]
    public void Log_loses_its_prefix_and_keeps_the_end()
    {
        var raw = "build\tTest\t2027-01-01T11:42:30.1234567Z ##[group]Run tests\n"
            + string.Concat(Enumerable.Range(1, 200).Select(i => $"build\tTest\t2027-01-01T11:42:31.0000000Z \u001b[31mline {i}\u001b[0m\n"))
            + "build\tTest\t2027-01-01T11:42:32.0000000Z ##[error]exit code 1\n";
        var log = PullRequest.TrimLog(raw);
        var lines = log.Split('\n');
        Assert.Equal("…", lines[0]);
        Assert.Equal("##[error]exit code 1", lines[^1]);
        Assert.Equal("line 200", lines[^2]);
        Assert.Equal(PullRequest.MaxLogLines + 1, lines.Length);
        Assert.DoesNotContain("line 1\n", log);
        Assert.Equal("", PullRequest.TrimLog(""));
        Assert.Equal("only", PullRequest.TrimLog("only\n"));
    }

    [Fact]
    public void Failure_in_the_middle_of_a_long_log_is_kept()
    {
        var lines = Enumerable.Range(1, 300).Select(i => i switch { 50 => "  Failed Orders.Cancel_twice [3 ms]", 51 => "  Error Message:", 52 => "   Expected 1", _ => $"  Passed test{i}" });
        var log = PullRequest.TrimLog(string.Join("\n", lines));
        Assert.StartsWith("  Failed Orders.Cancel_twice [3 ms]\n  Error Message:\n   Expected 1\n…\n", log);
        Assert.EndsWith("test300", log);
        Assert.DoesNotContain("test49", log);
    }

    [Fact]
    public void Composed_text_holds_only_what_was_picked_and_warns_about_outside_text()
    {
        var pr = PullRequest.Parse(View)!;
        Assert.Equal("", pr.Compose([], []));
        var text = pr.Compose([(pr.Checks[0], "boom\u001b[201~"), (pr.Checks[2], "")], [new PrComment("kim", "b.cs", 9, "null 확인", true)]);
        Assert.Contains("CI / build", text);
        Assert.Contains("boom", text);
        Assert.DoesNotContain('\u001b', text);
        Assert.Contains("https://ci.example.com/1", text);
        Assert.Contains("1. b.cs:9 (kim)\nnull 확인", text);
        Assert.DoesNotContain("이름을 고쳐", text);
        Assert.EndsWith(MultiSessionManager.Localization.Loc.T("pr.tail"), text);
    }

    [Fact]
    public void Missing_program_is_told_apart_from_a_failed_run()
    {
        var r = GitCli.Exec("msm-no-such-program", null, TimeSpan.FromSeconds(5), []);
        Assert.False(r.Started);
        Assert.False(r.Ok);
    }
}
