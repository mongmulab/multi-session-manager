using System.Text;
using System.Text.Json;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

public sealed class PastConversationsTests : TempDirTest
{
    private string Work => Path.Combine(Dir, "work", "api");

    // ---- Claude ----

    private string ClaudeProjects => Path.Combine(Dir, "claude-projects");

    private string ClaudeFile(string folder, string id, DateTime modified, params object[] lines)
    {
        var dir = Path.Combine(ClaudeProjects, PastConversations.ClaudeFolderName(folder));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, id + ".jsonl");
        File.WriteAllLines(file, lines.Select(l => JsonSerializer.Serialize(l)));
        File.SetLastWriteTime(file, modified);
        return id;
    }

    private static object User(string folder, object content, bool meta = false) =>
        new { type = "user", cwd = folder, isMeta = meta, message = new { role = "user", content } };

    [Fact]
    public void Claude_folder_name_replaces_everything_but_letters_and_digits()
    {
        Assert.Equal("D--mcp", PastConversations.ClaudeFolderName(@"D:\mcp"));
        Assert.Equal("D--AI-DESK-01-a", PastConversations.ClaudeFolderName(@"D:\AI_DESK\01_a\"));
        Assert.Equal("D----", PastConversations.ClaudeFolderName(@"D:\사업"));
    }

    [Fact]
    public void Claude_lists_this_folder_newest_first_with_the_best_title()
    {
        var now = DateTime.Now;
        var titled = ClaudeFile(Work, Guid.NewGuid().ToString(), now.AddHours(-1),
            new { type = "mode", mode = "x" },
            User(Work, "<command-name>/clear</command-name>"),
            User(Work, "주문 API 에 시험을 붙여 주세요"),
            new { type = "ai-title", aiTitle = "주문 API 시험" });
        var plain = ClaudeFile(Work, Guid.NewGuid().ToString(), now,
            User(Work, new object[] { new { type = "text", text = "  로그인\n화면 고치기  " } }));
        var renamed = ClaudeFile(Work, Guid.NewGuid().ToString(), now.AddHours(-2),
            User(Work, "첫 질문"), new { type = "custom-title", customTitle = "내가 붙인 이름" });
        ClaudeFile(Work, Guid.NewGuid().ToString(), now, User(Work, "x", meta: true));          // 사람이 쓴 질문 없음
        ClaudeFile(Work, "not-a-guid", now, User(Work, "x"));
        ClaudeFile(Path.Combine(Dir, "work", "web"), Guid.NewGuid().ToString(), now, User(Path.Combine(Dir, "work", "web"), "다른 폴더"));

        var list = PastConversations.Claude(ClaudeProjects, Work);

        Assert.Equal([plain, titled, renamed], list.Select(c => c.Id));
        Assert.Equal("로그인 화면 고치기", list[0].Title);
        Assert.Equal("주문 API 시험", list[1].Title);
        Assert.Equal("내가 붙인 이름", list[2].Title);
    }

    [Fact]
    public void Claude_skips_files_whose_cwd_is_another_folder_with_the_same_mangled_name()
    {
        // "a_b" 와 "a-b" 는 같은 폴더 이름이 된다. 파일 안 cwd 로 가른다.
        var mine = Path.Combine(Dir, "a_b");
        var other = Path.Combine(Dir, "a-b");
        var id = ClaudeFile(mine, Guid.NewGuid().ToString(), DateTime.Now, User(mine, "내 것"));
        ClaudeFile(other, Guid.NewGuid().ToString(), DateTime.Now, User(other, "남의 것"));

        Assert.Equal([id], PastConversations.Claude(ClaudeProjects, mine).Select(c => c.Id));
    }

    [Fact]
    public void Claude_reads_a_late_title_from_the_end_of_a_long_file()
    {
        var id = Guid.NewGuid().ToString();
        var filler = Enumerable.Range(0, 3000).Select(i => (object)new { type = "assistant", text = new string('가', 200) });
        ClaudeFile(Work, id, DateTime.Now,
            new object[] { User(Work, "처음 질문") }.Concat(filler).Append(new { type = "ai-title", aiTitle = "나중에 붙은 제목" }).ToArray());

        Assert.Equal("나중에 붙은 제목", Assert.Single(PastConversations.Claude(ClaudeProjects, Work)).Title);
    }

    [Fact]
    public void Claude_adapter_lists_and_resumes_the_chosen_conversation()
    {
        var id = ClaudeFile(Work, Guid.NewGuid().ToString(), DateTime.Now, User(Work, "이어 갈 대화"));
        var claude = new ClaudeAdapter(@"C:\tools\claude.exe", ClaudeProjects, EmptyEnv);
        var router = new AgentRouter([claude]);
        Assert.Equal(["claude"], router.ResumableKinds);
        Assert.Equal(id, Assert.Single(router.ListConversations("claude", Work)).Id);

        using var manager = new SessionManager(new SessionStore(Path.Combine(Dir, "s.json")), router);
        var session = manager.Create(Work, "이어 갈 대화", "claude", id);
        Assert.Equal(id, session.Record.AgentSessionId);
        Assert.Equal(["--resume", id, "--name", "이어 갈 대화"], claude.BuildArguments(session.Record));
    }

    // ---- Codex ----

    private string CodexHome => Path.Combine(Dir, "codex");

    private string CodexSessions => Path.Combine(CodexHome, "sessions");

    private string Rollout(string cwd, DateTime modified, string originator = "codex_cli_rs", params object[] items)
    {
        var id = Guid.NewGuid().ToString();
        var day = Path.Combine(CodexSessions, "2026", "12", "20");
        Directory.CreateDirectory(day);
        var file = Path.Combine(day, $"rollout-2026-12-20T10-00-00-{id}.jsonl");
        var meta = new { type = "session_meta", payload = new { id, timestamp = "2026-12-20T01:00:00Z", cwd, originator } };
        File.WriteAllLines(file, new object[] { meta }.Concat(items).Select(l => JsonSerializer.Serialize(l)));
        File.SetLastWriteTime(file, modified);
        return id;
    }

    private static object CodexUser(string text) =>
        new { type = "response_item", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text } } } };

    [Fact]
    public void Codex_lists_this_folder_with_index_names_or_the_first_real_question()
    {
        var now = DateTime.Now;
        var named = Rollout(Work, now.AddMinutes(-5), items: CodexUser("무시됨"));
        var asked = Rollout(@"\\?\" + Work, now, items: [CodexUser("# AGENTS.md instructions\n…"), CodexUser("<environment_context>"), CodexUser("빌드 오류 봐 주세요")]);
        Rollout(Work, now, originator: "codex_exec");
        Rollout(Path.Combine(Dir, "elsewhere"), now, items: CodexUser("다른 폴더"));
        File.WriteAllLines(Path.Combine(CodexHome, "session_index.jsonl"),
        [
            JsonSerializer.Serialize(new { id = named, thread_name = "옛 이름" }),
            "{broken",
            JsonSerializer.Serialize(new { id = named, thread_name = "새 이름" }),
        ]);

        var codex = new CodexAdapter(@"C:\tools\codex.exe", CodexSessions, EmptyEnv);
        var list = codex.ListConversations(Work);

        Assert.Equal([asked, named], list.Select(c => c.Id));
        Assert.Equal("빌드 오류 봐 주세요", list[0].Title);
        Assert.Equal("새 이름", list[1].Title);
    }

    [Fact]
    public void Codex_session_created_from_a_past_conversation_resumes_it_without_binding()
    {
        var id = Rollout(Work, DateTime.Now, items: CodexUser("이어 갈 것"));
        var codex = new CodexAdapter(@"C:\tools\codex.exe", CodexSessions, EmptyEnv);
        using var manager = new SessionManager(new SessionStore(Path.Combine(Dir, "s.json")), new AgentRouter([codex]));
        var session = manager.Create(Work, null, "codex", id);

        Assert.False(codex.NeedsBinding(session.Record));
        Assert.True(codex.HasConversation(session.Record));
        Assert.Equal(["resume", id], CodexAdapter.BuildArguments(session.Record, resumes: true));
    }

    // ---- agy ----

    private string AgyDir => Path.Combine(Dir, "agy");

    private string AgyConversation(string folder, DateTime modified)
    {
        Directory.CreateDirectory(AgyDir);
        var id = Guid.NewGuid().ToString();
        var db = Path.Combine(AgyDir, id + ".db");
        File.WriteAllBytes(db, Encoding.ASCII.GetBytes("SQLite format 3\0\u0012\u00c2" + new Uri(folder).AbsoluteUri + "\u0012$" + id));
        File.SetLastWriteTime(db, modified);
        return id;
    }

    [Fact]
    public void Parses_the_agy_conversation_table()
    {
        const string output = """
            Saved conversations: 3 (total 2.0 MB)

            ID                                    SIZE      MODIFIED          STATUS  TITLE
            084771e2-091e-4e4b-80e9-a2f749318a5a  480.0 KB  2026-11-27 00:27  idle    한 단어로만 답하라: 안녕
            0fc256e4-aacc-4611-982f-87c9cc01d0eb  992.0 KB  2026-11-27 00:32  running # 제안서 문구 다듬기 요청
            812694a5-0f45-4758-8c60-2e9ec348fd52  12 B      2026-11-27 20:46  idle

            Showing 3 of 3 conversations (use --limit 0 to show all).
            """;
        var titles = PastConversations.ParseAgyList(output.Replace("\n", "\r\n"));
        Assert.Equal(3, titles.Count);
        Assert.Equal("한 단어로만 답하라: 안녕", titles["084771e2-091e-4e4b-80e9-a2f749318a5a"]);
        Assert.Equal("# 제안서 문구 다듬기 요청", titles["0fc256e4-aacc-4611-982f-87c9cc01d0eb"]);
        Assert.Equal("", titles["812694a5-0f45-4758-8c60-2e9ec348fd52"]);
        Assert.Equal("제안서 문구 다듬기 요청", PastConversations.Shorten(titles["0fc256e4-aacc-4611-982f-87c9cc01d0eb"]));
    }

    [Fact]
    public void Agy_lists_conversations_whose_workspace_is_this_folder()
    {
        var now = DateTime.Now;
        var old = AgyConversation(Work, now.AddDays(-1));
        var recent = AgyConversation(Work, now);
        AgyConversation(Path.Combine(Dir, "elsewhere"), now);

        var list = PastConversations.Agy(AgyDir, Work, new Dictionary<string, string> { [old] = "예전 대화" });

        Assert.Equal([recent, old], list.Select(c => c.Id));
        Assert.Equal("", list[0].Title);
        Assert.Equal("예전 대화", list[1].Title);
    }

    [Fact]
    public void Agy_titles_from_a_missing_executable_are_empty_not_an_error()
    {
        Assert.Empty(PastConversations.AgyTitles(Path.Combine(Dir, "no-agy.exe"), TimeSpan.FromSeconds(2)));
    }

    // ---- 공통 ----

    [Fact]
    public void Long_titles_are_flattened_and_cut()
    {
        var title = PastConversations.Shorten("첫 줄\n\n" + new string('가', 200));
        Assert.StartsWith("첫 줄 가", title);
        Assert.EndsWith("…", title);
        Assert.Equal(81, title.Length);
    }

    [Fact]
    public void Search_needs_every_word_in_title_or_id()
    {
        Assert.True(ResumeDialog.Matches("주문 API 시험", "abc", "api 시험"));
        Assert.True(ResumeDialog.Matches("주문 API 시험", "084771e2-…", "0847"));
        Assert.False(ResumeDialog.Matches("주문 API 시험", "abc", "api 배포"));
        Assert.True(ResumeDialog.Matches("아무거나", "abc", "  "));
    }

    [Fact]
    public void Gemini_does_not_offer_past_conversations()
    {
        var router = new AgentRouter([new GeminiAdapter(@"C:\tools\gemini.exe")]);
        Assert.Empty(router.ResumableKinds);
        Assert.Empty(router.ListConversations("gemini", Work));
    }
}
