using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MultiSessionManager.Vault;

/// <summary>
/// vault 를 Claude Code · Codex 에 붙이는 MCP 서버(표준 입출력, 줄마다 JSON-RPC 하나).
/// 앱 실행 파일을 <c>--vault-mcp</c> 로 띄우면 창 없이 이것만 돈다. 읽기 전용 모드에서는 쓰기 도구를 아예 내놓지 않는다.
/// </summary>
public sealed class VaultMcpServer
{
    public const string ServerName = "vault";
    private static readonly string[] KnownProtocols = ["2025-06-18", "2025-03-26", "2024-11-05"];

    private readonly VaultStore _store;

    public VaultMcpServer(VaultStore store) => _store = store;

    /// <summary>입력이 끝날 때까지 요청을 읽고 답한다.</summary>
    public void Run(TextReader input, TextWriter output)
    {
        while (input.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var reply = Handle(line);
            if (reply is null) continue;
            output.Write(reply.ToJsonString());
            output.Write('\n');
            output.Flush();
        }
    }

    /// <summary>요청 한 줄을 처리한다. 알림(id 없음)이면 null.</summary>
    public JsonObject? Handle(string line)
    {
        JsonNode? id = null;
        try
        {
            var request = JsonNode.Parse(line) as JsonObject ?? throw new JsonException("not an object");
            id = request["id"]?.DeepClone();
            var method = request["method"]?.GetValue<string>() ?? "";
            var parameters = request["params"] as JsonObject;
            if (id is null) return null; // notifications/initialized 등

            JsonNode result = method switch
            {
                "initialize" => Initialize(parameters),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = Tools() },
                "tools/call" => Call(parameters),
                _ => throw new MethodNotFound(method),
            };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (MethodNotFound ex)
        {
            return Error(id, -32601, "Method not found: " + ex.Message);
        }
        catch (JsonException)
        {
            return Error(id, -32700, "Parse error");
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return Error(id, -32602, "Invalid params");
        }
    }

    private sealed class MethodNotFound(string method) : Exception(method);

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private JsonObject Initialize(JsonObject? parameters)
    {
        var asked = parameters?["protocolVersion"]?.GetValue<string>();
        var version = asked is not null && KnownProtocols.Contains(asked) ? asked : KnownProtocols[0];
        var o = _store.Options;
        var rules = o.Mode switch
        {
            VaultMode.ReadOnly => "The vault is READ-ONLY: you can search, list and read notes but not change them.",
            VaultMode.Inbox => $"You may only create or edit notes under '{o.InboxFolder}/'. Everything else is read-only.",
            _ => "You may create and edit .md/.txt notes anywhere except .obsidian, .git and .trash. Prefer small, targeted edits.",
        };
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "msm-vault", ["version"] = typeof(VaultMcpServer).Assembly.GetName().Version?.ToString(3) ?? "0" },
            ["instructions"] = $"Obsidian vault of the user, connected by AI CLI Multi-Session Manager. {rules} Paths are relative to the vault root and use '/'.",
        };
    }

    private JsonArray Tools()
    {
        var tools = new JsonArray
        {
            Tool("search", "Find notes in the user's Obsidian vault by words in the file name or content. Returns paths with a matching line.",
                new JsonObject
                {
                    ["query"] = Prop("string", "Words to look for. All words must appear."),
                    ["limit"] = Prop("integer", "Maximum results (1-100, default 20)."),
                }, ["query"], readOnly: true),
            Tool("read", "Read a note from the vault.",
                new JsonObject { ["path"] = Prop("string", "Path relative to the vault root, e.g. 'Projects/plan.md'.") }, ["path"], readOnly: true),
            Tool("list", "List folders and files in a vault folder (not recursive).",
                new JsonObject { ["folder"] = Prop("string", "Folder relative to the vault root. Empty for the root.") }, [], readOnly: true),
        };
        var o = _store.Options;
        if (o.CanWrite)
        {
            var where = o.Mode == VaultMode.Inbox ? $" Only paths under '{o.InboxFolder}/' are allowed." : "";
            var mode = Prop("string", "create (fails if the note exists), append, or overwrite.");
            mode["enum"] = new JsonArray("create", "append", "overwrite");
            tools.Add(Tool("write", $"Create or change a .md/.txt note in the vault.{where} Overwritten notes are backed up first.",
                new JsonObject
                {
                    ["path"] = Prop("string", "Path relative to the vault root, ending in .md or .txt."),
                    ["content"] = Prop("string", "Markdown text."),
                    ["mode"] = mode,
                }, ["path", "content"], readOnly: false));
        }
        return tools;
    }

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static JsonObject Tool(string name, string description, JsonObject properties, string[] required, bool readOnly) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["destructiveHint"] = !readOnly && name == "write" },
    };

    private JsonObject Call(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? "";
        var args = parameters?["arguments"] as JsonObject ?? new JsonObject();
        string Str(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        try
        {
            var text = name switch
            {
                "search" => FormatHits(_store.Search(Str("query"), args["limit"] is JsonValue l && l.TryGetValue<int>(out var n) ? n : 20)),
                "read" => _store.Read(Str("path")),
                "list" => string.Join("\n", _store.List(Str("folder"))) is { Length: > 0 } listed ? listed : "(empty folder)",
                "write" => _store.Write(Str("path"), Str("content"), VaultStore.ParseKind(Str("mode"))),
                _ => throw new VaultException($"Unknown tool: {name}"),
            };
            return Text(text, isError: false);
        }
        catch (VaultException ex)
        {
            return Text(ex.Message, isError: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Text("File error: " + ex.Message, isError: true);
        }
    }

    private static string FormatHits(IReadOnlyList<VaultStore.Hit> hits) =>
        hits.Count == 0 ? "No matching notes." : string.Join("\n", hits.Select(h => $"{h.Path}: {h.Snippet}"));

    private static JsonObject Text(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    /// <summary>vault 없이 뜬 서버. initialize 에는 답하고 도구는 내놓지 않는다.</summary>
    internal static void RunIdle(TextReader input, TextWriter output)
    {
        while (input.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? id = null;
            JsonNode result;
            try
            {
                var request = JsonNode.Parse(line) as JsonObject;
                id = request?["id"]?.DeepClone();
                if (id is null) continue;
                result = request!["method"]?.GetValue<string>() switch
                {
                    "initialize" => new JsonObject
                    {
                        ["protocolVersion"] = request["params"]?["protocolVersion"]?.GetValue<string>() is { } v && KnownProtocols.Contains(v) ? v : KnownProtocols[0],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "msm-vault", ["version"] = "0" },
                    },
                    "tools/list" => new JsonObject { ["tools"] = new JsonArray() },
                    _ => new JsonObject(),
                };
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                continue;
            }
            output.Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString());
            output.Write('\n');
            output.Flush();
        }
    }

    /// <summary><c>MultiSessionManager.exe --vault-mcp …</c> 로 띄웠을 때. 표준 입출력은 CLI 가 연결해 둔 파이프다.</summary>
    public static int Main(IReadOnlyList<string> args)
    {
        var fromEnv = args.Count > 0 && args[0] == VaultOptions.EnvFlag;
        var options = fromEnv ? VaultOptions.FromEnvironment(Environment.GetEnvironmentVariable(VaultOptions.EnvVariable)) : VaultOptions.Parse(args);
        var utf8 = new UTF8Encoding(false);
        if (options is null && fromEnv)
        {
            // 앱 밖에서 띄운 agy 이거나 이 세션에 vault 를 끈 경우. 오류로 끝내면 agy 가 대화마다 서버 실패를 알리니,
            // 도구 없는 서버로 조용히 답한다.
            using var idleIn = new StreamReader(Console.OpenStandardInput(), utf8);
            using var idleOut = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false, NewLine = "\n" };
            RunIdle(idleIn, idleOut);
            return 0;
        }
        if (options is null)
        {
            Console.Error.WriteLine("usage: MultiSessionManager.exe --vault-mcp --vault <folder> --mode readonly|inbox|readwrite [--inbox <folder>] [--no-snapshot]");
            return 2;
        }
        VaultStore store;
        try
        {
            store = new VaultStore(options);
        }
        catch (VaultException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false, NewLine = "\n" };
        new VaultMcpServer(store).Run(input, output);
        return 0;
    }
}
