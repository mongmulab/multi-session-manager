using System.Text;
using MultiSessionManager.Agents;
using MultiSessionManager.Sessions;

namespace MultiSessionManager.Tests;

public sealed class AgyAdapterTests : TempDirTest
{
    private string Conversations => Path.Combine(Dir, "conversations");

    private static string Uri(string folder) => new System.Uri(folder).AbsoluteUri;

    // 실제 파일처럼 SQLite 머리와 protobuf 조각 사이에 URI 가 박혀 있게 만든다.
    private string Conversation(string id, string folder, DateTime? created = null, bool inWal = false)
    {
        Directory.CreateDirectory(Conversations);
        var db = Path.Combine(Conversations, id + ".db");
        var payload = Encoding.ASCII.GetBytes("SQLite format 3\0\u0012\u00c2" + Uri(folder) + "\u0012$" + id + "\u001a\u0013default-cli-project");
        File.WriteAllBytes(db, inWal ? Encoding.ASCII.GetBytes("SQLite format 3\0") : payload);
        if (inWal) File.WriteAllBytes(db + "-wal", payload);
        if (created is { } c) File.SetCreationTimeUtc(db, c);
        return id;
    }

    [Fact]
    public void Reads_the_workspace_including_percent_encoded_korean()
    {
        var folder = Path.Combine(Dir, "AI 사업화", "제안서");
        var id = Conversation(Guid.NewGuid().ToString(), folder);
        Assert.Contains(AgyConversationLocator.Workspaces(Path.Combine(Conversations, id + ".db")), p => CodexSessionLocator.SamePath(p, folder));
        Assert.Contains("%EC%82%AC", Uri(folder));
    }

    [Fact]
    public void Binds_the_new_conversation_from_the_same_folder()
    {
        var work = Path.Combine(Dir, "work");
        var since = DateTimeOffset.UtcNow;
        Conversation(Guid.NewGuid().ToString(), work, created: since.UtcDateTime.AddHours(-2));   // 띄우기 전
        Conversation(Guid.NewGuid().ToString(), Path.Combine(Dir, "other"));                       // 다른 폴더
        var taken = Conversation(Guid.NewGuid().ToString(), work, created: since.UtcDateTime.AddSeconds(1));
        var mine = Conversation(Guid.NewGuid().ToString(), work, created: since.UtcDateTime.AddSeconds(2), inWal: true);
        File.WriteAllText(Path.Combine(Conversations, "not-a-guid.db"), Uri(work));

        var agy = new AgyAdapter(@"C:\tools\agy.exe", Conversations, () => new Dictionary<string, string>());
        var record = new SessionRecord { Agent = "agy", WorkingDirectory = work };
        agy.Initialize(record);
        Assert.True(agy.NeedsBinding(record));
        Assert.False(agy.Bind(record, new HashSet<string>()), "띄운 시각이 없으면 묶지 않는다");

        record.LastStartedAt = since;
        Assert.True(agy.Bind(record, new HashSet<string> { taken }));
        Assert.Equal(mine, record.AgentSessionId);
        Assert.False(agy.NeedsBinding(record));
        Assert.True(agy.HasConversation(record));
    }

    [Fact]
    public void Arguments_start_fresh_then_resume_and_reset_when_the_file_is_gone()
    {
        var agy = new AgyAdapter(@"C:\tools\agy.exe", Conversations, () => new Dictionary<string, string>());
        var record = new SessionRecord { Agent = "agy", WorkingDirectory = Dir };
        agy.Initialize(record);
        Assert.Empty(agy.Prepare(record, 80, 24).StartInfo.Arguments);

        var id = Conversation(Guid.NewGuid().ToString(), Dir);
        record.AgentSessionId = id;
        var launch = agy.Prepare(record, 80, 24);
        Assert.True(launch.Resumes);
        Assert.Equal(["--conversation", id], launch.StartInfo.Arguments);

        File.Delete(Path.Combine(Conversations, id + ".db"));
        Assert.False(agy.Prepare(record, 80, 24).Resumes);
        Assert.True(agy.NeedsBinding(record), "기록이 지워졌으면 다시 묶을 수 있게 비운다");
    }

    [Fact]
    public void Ignores_odd_ids_and_missing_folders()
    {
        Assert.Null(AgyConversationLocator.Find(Conversations, "../x"));
        Assert.Null(AgyConversationLocator.FindNew(Path.Combine(Dir, "none"), Dir, DateTimeOffset.UtcNow, new HashSet<string>()));
        Assert.Empty(AgyConversationLocator.PathsIn([]));
        Assert.Empty(AgyConversationLocator.PathsIn(Encoding.ASCII.GetBytes("file:///%%%bad")));
    }

    [Fact]
    public void Settings_and_names_know_agy()
    {
        var settings = new AppSettings();
        settings.SetPath("agy", @"D:\x\agy.exe");
        Assert.Equal(@"D:\x\agy.exe", settings.PathFor("agy"));
        Assert.Equal("agy", AgentRouter.ShortName("agy"));
        Assert.Equal("Antigravity CLI (agy)", AgentRouter.DisplayName("agy"));
        Assert.Contains(CliProbe.All, k => k.Kind == "agy");
    }
}
