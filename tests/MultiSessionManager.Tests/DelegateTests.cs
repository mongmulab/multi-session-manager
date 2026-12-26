using MultiSessionManager.Delegation;
using MultiSessionManager.Git;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

public sealed class DelegateTests : TempDirTest
{
    // ── 수준 ──

    [Theory]
    // 전역이 끔이면 세션이 무엇을 골라도 끔.
    [InlineData("off", "auto", "auto", DelegateMode.Off)]
    // 세션이 고르지 않으면 전역값.
    [InlineData("semi", null, "auto", DelegateMode.Semi)]
    // 전역 기본값으로 자동은 고를 수 없다(반자동으로 내린다).
    [InlineData("auto", null, "auto", DelegateMode.Semi)]
    // 자동은 세션이 직접 켠다.
    [InlineData("manual", "auto", "auto", DelegateMode.Auto)]
    // 저장소 상한이 자른다.
    [InlineData("manual", "auto", "semi", DelegateMode.Semi)]
    [InlineData("semi", null, "manual", DelegateMode.Manual)]
    // 허락받지 않은 저장소는 수동까지(시작할 때 묻는다).
    [InlineData("semi", "auto", null, DelegateMode.Manual)]
    // 세션이 끄면 끔.
    [InlineData("semi", "off", "auto", DelegateMode.Off)]
    public void Effective_level_is_the_lowest(string global, string? session, string? repoMax, DelegateMode expected) =>
        Assert.Equal(expected, DelegatePolicy.Effective(global, session, repoMax));

    [Fact]
    public void Options_are_clamped_when_loaded()
    {
        var o = new DelegateOptions { Mode = "auto", AutoMaxRounds = 9, ReviewTimeoutMinutes = 0, MinSeverity = "weird", MaxReturnChars = 5, Reviewer = "x" };
        o.Repos.Add(new DelegateRepo { Path = " ", MaxMode = "auto" });
        o.Repos.Add(new DelegateRepo { Path = @"C:\a", MaxMode = "off" });
        o.Normalize();
        Assert.Equal("semi", o.Mode);
        Assert.Equal(DelegateOptions.MaxRoundsLimit, o.AutoMaxRounds);
        Assert.Equal(1, o.ReviewTimeoutMinutes);
        Assert.Equal("medium", o.MinSeverity);
        Assert.Equal(1000, o.MaxReturnChars);
        Assert.Equal("codex", o.Reviewer);
        Assert.Equal("manual", Assert.Single(o.Repos).MaxMode);
    }

    [Fact]
    public void Defaults_are_manual_two_rounds_and_nothing_allowed()
    {
        var o = new AppSettings().Delegate;
        Assert.Equal("manual", o.Mode);
        Assert.Equal(2, o.AutoMaxRounds);
        Assert.Empty(o.Repos);
        Assert.True(o.AutoStopOnRepeat && o.AutoStopOnFailure && o.AutoStopOnInput);
        Assert.False(o.AutoConfirmReturn);
    }

    // ── 저장소 판정 ──

    [Theory]
    [InlineData(@"C:\work\app\.git", @"C:\work\app")]
    [InlineData(@"C:/work/app/.git/", @"C:\work\app")]
    [InlineData(@"C:\work\bare.git", @"C:\work\bare.git")]
    public void Repo_key_is_the_parent_of_the_common_git_dir(string commonDir, string expected) =>
        Assert.Equal(expected, DelegatePolicy.RepoKeyFromCommonDir(commonDir), StringComparer.OrdinalIgnoreCase);

    private string Repo => Path.Combine(Dir, "app");

    private void InitRepo()
    {
        Directory.CreateDirectory(Repo);
        Assert.True(GitCli.Run(Repo, "init", "-q").Ok);
        GitCli.Run(Repo, "config", "user.name", "t");
        GitCli.Run(Repo, "config", "user.email", "t@example.com");
        GitCli.Run(Repo, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\n");
        GitCli.Run(Repo, "add", "-A");
        Assert.True(GitCli.Run(Repo, "commit", "-q", "-m", "init").Ok);
    }

    [Fact]
    public void Worktree_is_judged_by_its_original_repository()
    {
        InitRepo();
        var (wt, error) = GitWorktree.Add(Repo, "task-1");
        Assert.Null(error);
        Assert.Equal(Path.GetFullPath(Repo), GitDiff.MainRepository(wt!.Path), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFullPath(Repo), GitDiff.MainRepository(Repo), StringComparer.OrdinalIgnoreCase);
        var allowed = new List<DelegateRepo> { new() { Path = Repo } };
        Assert.NotNull(DelegatePolicy.FindRepo(allowed, GitDiff.MainRepository(wt.Path)));
        Directory.CreateDirectory(Path.Combine(Dir, "plain"));
        Assert.Null(GitDiff.MainRepository(Path.Combine(Dir, "plain")));
    }

    [Fact]
    public void Unified_text_has_changed_and_new_files_but_not_files_that_were_already_there()
    {
        InitRepo();
        File.WriteAllText(Path.Combine(Repo, "old-untracked.txt"), "before session\n");
        var baseline = GitDiff.Snapshot(Repo);
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\ntwo\n");
        File.WriteAllText(Path.Combine(Repo, "b.txt"), "new file\n");
        var (text, files, truncated, error) = GitDiff.UnifiedText(Repo, baseline);
        Assert.Null(error);
        Assert.False(truncated);
        Assert.Equal(2, files);
        Assert.Contains("+two", text);
        Assert.Contains("+++ b/b.txt", text);
        Assert.Contains("+new file", text);
        Assert.DoesNotContain("old-untracked", text);
        var (cut, _, wasCut, _) = GitDiff.UnifiedText(Repo, baseline, 20);
        Assert.True(wasCut);
        Assert.Equal(20, cut.Length);
    }

    // ── 비밀값 ──

    [Theory]
    [InlineData("+password: hunter22secret", "password")]
    [InlineData("+  \"apiKey\": \"abcdef123456\"", "password")]
    [InlineData("+-----BEGIN RSA PRIVATE KEY-----", "private-key")]
    [InlineData("+aws = AKIAABCDEFGHIJKLMNOP", "aws-key")]
    [InlineData("+token=ghp_abcdefghijklmnopqrstuvwxyz0123456789", "github-token")]
    [InlineData("+Server=db;User Id=sa;Password=Sup3r;", "connection-string")]
    public void Finds_secrets_in_added_lines(string line, string kind)
    {
        var diff = "diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1,0 +10,1 @@\n" + line + "\n";
        var hit = Assert.Single(DelegatePolicy.ScanSecrets(diff));
        Assert.Equal(kind, hit.Kind);
        Assert.Equal("x", hit.File);
        Assert.Equal(10, hit.Line);
    }

    [Theory]
    [InlineData("+password: ${DB_PASSWORD}")]
    [InlineData("+password = os.environ['PW']")]
    [InlineData("+password: <your password>")]
    [InlineData("+password: null")]
    [InlineData("-password: hunter22secret")]
    [InlineData(" password: hunter22secret")]
    [InlineData("+var passwordLength = 12;")]
    public void Ignores_references_placeholders_and_unchanged_lines(string line)
    {
        var diff = "--- a/x\n+++ b/x\n@@ -1,1 +1,1 @@\n" + line + "\n";
        Assert.Empty(DelegatePolicy.ScanSecrets(diff));
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("config/.env.local")]
    [InlineData("certs/server.pem")]
    [InlineData("id_rsa")]
    public void Flags_secret_file_names(string name)
    {
        var diff = $"diff --git a/{name} b/{name}\nnew file\n--- /dev/null\n+++ b/{name}\n@@ -0,0 +1,1 @@\n+x\n";
        Assert.Contains(DelegatePolicy.ScanSecrets(diff), h => h.Kind == "file" && h.File == name);
    }

    // ── 결과 ──

    [Fact]
    public void Parses_codex_result_and_orders_by_severity()
    {
        // 2026-12-26 codex exec --output-schema 실측 모양.
        const string json = """
            {"summary":"2건","findings":[
              {"severity":"low","file":"calc.py","line":5,"title":"제너레이터","detail":"len 불가"},
              {"severity":"high","file":"calc.py","line":5,"title":"0으로 나눔","detail":"빈 목록"}]}
            """;
        var r = DelegatePolicy.ParseResult(json)!;
        Assert.Equal("2건", r.Summary);
        Assert.Equal([Severity.High, Severity.Low], r.Findings.Select(f => f.Severity));
        Assert.Null(DelegatePolicy.ParseResult("not json"));
        Assert.Empty(DelegatePolicy.ParseResult("""{"summary":"ok","findings":[]}""")!.Findings);
    }

    [Fact]
    public void Return_text_marks_it_as_an_opinion_and_fits_the_limit()
    {
        var findings = Enumerable.Range(1, 40)
            .Select(i => new Finding(Severity.Medium, "f.cs", i, $"제목 {i}", "줄\n바꿈이 있는 설명 " + new string('가', 100)))
            .ToList();
        var text = DelegatePolicy.BuildReturnText("Codex", findings, 2000, "ko");
        Assert.StartsWith("[Codex 리뷰 · 의견]", text);
        Assert.Contains("그대로 따르지 말고", text);
        Assert.Contains("실행하지 마세요", text);
        Assert.Contains("1. [보통] f.cs:1 제목 1", text);
        Assert.Contains("건은 줄였습니다", text);
        Assert.True(text.Length <= 2000);
        // 지적 하나는 한 줄이다.
        Assert.DoesNotContain("줄\n바꿈", text);
        Assert.StartsWith("[Codex review · opinion]", DelegatePolicy.BuildReturnText("Codex", findings.Take(1).ToList(), 2000, "en"));
    }

    [Fact]
    public void Prompt_has_the_diff_and_extra_instructions()
    {
        var p = DelegatePolicy.BuildPrompt("+x", "보안 위주로", truncated: true);
        Assert.Contains("Do NOT modify any files", p);
        Assert.Contains("보안 위주로", p);
        Assert.Contains("truncated", p);
        Assert.Contains("```diff\n+x", p.Replace("\r\n", "\n"));
    }

    // ── 시작 · 멈춤 ──

    [Theory]
    [InlineData(DelegateMode.Semi, true, "h2", "h1", false, true, true)]
    [InlineData(DelegateMode.Auto, true, "h2", "h1", false, true, true)]
    // 수동이면 저절로 시작하지 않는다.
    [InlineData(DelegateMode.Manual, true, "h2", "h1", false, true, false)]
    // 질문에 답만 한 턴: 변경분이 직전 리뷰와 같다.
    [InlineData(DelegateMode.Semi, true, "h1", "h1", false, true, false)]
    // 변경이 없다.
    [InlineData(DelegateMode.Semi, true, "", null, false, true, false)]
    // 끊긴 턴 · 이미 도는 리뷰 · 허락 안 된 저장소
    [InlineData(DelegateMode.Semi, false, "h2", "h1", false, true, false)]
    [InlineData(DelegateMode.Semi, true, "h2", "h1", true, true, false)]
    [InlineData(DelegateMode.Semi, true, "h2", "h1", false, false, false)]
    public void Auto_start(DelegateMode mode, bool normalEnd, string hash, string? last, bool running, bool allowed, bool expected) =>
        Assert.Equal(expected, DelegatePolicy.ShouldAutoStart(mode, normalEnd, hash, last, running, allowed));

    private static Finding F(string title, Severity s = Severity.Medium) => new(s, "a.cs", 1, title, "");

    [Fact]
    public void After_review_stops_on_no_findings_or_repeats()
    {
        Assert.Equal(StopReason.NoFindings, DelegatePolicy.AfterReview([], null, true));
        Assert.Equal(StopReason.None, DelegatePolicy.AfterReview([F("a"), F("b")], null, true));
        var prev = new HashSet<string> { F("a").Key };
        Assert.Equal(StopReason.Repeated, DelegatePolicy.AfterReview([F("a"), F("b")], prev, true));
        Assert.Equal(StopReason.None, DelegatePolicy.AfterReview([F("a"), F("b"), F("c")], prev, true));
        Assert.Equal(StopReason.None, DelegatePolicy.AfterReview([F("a")], prev, false));
        Assert.Equal([F("x", Severity.High)], DelegatePolicy.AtLeast([F("x", Severity.High), F("y", Severity.Low)], Severity.Medium));
    }

    [Fact]
    public void After_fix_turn_stops_for_each_reason()
    {
        var limit = TimeSpan.FromMinutes(30);
        Assert.Equal(StopReason.None, DelegatePolicy.AfterFixTurn(1, 2, TimeSpan.FromMinutes(5), limit, "h2", "h1", false, true));
        Assert.Equal(StopReason.MaxRounds, DelegatePolicy.AfterFixTurn(2, 2, TimeSpan.FromMinutes(5), limit, "h2", "h1", false, true));
        Assert.Equal(StopReason.TimeLimit, DelegatePolicy.AfterFixTurn(1, 2, TimeSpan.FromMinutes(31), limit, "h2", "h1", false, true));
        Assert.Equal(StopReason.NoChange, DelegatePolicy.AfterFixTurn(1, 2, TimeSpan.FromMinutes(5), limit, "h1", "h1", false, true));
        Assert.Equal(StopReason.TurnFailed, DelegatePolicy.AfterFixTurn(1, 2, TimeSpan.FromMinutes(5), limit, "h2", "h1", true, true));
        Assert.Equal(StopReason.None, DelegatePolicy.AfterFixTurn(1, 2, TimeSpan.FromMinutes(5), limit, "h2", "h1", true, false));
    }

    // ── 입력칸 어림 ──

    [Fact]
    public void Pending_input_is_counted_from_keys()
    {
        var n = Session.CountPending(0, "abc", false);
        Assert.Equal(3, n);
        n = Session.CountPending(n, "\u007f", false);
        Assert.Equal(2, n);
        Assert.Equal(0, Session.CountPending(n, "\r", false));
        Assert.Equal(0, Session.CountPending(n, "\u001b", false));
        Assert.Equal(0, Session.CountPending(n, "\u0003", false));
        Assert.Equal(0, Session.CountPending(n, "\u0015", false));
        // 포커스 보고 같은 제어 순서는 그대로.
        Assert.Equal(2, Session.CountPending(n, "\u001b[I", false));
        // 확인 화면에서 누른 키는 입력칸에 남지 않는다.
        Assert.Equal(0, Session.CountPending(0, "1", true));
        Assert.Equal(0, Session.CountPending(0, "x\r", false));
    }

    // ── 실행기 · 흐름 ──

    [Fact]
    public void Codex_runs_read_only_and_ephemeral_with_stdin_prompt()
    {
        var args = CodexReviewRunner.Arguments(@"C:\w", "s.json", "o.json");
        Assert.Equal(["exec", "-s", "read-only", "--ephemeral"], args.Take(4));
        Assert.Contains("--output-schema", args);
        Assert.Equal("-", args[^1]);
        Assert.DoesNotContain(args, a => a.Contains("bypass", StringComparison.OrdinalIgnoreCase) || a == "--approve-for-me");
    }

    // ── 리뷰어 고르기 ──

    [Theory]
    [InlineData("agy", "agy")]
    [InlineData("BOTH", "both")]
    [InlineData("codex", "codex")]
    [InlineData("gemini", "codex")]
    [InlineData(null, "codex")]
    public void Reviewer_setting_is_codex_agy_or_both(string? value, string expected)
    {
        var o = new DelegateOptions { Reviewer = value! };
        o.Normalize();
        Assert.Equal(expected, o.Reviewer);
    }

    [Fact]
    public void Reviewer_setting_picks_the_runner()
    {
        using var job = new Pty.ProcessJob();
        var settings = new AppSettings();
        Assert.IsType<CodexReviewRunner>(Reviewers.Create("codex", settings, job));
        Assert.IsType<AgyReviewRunner>(Reviewers.Create("agy", settings, job));
        var both = Assert.IsType<CombinedReviewRunner>(Reviewers.Create("both", settings, job));
        Assert.Equal("Codex · agy", both.DisplayName);
        Assert.Equal("both", both.Kind);
    }

    [Theory]
    [InlineData("claude", new[] { "claude" })]
    [InlineData("codex+claude", new[] { "codex", "claude" })]
    [InlineData("agy+claude", new[] { "agy", "claude" })]
    [InlineData("all", new[] { "codex", "agy", "claude" })]
    [InlineData("both", new[] { "codex", "agy" })]
    [InlineData("nope", new[] { "codex" })]
    public void Reviewer_combinations_name_their_members(string name, string[] kinds) =>
        Assert.Equal(kinds, Reviewers.Kinds(name));

    [Fact]
    public void All_three_run_together()
    {
        using var job = new Pty.ProcessJob();
        var all = Assert.IsType<CombinedReviewRunner>(Reviewers.Create("all", new AppSettings(), job));
        Assert.Equal("Codex · agy · Claude", all.DisplayName);
        Assert.Equal("all", all.Kind);
        Assert.IsType<ClaudeReviewRunner>(Reviewers.Create("claude", new AppSettings(), job));
    }

    [Fact]
    public void Claude_reviews_with_read_tools_only_and_without_user_settings()
    {
        var args = ClaudeReviewRunner.Arguments();
        Assert.Equal("-p", args[0]);
        Assert.Equal("Read,Grep,Glob", args[args.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("", args[args.ToList().IndexOf("--setting-sources") + 1]);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--no-session-persistence", args);
        Assert.Contains("""{"disableAllHooks":true}""", args);
        Assert.DoesNotContain(args, a => a.Contains("dangerously", StringComparison.OrdinalIgnoreCase) || a == "bypassPermissions" || a.Contains("Bash") || a.Contains("Edit") || a.Contains("Write"));
        // 스키마는 한 줄로 넘긴다.
        Assert.DoesNotContain('\n', args[args.ToList().IndexOf("--json-schema") + 1]);
    }

    [Fact]
    public void Claude_output_is_read_from_structured_output_or_reported()
    {
        var ok = """{"type":"result","subtype":"success","is_error":false,"result":"x","structured_output":{"summary":"s","findings":[{"severity":"high","file":"m.py","line":2,"title":"t","detail":"d"}]}}""";
        var (r, err) = ClaudeReviewRunner.ParseOutput(ok);
        Assert.Null(err);
        Assert.Equal("t", r!.Findings.Single().Title);
        var text = """{"type":"result","is_error":false,"result":"{\"summary\":\"s2\",\"findings\":[]}"}""";
        Assert.Equal("s2", ClaudeReviewRunner.ParseOutput(text).Result!.Summary);
        var failed = """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Not logged in"}""";
        Assert.Equal((null, "Not logged in"), ClaudeReviewRunner.ParseOutput(failed));
        Assert.Equal("no-output", ClaudeReviewRunner.ParseOutput("").Error);
    }

    [Fact]
    public void Findings_on_the_same_spot_from_several_reviewers_become_one()
    {
        var merged = DelegatePolicy.MergeAgreeing(
        [
            new Finding(Severity.Medium, "m.py", 2, "뺄셈", "a", "Codex"),
            new Finding(Severity.High, "M.py", 3, "덧셈 대신 뺄셈", "b", "agy"),
            new Finding(Severity.Low, "m.py", 2, "같은 리뷰어의 다른 지적", "c", "agy"),
            new Finding(Severity.Low, "m.py", 30, "먼 곳", "d", "Claude"),
            new Finding(Severity.Low, "", 0, "파일 없음", "e", "Claude"),
        ]);
        Assert.Equal(4, merged.Count);
        var top = merged[0];
        Assert.Equal("덧셈 대신 뺄셈", top.Title); // 심각도가 높은 쪽 글
        Assert.Equal("agy · Codex", top.Reviewer);
        Assert.Contains(merged, f => f.Title == "같은 리뷰어의 다른 지적" && f.Reviewer == "agy");
    }

    [Fact]
    public void Delegator_asks_the_setting_each_time()
    {
        var settings = new AppSettings();
        var d = new Delegator(() => settings, name => new NamedRunner(name, () => null));
        Assert.Equal("codex", d.Runner.Kind);
        settings.Delegate.Reviewer = "agy";
        Assert.Equal("agy", d.Runner.Kind);
    }

    [Fact]
    public void Agy_runs_in_plan_mode_and_reads_the_prompt_from_a_file()
    {
        var args = AgyReviewRunner.Arguments(@"C:\w\prompt.md", @"C:\w", @"C:\w\schema.json", TimeSpan.FromMinutes(10));
        Assert.Equal(["--mode", "plan", "--sandbox"], args.Take(3));
        Assert.Contains("--json-schema", args);
        Assert.Equal(["--add-dir", @"C:\w"], args.SkipWhile(a => a != "--add-dir").Take(2));
        Assert.Equal("600s", args[args.ToList().IndexOf("--print-timeout") + 1]);
        // -p 는 값을 붙여 쓴다(따로 쓰면 다음 인자를 지시문으로 먹는다). 지시문에 파일 경로가 들어간다.
        Assert.StartsWith("-p=", args[^1]);
        Assert.Contains(@"C:\w\prompt.md", args[^1]);
        Assert.DoesNotContain(args, a => a.Contains("dangerously", StringComparison.OrdinalIgnoreCase) || a == "accept-edits" || a == "auto");
    }

    [Fact]
    public void Agy_output_is_read_from_structured_output()
    {
        var json = """
            {"conversation_id":"78f578eb-96c4-4870-a72d-58b634103aa1","status":"SUCCESS","response":"",
             "structured_output":{"summary":"둘","findings":[{"severity":"low","file":"m.py","line":5,"title":"b","detail":"d"},
                                                           {"severity":"high","file":"m.py","line":2,"title":"a","detail":"d"}]}}
            """;
        var (r, id, err) = AgyReviewRunner.ParseOutput(json);
        Assert.Null(err);
        Assert.Equal("78f578eb-96c4-4870-a72d-58b634103aa1", id);
        Assert.Equal("둘", r!.Summary);
        Assert.Equal(["a", "b"], r.Findings.Select(f => f.Title));
    }

    [Fact]
    public void Agy_output_falls_back_to_the_response_text()
    {
        var json = """{"conversation_id":"x","status":"SUCCESS","response":"{\"summary\":\"ok\",\"findings\":[]}\n"}""";
        var (r, _, err) = AgyReviewRunner.ParseOutput(json);
        Assert.Null(err);
        Assert.Equal("ok", r!.Summary);
    }

    [Theory]
    [InlineData("""{"conversation_id":"","status":"ERROR","error":"Error: empty prompt"}""", "Error: empty prompt")]
    [InlineData("""{"conversation_id":"c","status":"SUCCESS","response":"그냥 글"}""", "bad-output")]
    [InlineData("agy: not logged in", "no-output")]
    public void Agy_failures_are_reported(string stdout, string expected)
    {
        var (r, _, err) = AgyReviewRunner.ParseOutput(stdout);
        Assert.Null(r);
        Assert.Equal(expected, err);
    }

    [Fact]
    public async Task Both_reviewers_are_merged_and_tagged()
    {
        var codex = new NamedRunner("codex", () => new ReviewResult("c", DelegatePolicy.Tag([new Finding(Severity.Low, "a.cs", 40, "same", "")], "Codex")));
        var agy = new NamedRunner("agy", () => new ReviewResult("a", DelegatePolicy.Tag([F("big", Severity.High)], "agy")));
        var both = new CombinedReviewRunner([codex, agy]);
        var o = await both.RunAsync(new ReviewRequest("t-" + Guid.NewGuid().ToString("N"), Dir, "p", TimeSpan.FromMinutes(1)), default);
        Assert.Null(o.Error);
        Assert.Equal(["big", "same"], o.Result!.Findings.Select(f => f.Title));
        Assert.Equal(["agy", "Codex"], o.Result.Findings.Select(f => f.Reviewer));
        Assert.Contains("codex: c", o.Result.Summary);
        Assert.Contains("agy: a", o.Result.Summary);
        // 각자 하위 폴더에 기록한다.
        Assert.EndsWith(Path.DirectorySeparatorChar + "codex", codex.LastJobId);
        Assert.NotEqual(codex.LastJobId, agy.LastJobId);
        var text = DelegatePolicy.BuildReturnText(both.DisplayName, o.Result.Findings, 4000, "ko");
        Assert.Contains("[높음 · agy]", text);
        Assert.Contains("[낮음 · Codex]", text);
        // 같은 곳을 짚으면 한 줄이 된다.
        codex = new NamedRunner("codex", () => new ReviewResult("c", DelegatePolicy.Tag([F("same", Severity.Low)], "Codex")));
        var agree = new CombinedReviewRunner([codex, new NamedRunner("claude", () => new ReviewResult("x", DelegatePolicy.Tag([F("same2", Severity.Medium)], "Claude")))], "codex+claude");
        var one = await agree.RunAsync(new ReviewRequest("t-" + Guid.NewGuid().ToString("N"), Dir, "p", TimeSpan.FromMinutes(1)), default);
        Assert.Equal("Claude · Codex", one.Result!.Findings.Single().Reviewer);
    }

    [Fact]
    public async Task One_failed_reviewer_keeps_the_other_result()
    {
        var both = new CombinedReviewRunner([new NamedRunner("codex", () => null), new NamedRunner("agy", () => new ReviewResult("a", [F("x")]))]);
        var o = await both.RunAsync(new ReviewRequest("t-" + Guid.NewGuid().ToString("N"), Dir, "p", TimeSpan.FromMinutes(1)), default);
        Assert.Single(o.Result!.Findings);
        Assert.Equal("codex: boom", o.Error);

        var none = new CombinedReviewRunner([new NamedRunner("codex", () => null), new NamedRunner("agy", () => null)]);
        var f = await none.RunAsync(new ReviewRequest("t-" + Guid.NewGuid().ToString("N"), Dir, "p", TimeSpan.FromMinutes(1)), default);
        Assert.Null(f.Result);
        Assert.Equal("codex: boom / agy: boom", f.Error);
    }

    [Fact]
    public void One_reviewer_does_not_repeat_its_name_on_each_finding()
    {
        var text = DelegatePolicy.BuildReturnText("agy", DelegatePolicy.Tag([F("x")], "agy"), 4000, "ko");
        Assert.Contains("1. [보통] a.cs:1 x", text);
    }

    private sealed class NamedRunner(string kind, Func<ReviewResult?> result, bool available = true) : IReviewRunner
    {
        public string? LastJobId;
        public string Kind => kind;
        public string DisplayName => kind;
        public bool Available => available;
        public Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
        {
            LastJobId = request.JobId;
            var r = result();
            return Task.FromResult(new ReviewOutcome(r, r is null ? "boom" : null, r is null ? 1 : 0, ""));
        }
    }

    private sealed class FakeRunner(Func<ReviewResult?> result) : IReviewRunner
    {
        public int Calls;
        public string Kind => "fake";
        public string DisplayName => "Fake";
        public bool Available => true;
        public Task<ReviewOutcome> RunAsync(ReviewRequest request, CancellationToken ct)
        {
            Calls++;
            var r = result();
            return Task.FromResult(new ReviewOutcome(r, r is null ? "boom" : null, r is null ? 1 : 0, ""));
        }
    }

    private (Session Session, AppSettings Settings) AutoSession()
    {
        InitRepo();
        var settings = new AppSettings();
        settings.Delegate.StartDelaySeconds = 0;
        settings.Delegate.Repos.Add(new DelegateRepo { Path = Repo, MaxMode = "auto" });
        var session = new Session(new SessionRecord { WorkingDirectory = Repo, DelegateMode = "auto" }) { RepoRoot = Repo };
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "changed\n");
        return (session, settings);
    }

    private static async Task<StopReason> RunUntilStopped(Delegator d, Session session, bool failed = false)
    {
        var stopped = new TaskCompletionSource<StopReason>();
        d.AutoStopped += (_, r) => stopped.TrySetResult(r);
        await d.OnTurnEndedAsync(session, failed);
        return await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Auto_loop_stops_when_the_reviewer_finds_nothing()
    {
        var (session, settings) = AutoSession();
        var runner = new FakeRunner(() => new ReviewResult("ok", []));
        var d = new Delegator(() => settings, runner);
        Assert.Equal(StopReason.NoFindings, await RunUntilStopped(d, session));
        Assert.Equal(1, runner.Calls);
        Assert.False(d.IsAuto(session));
    }

    [Fact]
    public async Task Auto_loop_does_not_paste_into_a_session_that_cannot_take_input()
    {
        // 세션이 떠 있지 않으면(입력을 기다리지 않으면) 넣지 않고 확인을 기다린다.
        var (session, settings) = AutoSession();
        var d = new Delegator(() => settings, new FakeRunner(() => new ReviewResult("", [F("bug")])));
        Assert.Equal(StopReason.NeedsConfirm, await RunUntilStopped(d, session));
        Assert.Equal(JobState.Done, d.Latest(session)!.State);
    }

    [Fact]
    public async Task Auto_loop_stops_when_the_review_fails()
    {
        var (session, settings) = AutoSession();
        var d = new Delegator(() => settings, new FakeRunner(() => null));
        Assert.Equal(StopReason.ReviewFailed, await RunUntilStopped(d, session));
        Assert.Equal(JobState.Failed, d.Latest(session)!.State);
    }

    [Fact]
    public async Task Nothing_starts_in_a_repository_that_is_not_allowed_or_has_secrets()
    {
        var (session, settings) = AutoSession();
        settings.Delegate.Repos.Clear();
        var runner = new FakeRunner(() => new ReviewResult("", []));
        var d = new Delegator(() => settings, runner);
        await d.OnTurnEndedAsync(session, false);
        Assert.Equal(0, runner.Calls);

        settings.Delegate.Repos.Add(new DelegateRepo { Path = Repo, MaxMode = "auto" });
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "password: hunter22secret\n");
        await d.OnTurnEndedAsync(session, false);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Semi_reviews_once_per_change_and_never_on_failed_turns()
    {
        var (session, settings) = AutoSession();
        session.Record.DelegateMode = "semi";
        var runner = new FakeRunner(() => new ReviewResult("", [F("x")]));
        var d = new Delegator(() => settings, runner);
        var done = new TaskCompletionSource();
        d.Finished += (_, _) => done.TrySetResult();
        await d.OnTurnEndedAsync(session, failed: true);
        Assert.Equal(0, runner.Calls);
        await d.OnTurnEndedAsync(session, false);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, runner.Calls);
        Assert.False(d.IsAuto(session));
        // 같은 변경분이면 다시 하지 않는다(질문에 답만 한 턴).
        await d.OnTurnEndedAsync(session, false);
        Assert.Equal(1, runner.Calls);
    }
}
