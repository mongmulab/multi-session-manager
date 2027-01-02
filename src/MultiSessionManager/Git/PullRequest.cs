using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Git;

public enum CheckState { Passed, Failed, Pending, Skipped }

/// <summary>PR 의 검사 하나. JobId 는 GitHub Actions 일 때만 있고, 그때만 로그를 받을 수 있다.</summary>
public sealed record PrCheck(string Name, string Workflow, CheckState State, string Link)
{
    public string Title => Workflow.Length > 0 && Workflow != Name ? Workflow + " / " + Name : Name;
    public string? JobId => Regex.Match(Link, @"/actions/runs/\d+/job/(\d+)") is { Success: true } m ? m.Groups[1].Value : null;
}

/// <summary>
/// 리뷰 의견 하나(해결되지 않은 줄 댓글 묶음이거나 리뷰 총평). Trusted 는 저장소 관계자가 쓴 것인지다.
/// 공개 저장소에는 누구나 댓글을 달 수 있어, 모르는 사람의 글은 사람이 골라야만 세션에 넣는다.
/// </summary>
public sealed record PrComment(string Author, string Path, int Line, string Body, bool Trusted)
{
    public string Where => Path.Length == 0 ? "" : Line > 0 ? $"{Path}:{Line}" : Path;
}

/// <summary>지금 브랜치의 PR. 읽기만 한다: 커밋 · 푸시 · PR 만들기 · 댓글 달기는 하지 않는다.</summary>
public sealed partial record PullRequest(int Number, string Title, string Url, string State, string Branch, string Base,
    IReadOnlyList<PrCheck> Checks, IReadOnlyList<PrComment> Reviews)
{
    public const int MaxLogLines = 80;
    public const int MaxLogChars = 5000;
    private const int MaxPickedLines = 40;
    private const int MaxPickedChars = 2500;
    private const int MaxCommentChars = 1500;

    public const string NotFound = "gh-not-found";

    private const string ThreadQuery =
        "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){pullRequest(number:$number){"
        + "reviewThreads(first:50){nodes{isResolved isOutdated path line comments(first:10){nodes{author{login} authorAssociation body}}}}}}}";

    /// <summary>그 폴더의 지금 브랜치에 딸린 PR 을 읽는다. PR 이 없으면 둘 다 null.</summary>
    public static (PullRequest? Pr, string? Error) Load(string root)
    {
        var view = Gh(root, 30, "pr", "view", "--json", "number,title,url,state,headRefName,baseRefName,statusCheckRollup,reviews");
        if (view.Code == -2) return (null, NotFound);
        if (!view.Ok)
            return view.Error.Contains("no pull requests found", StringComparison.OrdinalIgnoreCase) ? (null, null) : (null, view.FirstErrorLine);
        if (Parse(view.Output) is not { } pr) return (null, "bad-output");
        // {owner} · {repo} 는 gh 가 그 폴더의 저장소로 바꿔 넣는다.
        var threads = Gh(root, 30, "api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", "number=" + pr.Number, "-f", "query=" + ThreadQuery);
        if (threads.Ok) pr = pr with { Reviews = [.. ParseThreads(threads.Output), .. pr.Reviews] };
        else AppLog.Info($"PR 줄 댓글을 읽지 못함 #{pr.Number} {threads.FirstErrorLine}");
        return (pr, null);
    }

    /// <summary>실패한 단계의 로그 끝부분. 받지 못하면 빈 글.</summary>
    public static string FailedLog(string root, PrCheck check)
    {
        if (check.JobId is not { } job) return "";
        var r = Gh(root, 60, "run", "view", "--job", job, "--log-failed");
        if (!r.Ok) AppLog.Info($"검사 로그를 받지 못함 {job} {r.FirstErrorLine}");
        return r.Ok ? TrimLog(r.Output) : "";
    }

    // gh 가 없으면 코드 -2.
    private static GitCli.Result Gh(string root, int seconds, params string[] args)
    {
        var r = GitCli.Exec("gh", root, TimeSpan.FromSeconds(seconds), args);
        return r is { Code: -1, Started: false } ? r with { Code = -2 } : r;
    }

    public static PullRequest? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var checks = Items(root, "statusCheckRollup").Select(ParseCheck).Where(c => c.Name.Length > 0).ToList();
            var reviews = Items(root, "reviews")
                .Where(r => Str(r, "state") is "CHANGES_REQUESTED" or "COMMENTED" && Str(r, "body").Trim().Length > 0)
                .Select(r => new PrComment(Login(r), "", 0, Str(r, "body"), IsTrusted(Str(r, "authorAssociation")))).ToList();
            return new PullRequest(root.GetProperty("number").GetInt32(), Str(root, "title"), Str(root, "url"), Str(root, "state"),
                Str(root, "headRefName"), Str(root, "baseRefName"), checks, reviews);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    // CheckRun 은 status · conclusion, 옛 방식(StatusContext)은 state 하나로 온다.
    private static PrCheck ParseCheck(JsonElement e)
    {
        var context = Str(e, "context");
        if (context.Length > 0) return new PrCheck(context, "", StateOf(Str(e, "state")), Str(e, "targetUrl"));
        var done = Str(e, "status") == "COMPLETED";
        return new PrCheck(Str(e, "name"), Str(e, "workflowName"), done ? StateOf(Str(e, "conclusion")) : CheckState.Pending, Str(e, "detailsUrl"));
    }

    private static CheckState StateOf(string value) => value switch
    {
        "SUCCESS" => CheckState.Passed,
        "FAILURE" or "ERROR" or "TIMED_OUT" or "CANCELLED" or "ACTION_REQUIRED" or "STARTUP_FAILURE" => CheckState.Failed,
        "SKIPPED" or "NEUTRAL" or "STALE" => CheckState.Skipped,
        _ => CheckState.Pending,
    };

    public static IReadOnlyList<PrComment> ParseThreads(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var threads = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest").GetProperty("reviewThreads");
            var list = new List<PrComment>();
            foreach (var t in Items(threads, "nodes"))
            {
                if (t.GetProperty("isResolved").GetBoolean()) continue;
                var comments = Items(t.GetProperty("comments"), "nodes").ToList();
                if (comments.Count == 0) continue;
                // 한 묶음은 하나로 합친다. 한 사람이라도 관계자가 아니면 믿는 글로 치지 않는다.
                var body = comments.Count == 1 ? Str(comments[0], "body") : string.Join("\n", comments.Select(c => Login(c) + ": " + Str(c, "body")));
                var line = t.TryGetProperty("line", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 0;
                list.Add(new PrComment(Login(comments[0]), Str(t, "path"), line, body, comments.All(c => IsTrusted(Str(c, "authorAssociation")))));
            }
            return list;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    private static bool IsTrusted(string association) => association is "OWNER" or "MEMBER" or "COLLABORATOR";

    private static string Login(JsonElement e) =>
        e.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object ? Str(a, "login") : "";

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    /// <summary>
    /// <c>gh run view --log-failed</c> 출력에서 "작업 · 단계 · 시각" 앞머리와 색 코드를 떼고 끝부분만 남긴다.
    /// 오류는 대개 실패한 단계의 끝에 있다.
    /// </summary>
    public static string TrimLog(string raw)
    {
        var lines = raw.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Split('\t', 3) is { Length: 3 } p ? p[2] : l)
            .Select(l => LogNoise().Replace(l, "").TrimEnd())
            .Where(l => l.Length > 0 && !l.StartsWith("##[group]", StringComparison.Ordinal) && !l.StartsWith("##[endgroup]", StringComparison.Ordinal))
            .Select(l => l.Length > 400 ? l[..400] + "…" : l).ToList();
        var kept = new List<string>();
        var size = 0;
        for (var i = lines.Count - 1; i >= 0 && kept.Count < MaxLogLines && size + lines[i].Length < MaxLogChars; i--)
        {
            kept.Insert(0, lines[i]);
            size += lines[i].Length + 1;
        }
        // 시험이 많으면 실패가 로그 중간에 있고 끝에는 합계만 남는다. 잘린 앞부분에서 실패로 보이는 줄과 그 뒤 두 줄을 뽑는다.
        var cut = lines.Take(lines.Count - kept.Count).ToList();
        var picked = new SortedSet<int>();
        for (var i = 0; i < cut.Count && picked.Count < MaxPickedLines; i++)
            if (FailureLine().IsMatch(cut[i])) picked.UnionWith(Enumerable.Range(i, Math.Min(3, cut.Count - i)));
        var early = new StringBuilder();
        foreach (var i in picked.TakeWhile(i => early.Length + cut[i].Length < MaxPickedChars)) early.Append(cut[i]).Append('\n');
        return early + (cut.Count > 0 ? "…\n" : "") + string.Join("\n", kept);
    }

    [GeneratedRegex(@"\[FAIL\]|^\s*(Failed|FAILED|FAIL|not ok|✕|✗|×)[ :]|\berror( [A-Z]+\d+)?:|##\[error\]|^Traceback |Exception:")]
    private static partial Regex FailureLine();

    [GeneratedRegex(@"^\uFEFF?\d{4}-\d\d-\d\dT[\d:.]+Z ?|\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex LogNoise();

    /// <summary>고른 실패 · 의견으로 세션에 넣을 글을 만든다. 고른 것이 없으면 빈 글.</summary>
    public string Compose(IReadOnlyList<(PrCheck Check, string Log)> failed, IReadOnlyList<PrComment> comments)
    {
        if (failed.Count == 0 && comments.Count == 0) return "";
        var sb = new StringBuilder(Loc.F("pr.head", Number, Title));
        foreach (var (check, log) in failed)
        {
            sb.Append("\n\n").Append(Loc.F("pr.failedCheck", check.Title));
            sb.Append('\n').Append(log.Length > 0 ? log : Loc.F("pr.noLog", check.Link));
        }
        for (var i = 0; i < comments.Count; i++)
        {
            if (i == 0) sb.Append("\n\n").Append(Loc.T("pr.comments"));
            var c = comments[i];
            var body = c.Body.Replace("\r\n", "\n").Trim();
            if (body.Length > MaxCommentChars) body = body[..MaxCommentChars] + "…";
            sb.Append('\n').Append(i + 1).Append(". ").Append(c.Where.Length > 0 ? c.Where + " " : "").Append('(').Append(c.Author).Append(")\n").Append(body);
        }
        sb.Append("\n\n").Append(Loc.T("pr.tail"));
        return SessionRelay.Clean(sb.ToString());
    }
}
