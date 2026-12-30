using System.Text;
using System.Text.Json.Nodes;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Messaging;

public enum SlackCommandKind { Help, List, Show, Send, Approve, Deny, Pick, Stop, Board, BoardDone, BoardRetry, Unknown }

/// <summary>Argument 는 세션(번호 · 이름), Text 는 보내기의 글 · 선택의 번호.</summary>
public sealed record SlackCommand(SlackCommandKind Kind, string Argument, string Text = "")
{
    /// <summary>작업판 일을 바꾸는 명령(끝남으로 · 다시 맡기기). 입력 명령과 같은 설정 · 횟수 제한을 거친다.</summary>
    public bool IsBoardAction => Kind is SlackCommandKind.BoardDone or SlackCommandKind.BoardRetry;

    /// <summary>입력 명령(세션에 글 · 키를 넣는 것)인지.</summary>
    public bool IsInput => Kind is SlackCommandKind.Send or SlackCommandKind.Approve or SlackCommandKind.Deny
        or SlackCommandKind.Pick or SlackCommandKind.Stop;

    /// <summary>
    /// "목록" · "보기 2" · "도움" 과 입력 명령 "보내기 2 글" · "승인 [2]" · "거절 [2]" · "선택 [2] 1" · "중지 2" 를 알아듣는다.
    /// 글은 Slack 이 바꿔 보낸 꼴(&amp;lt; · &lt;링크&gt;)을 먼저 되돌린 것이어야 한다(<see cref="SlackText.Plain"/>).
    /// </summary>
    public static SlackCommand Parse(string text)
    {
        var t = text.Trim();
        var (head, rest) = Split(t);
        head = head.ToLowerInvariant();
        switch (head)
        {
            case "도움" or "도움말" or "help" or "?" or "":
                return new(SlackCommandKind.Help, "");
            case "목록" or "list" or "ls" or "상태" or "status":
                return new(SlackCommandKind.List, "");
            case "작업판" or "board" or "tasks":
            {
                // "작업판" · "작업판 끝남 t-1a2b" · "작업판 다시 t-1a2b"
                var (sub, id) = Split(rest);
                return sub.ToLowerInvariant() switch
                {
                    "끝남" or "끝남으로" or "확인" or "done" => new(SlackCommandKind.BoardDone, id.Trim()),
                    "다시" or "다시맡기기" or "retry" => new(SlackCommandKind.BoardRetry, id.Trim()),
                    _ => new(SlackCommandKind.Board, ""),
                };
            }
            case "보기" or "show" or "view" or "화면":
                return new(SlackCommandKind.Show, rest);
            case "보내기" or "입력" or "send":
            {
                // 세션 다음은 글 그대로(줄바꿈 포함). 세션 이름은 한 낱말이어야 한다.
                var (target, body) = Split(rest);
                return new(SlackCommandKind.Send, target, body);
            }
            case "승인" or "허용" or "yes" or "y" or "approve":
                return new(SlackCommandKind.Approve, rest);
            case "거절" or "no" or "n" or "deny":
                return new(SlackCommandKind.Deny, rest);
            case "중지" or "멈춤" or "stop" or "esc":
                return new(SlackCommandKind.Stop, rest);
            case "선택" or "pick" or "choose":
            {
                // "선택 1" (기다리는 세션이 하나일 때) · "선택 2 1" (2번 세션에서 1번)
                var (a, b) = Split(rest);
                return b.Length == 0 ? new(SlackCommandKind.Pick, "", a) : new(SlackCommandKind.Pick, a, b.Trim());
            }
            default:
                return new(SlackCommandKind.Unknown, t);
        }
    }

    private static (string Head, string Tail) Split(string t)
    {
        var space = t.IndexOfAny([' ', '\t', '\n']);
        return space < 0 ? (t, "") : (t[..space], t[(space + 1)..].TrimStart(' ', '\t').TrimEnd());
    }
}

/// <summary>Slack 이 보낸 글을 사람이 친 글로 되돌리고, 세션에 넣을 수 있게 다듬는다.</summary>
public static partial class SlackText
{
    [System.Text.RegularExpressions.GeneratedRegex("<([^<>|]*)(?:\\|([^<>]*))?>")]
    private static partial System.Text.RegularExpressions.Regex Angle();

    /// <summary>
    /// Slack 은 &amp; &lt; &gt; 를 바꾸고, 링크 · 멘션을 &lt;…&gt; 로 감싸 보낸다. 사람이 친 꼴로 되돌린다.
    /// &lt;http://a.com|a.com&gt; → a.com, &lt;https://x&gt; → https://x, &lt;@U1&gt; → @U1, &lt;#C1|일반&gt; → #일반, &lt;!here&gt; → @here.
    /// </summary>
    public static string Plain(string text)
    {
        var s = Angle().Replace(text, m =>
        {
            var target = m.Groups[1].Value;
            var label = m.Groups[2].Success ? m.Groups[2].Value : null;
            if (target.StartsWith('#')) return "#" + (label ?? target[1..]);
            if (target.StartsWith('@')) return label is null ? target : "@" + label;
            if (target.StartsWith('!')) return "@" + (label ?? target[1..].Split('^')[0]);
            return label ?? target;
        });
        return s.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
    }

    /// <summary>
    /// 세션에 넣을 글: 제어 문자(Esc 포함)는 빼고 줄바꿈 · 탭만 남긴다. 붙여넣기 끝 표시(Esc[201~)로
    /// 빠져나와 키를 치게 하는 일을 막는다. 비면 null.
    /// </summary>
    public static string? ForInput(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n").Replace('\r', '\n'))
            if (c is '\n' or '\t' || (c >= ' ' && c != '\u007f' && !(c >= '\u0080' && c <= '\u009f'))) sb.Append(c);
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }
}

/// <summary>Slack 으로 보여 줄 세션 하나. 번호는 목록 순서(1부터).</summary>
public sealed record SlackSessionView(int Number, string Id, string Title, string Status, string Agent, string Folder, bool Waiting = false,
    AgentActivity Activity = AgentActivity.Unknown, bool Running = true);

/// <summary>Slack 에 보낼 한 통: 글(알림 · 미리보기용)과, 있으면 대화에 보일 Block Kit 블록.</summary>
public sealed record SlackPost(string Text, JsonArray? Blocks = null)
{
    public static implicit operator SlackPost(string text) => new(text);
}

/// <summary>
/// Slack 메시지 모양(Block Kit). 상태는 색 동그라미로, 화면은 코드 블록으로, 안내는 아래 작은 글씨로.
/// 글만 보는 곳(휴대폰 알림)에는 <see cref="SlackPost.Text"/> 가 보인다.
/// </summary>
public static class SlackBlocks
{
    /// <summary>Slack 섹션 글 상한 3,000자. 코드 블록 따옴표까지 넣어 이 안에 맞춘다.</summary>
    private const int SectionMax = 2900;

    public static string Dot(SlackSessionView s) => !s.Running ? ":white_circle:" : s.Activity switch
    {
        AgentActivity.NeedsInput => ":large_orange_circle:",
        AgentActivity.Working => ":large_blue_circle:",
        AgentActivity.Failed => ":red_circle:",
        AgentActivity.Waiting => ":large_green_circle:",
        _ => ":white_circle:",
    };

    public static string NoticeIcon(AgentActivity notice) => notice switch
    {
        AgentActivity.NeedsInput => ":raising_hand:",
        AgentActivity.Failed => ":x:",
        _ => ":white_check_mark:",
    };

    public static JsonObject Section(string mrkdwn) =>
        new() { ["type"] = "section", ["text"] = new JsonObject { ["type"] = "mrkdwn", ["text"] = mrkdwn } };

    public static JsonObject Context(string mrkdwn) =>
        new() { ["type"] = "context", ["elements"] = new JsonArray(new JsonObject { ["type"] = "mrkdwn", ["text"] = mrkdwn }) };

    public static JsonObject Header(string plain) =>
        new() { ["type"] = "header", ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = plain.Length > 140 ? plain[..140] : plain, ["emoji"] = true } };

    public static JsonObject Divider() => new() { ["type"] = "divider" };

    /// <summary>화면 코드 블록 섹션. 화면이 없으면 null.</summary>
    public static JsonObject? Code(string? screen, int lines)
    {
        var block = SlackReplies.Screen(screen, lines).TrimStart('\n');
        if (block.Length == 0) return null;
        if (block.Length > SectionMax)
        {
            // "```\n" + 내용 + "\n```" 에서 내용 앞을 자른다.
            var inner = block[4..^4];
            block = "```\n…" + inner[^(SectionMax - 12)..] + "\n```";
        }
        return Section(block);
    }

    private static string Meta(SlackSessionView s) =>
        $"{SlackReplies.Escape(s.Agent)} · `{SlackReplies.Escape(s.Folder)}` · {s.Number}번";

    private static JsonArray Build(params JsonObject?[] blocks)
    {
        var array = new JsonArray();
        foreach (var b in blocks) if (b is not null) array.Add(b);
        return array;
    }

    /// <param name="buttons">확인 알림에 [승인] [2번 고르기] [거절] 버튼을 붙인다. 버튼 값은 세션 Id 로 짚는 명령이라 번호가 바뀌어도 맞는 세션에 간다.</param>
    public static JsonArray Notice(SlackSessionView s, AgentActivity notice, string body, string? screen, int lines, bool answerHint,
        bool buttons = false) => Build(
        Section($"{NoticeIcon(notice)} *{SlackReplies.Escape(s.Title)}* — {SlackReplies.Escape(body)}"),
        Context(Meta(s)),
        Code(screen, lines),
        answerHint && buttons
            ? Actions(Button("msm_approve", Loc.T("slack.btn.approve"), $"승인 id:{s.Id}", "primary"),
                Button("msm_pick2", Loc.T("slack.btn.pick2"), $"선택 id:{s.Id} 2"),
                Button("msm_deny", Loc.T("slack.btn.deny"), $"거절 id:{s.Id}", "danger"))
            : null,
        Context(answerHint ? Loc.F("slack.noticeAnswer", s.Number) : Loc.F("slack.noticeTail", s.Number)));

    public static JsonObject Button(string actionId, string label, string value, string? style = null)
    {
        var b = new JsonObject
        {
            ["type"] = "button", ["action_id"] = actionId, ["value"] = value,
            ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = label, ["emoji"] = true },
        };
        if (style is not null) b["style"] = style;
        return b;
    }

    public static JsonObject Actions(params JsonObject[] buttons) =>
        new() { ["type"] = "actions", ["elements"] = new JsonArray([.. buttons]) };

    /// <summary>눌린 메시지: 버튼 줄을 빼고 누른 것을 한 줄 남긴다.</summary>
    public static JsonArray Pressed(JsonArray? original, string label)
    {
        var blocks = new JsonArray();
        foreach (var b in original ?? [])
            if (b is JsonObject o && (string?)o["type"] != "actions") blocks.Add(o.DeepClone());
        blocks.Add(Context(Loc.F("slack.pressed", SlackReplies.Escape(label))));
        return blocks;
    }

    public static JsonArray List(IReadOnlyList<SlackSessionView> sessions)
    {
        if (sessions.Count == 0) return Build(Section(Loc.T("slack.noSessions")));
        var lines = sessions.Select(s =>
            $"{Dot(s)} *{s.Number}. {SlackReplies.Escape(s.Title)}*  {SlackReplies.Escape(s.Status)}\n" +
            $"      {SlackReplies.Escape(s.Agent)} · `{SlackReplies.Escape(s.Folder)}`");
        var blocks = new List<JsonObject?> { Header(Loc.F("slack.listHead", sessions.Count)) };
        // 섹션 하나에 3,000자까지라 세션이 많으면 나눈다.
        var chunk = new StringBuilder();
        foreach (var line in lines)
        {
            if (chunk.Length + line.Length + 2 > SectionMax) { blocks.Add(Section(chunk.ToString())); chunk.Clear(); }
            if (chunk.Length > 0) chunk.Append("\n\n");
            chunk.Append(line);
        }
        if (chunk.Length > 0) blocks.Add(Section(chunk.ToString()));
        blocks.Add(Context(Loc.T("slack.listTail")));
        return Build([.. blocks]);
    }

    public static JsonArray Show(SlackSessionView s, string? screen, int lines) => Build(
        Section($"{Dot(s)} *{SlackReplies.Escape(s.Title)}*  {SlackReplies.Escape(s.Status)}"),
        Context(Meta(s)),
        Code(screen, lines) ?? Context(Loc.T("slack.noScreen")));

    public static JsonArray Done(SlackSessionView s, string what, string? screen, int lines) => Build(
        Section($":arrow_right: *{SlackReplies.Escape(s.Title)}* — {SlackReplies.Escape(what)}"),
        Code(screen, lines));

    /// <param name="nonce">버튼이 이 되물음에만 듣게 하는 표. null 이면 버튼을 붙이지 않는다.</param>
    public static JsonArray Propose(SlackSessionView s, string text, string? nonce = null) => Build(
        Section(Loc.F("slack.proposeSend", SlackReplies.Escape(s.Title), s.Number)),
        Section(SlackReplies.Quote(text)),
        nonce is null ? null : Actions(Button("msm_confirm", Loc.T("slack.btn.send"), "confirm:" + nonce, "primary"),
            Button("msm_cancel", Loc.T("slack.btn.cancel"), "cancel:" + nonce)),
        Context(Loc.F("slack.proposeHint", s.Number)));

    public static JsonArray Help(bool input) => Build(
        Header(Loc.T("slack.helpTitle")),
        Section(Loc.T("slack.helpBody")),
        input ? Section(Loc.T("slack.helpInput")) : Context(Loc.T("slack.helpNoInput")));
}

/// <summary>Slack 메시지 글을 만든다. 창 · 네트워크와 떼어 시험한다.</summary>
public static class SlackReplies
{
    /// <summary>Slack 메시지 한 통에 넣을 화면 글자 수 상한(코드 블록 포함 4,000자 아래로).</summary>
    public const int MaxScreenChars = 3000;

    /// <summary>명령을 받아들일지: 정해 둔 한 사람이 봇과의 1:1 대화(im)에서 보낸 것만.</summary>
    public static bool Accept(SlackMessage message, string? userId) =>
        !string.IsNullOrEmpty(userId) && message.User == userId && message.ChannelType == "im";

    /// <summary>Slack 이 특수하게 읽는 &amp; &lt; &gt; 를 바꾼다.</summary>
    public static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static string Help(bool input = false) => Loc.T("slack.help") + "\n" + Loc.T(input ? "slack.helpInput" : "slack.helpNoInput");

    public static string List(IReadOnlyList<SlackSessionView> sessions)
    {
        if (sessions.Count == 0) return Loc.T("slack.noSessions");
        var sb = new StringBuilder(Loc.F("slack.listHead", sessions.Count));
        foreach (var s in sessions)
            sb.Append('\n').Append($"{s.Number}. *{Escape(s.Title)}* · {Escape(s.Status)} · {Escape(s.Agent)} · `{Escape(s.Folder)}`");
        sb.Append('\n').Append(Loc.T("slack.listTail"));
        return sb.ToString();
    }

    /// <summary>번호나 이름(앞부분, 대소문자 무시)으로 세션을 찾는다. 이름이 여럿에 맞으면 null.</summary>
    /// <summary>
    /// 승인 · 거절 · 선택의 대상. 세션을 적었으면 그 세션, 비었으면 확인을 기다리는 세션이 딱 하나일 때 그것.
    /// </summary>
    public static SlackSessionView? FindForAnswer(IReadOnlyList<SlackSessionView> sessions, string argument)
    {
        if (argument.Trim().Length > 0) return Find(sessions, argument);
        var waiting = sessions.Where(s => s.Waiting).ToList();
        return waiting.Count == 1 ? waiting[0] : null;
    }

    public static SlackSessionView? Find(IReadOnlyList<SlackSessionView> sessions, string argument)
    {
        var a = argument.Trim();
        if (a.Length == 0) return null;
        if (int.TryParse(a, out var n)) return sessions.FirstOrDefault(s => s.Number == n);
        // 버튼이 보내는 꼴. 알림 뒤에 세션 순서가 바뀌어도 그 세션을 짚는다.
        if (a.StartsWith("id:", StringComparison.Ordinal)) return sessions.FirstOrDefault(s => s.Id == a[3..]);
        var exact = sessions.Where(s => string.Equals(s.Title, a, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact[0];
        var prefix = sessions.Where(s => s.Title.StartsWith(a, StringComparison.OrdinalIgnoreCase)).ToList();
        return prefix.Count == 1 ? prefix[0] : null;
    }

    public static string Show(SlackSessionView s, string? screen, int lines) =>
        $"*{Escape(s.Title)}* · {Escape(s.Status)} · {Escape(s.Agent)}" + Screen(screen, lines);

    /// <param name="answerHint">확인을 기다리고 입력 명령이 켜져 있으면 승인 · 거절 · 선택 안내를 붙인다.</param>
    public static string Notice(SlackSessionView s, string body, string? screen, int lines, bool answerHint = false) =>
        $"*{Escape(s.Title)}* — {Escape(body)}" + Screen(screen, lines) + "\n"
        + (answerHint ? Loc.F("slack.noticeAnswer", s.Number) : Loc.F("slack.noticeTail", s.Number));

    /// <summary>입력 명령의 결과: 한 줄 안내 + 잠시 뒤 화면.</summary>
    public static string Done(SlackSessionView s, string what, string? screen, int lines) =>
        $"*{Escape(s.Title)}* — {Escape(what)}" + Screen(screen, lines);

    public static string Propose(SlackSessionView s, string text) =>
        Loc.F("slack.proposeSend", Escape(s.Title), s.Number) + "\n" + Quote(text) + "\n" + Loc.F("slack.proposeHint", s.Number);

    /// <summary>인용 블록(줄마다 &gt;). 길면 앞부분만.</summary>
    public static string Quote(string text)
    {
        var t = text.Length > 2000 ? text[..2000] + "…" : text;
        return string.Join("\n", Escape(t).Split('\n').Select(l => "&gt; " + l));
    }

    /// <summary>말을 어떤 명령으로 알아들었는지 보여 줄 꼴(`보기 3`). 다음부터 그대로 쓸 수 있게.</summary>
    public static string Echo(SlackCommand c)
    {
        var word = Loc.T(c.Kind switch
        {
            SlackCommandKind.Show => "slack.word.show",
            SlackCommandKind.List => "slack.word.list",
            SlackCommandKind.Help => "slack.word.help",
            SlackCommandKind.Approve => "slack.word.approve",
            SlackCommandKind.Deny => "slack.word.deny",
            SlackCommandKind.Stop => "slack.word.stop",
            _ => "slack.word.send",
        });
        return c.Argument.Length == 0 ? word : word + " " + c.Argument;
    }

    /// <summary>알아들은 명령을 답 끝에 작게 붙인다.</summary>
    public static SlackPost WithGuess(SlackPost post, string? guessed)
    {
        if (guessed is null) return post;
        var line = Loc.F("slack.guessed", Escape(guessed));
        JsonArray? blocks = null;
        if (post.Blocks is not null)
        {
            blocks = (JsonArray)post.Blocks.DeepClone();
            blocks.Add(SlackBlocks.Context(line));
        }
        return new SlackPost(post.Text + "\n" + line, blocks);
    }

    public static string NotFound(string argument) => Loc.F("slack.notFound", Escape(argument));

    public static string Unknown() => Loc.T("slack.unknown");

    /// <summary>화면 마지막 줄들을 코드 블록으로. 뒤쪽 빈 줄은 떼고, 비밀값은 가리고, 길면 앞을 자른다.</summary>
    public static string Screen(string? screen, int lines)
    {
        if (lines <= 0 || string.IsNullOrEmpty(screen)) return "";
        var all = new List<string>();
        // CLI 화면은 빈 줄로 채운 곳이 많다. 빈 줄이 이어지면 하나만 남겨 내용이 줄 수 안에 들게 한다.
        foreach (var line in screen.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()))
            if (line.Length > 0 || (all.Count > 0 && all[^1].Length > 0)) all.Add(line);
        while (all.Count > 0 && all[^1].Length == 0) all.RemoveAt(all.Count - 1);
        if (all.Count == 0) return "";
        var text = string.Join("\n", all.Skip(Math.Max(0, all.Count - lines)));
        text = Delegation.DelegatePolicy.MaskSecrets(text, Loc.T("slack.masked"));
        if (text.Length > MaxScreenChars) text = "…" + text[^MaxScreenChars..];
        // 코드 블록을 닫는 ``` 가 화면에 있으면 블록이 깨진다.
        text = text.Replace("```", "'''");
        return "\n```\n" + Escape(text) + "\n```";
    }
}
