using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;

namespace AIUsageNet;

record LimitWindow(double Used, DateTime? Reset, long Minutes);
record Quota(DateTime At, LimitWindow? Primary, LimitWindow? Secondary);

public static partial class UsageLoader
{
    internal static Quota? Latest { get; private set; }
    static LimitWindow? Window(JsonNode? node) =>
        node is JsonObject x && x["used_percent"] is JsonValue v && v.TryGetValue<double>(out var d)
        ? new(d, Timestamp(x["resets_at"]), L(x["window_minutes"])) : null;

    static string Folder(string? path) => Path.GetFileName((path ?? "").TrimEnd('/', '\\'));
    internal static Dictionary<string, string> Roots(string home, string codex, Preferences? prefs)
    {
        var vs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Code", "User", "globalStorage");
        var roots = new Dictionary<string, string>
        {
            ["Claude Code"] = Path.Combine(home, ".claude", "projects"),
            ["Codex CLI"] = Path.Combine(codex, "sessions"),
            ["Gemini CLI"] = Path.Combine(home, ".gemini", "tmp"),
            ["Antigravity"] = Path.Combine(home, ".gemini", "antigravity", "conversations"),
            ["GitHub Copilot"] = Path.Combine(home, ".copilot", "session-state"),
            ["OpenCode"] = Path.Combine(home, ".local", "share", "opencode"),
            ["Cline"] = Path.Combine(vs, "saoudrizwan.claude-dev", "tasks"),
            ["Roo Code"] = Path.Combine(vs, "rooveterinaryinc.roo-cline", "tasks"),
            ["Kilo Code"] = Path.Combine(vs, "kilocode.kilo-code", "tasks")
        };
        foreach (var name in new[] { "Cursor", "Windsurf", "Ollama", "LM Studio", "Aider" })
            roots[name] = Path.Combine(Preferences.Dir, "imports", name);
        if (prefs != null)
            foreach (var (name, path) in prefs.Folders)
                if (roots.ContainsKey(name) && !string.IsNullOrWhiteSpace(path)) roots[name] = path;
        return roots;
    }

    static readonly Dictionary<string, Dictionary<string, FileCache>> Extra = [];
    static readonly byte[][] CopilotMarkers = ["session.start"u8.ToArray(), "session.usage_record"u8.ToArray()];
    static void CollectExtras(Dictionary<string, string> roots, List<string> errors, List<UsageRecord> all)
    {
        foreach (var (name, root) in roots.Skip(4))
        {
            try
            {
                if (!Extra.TryGetValue(name, out var cache)) Extra[name] = cache = new(StringComparer.OrdinalIgnoreCase);
                var paths = name switch
                {
                    "GitHub Copilot" => Files(root, "events.jsonl"),
                    "Cline" or "Roo Code" or "Kilo Code" => Files(root, "ui_messages.json"),
                    "OpenCode" => Files(root, "opencode.db"),
                    _ => Files(root, "*").Where(p => Path.GetExtension(p).ToLowerInvariant() is ".json" or ".jsonl" or ".csv"
                        || name == "Aider" && p.EndsWith(".chat.history.md"))
                };
                var files = UpdateAll(cache, paths, errors, (path, fc) =>
                {
                    if (name == "GitHub Copilot")
                    {
                        UpdateJsonl(path, fc, CopilotMarkers, Copilot);
                        return;
                    }
                    string stamp = FileCache.StampOf(path) + (name == "OpenCode" ? FileCache.StampOf(path + "-wal") : "");
                    if (stamp == fc.Stamp) return;
                    var next = new FileCache { Session = Path.GetRelativePath(root, path), Project = Folder(Path.GetDirectoryName(path)) };
                    if (new FileInfo(path).DirectoryName == root) next.Project = "";
                    if (name == "OpenCode") OpenCode(path, next);
                    else if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) Csv(path, name, next);
                    else if (path.EndsWith(".md")) Aider(path, next);
                    else
                    {
                        bool task = Path.GetFileName(path) == "ui_messages.json";
                        if (task) { next.Session = new FileInfo(path).Directory!.Name; next.Project = ""; }
                        void Parse(string json)
                        {
                            void ReadItem(JsonObject item)
                            {
                                try { Import(item, name, next, task); }
                                catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
                                { next.Invalid++; }
                            }
                            var data = JsonNode.Parse(json);
                            if (data is JsonArray array)
                            {
                                foreach (var item in array.OfType<JsonObject>()) ReadItem(item);
                            }
                            else if (data is JsonObject o) ReadItem(o);
                        }
                        if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var line in File.ReadLines(path))
                                try { Parse(line); } catch (Exception) { next.Invalid++; }
                        }
                        else Parse(File.ReadAllText(path));
                    }
                    fc.Keyed.Clear();
                    foreach (var entry in next.Keyed) fc.Keyed.Add(entry.Key, entry.Value);
                    fc.Records.Clear();
                    fc.Records.AddRange(next.Records);
                    fc.Invalid = next.Invalid;
                    fc.Stamp = stamp;
                });
                foreach (var f in files) all.AddRange(f.Records);
                all.AddRange(files.SelectMany(f => f.Keyed).DistinctBy(k => k.Key).Select(k => k.Value));
            }
            catch (Exception e) { errors.Add($"{name}: {e.Message}"); }
        }
    }

    static void Copilot(FileCache fc, JsonObject o)
    {
        if (o["data"] is not JsonObject data) return;
        if (S(o["type"]) == "session.start")
        {
            fc.Session = S(data["sessionId"]) ?? fc.Session;
            fc.Project = Folder((data["context"] as JsonObject)?["cwd"]?.ToString());
        }
        if (S(o["type"]) != "session.usage_record" || data["usage"] is not JsonObject u) return;
        Add(fc, "GitHub Copilot", S(u["model"]), Timestamp(o["timestamp"]), L(u["inputTokens"]), L(u["outputTokens"]),
            L(u["cacheReadTokens"]), L(u["cacheWriteTokens"]), S((u["accounting"] as JsonObject)?["usageId"]));
    }

    static void OpenCode(string path, FileCache fc)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, session_id, data FROM message WHERE json_extract(data,'$.role')='assistant'";
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            if (JsonNode.Parse(rows.GetString(2)) is not JsonObject o || o["tokens"] is not JsonObject t) continue;
            fc.Session = rows.GetString(1);
            fc.Project = Folder(S(o["path"]?["cwd"]));
            Add(fc, "OpenCode", S(o["modelID"]), Timestamp(o["time"]?["created"]), L(t["input"]),
                L(t["output"]) + L(t["reasoning"]), L(t["cache"]?["read"]), L(t["cache"]?["write"]), rows.GetString(0));
        }
    }

    static void Import(JsonObject o, string name, FileCache fc, bool task)
    {
        var ts = Timestamp(o["timestamp"] ?? o["ts"] ?? o["created_at"] ?? o["created"]);
        if (task)
        {
            if (S(o["say"]) != "api_req_started" || S(o["text"]) is not string text) return;
            if (JsonNode.Parse(text) is not JsonObject req) return;
            Add(fc, name, S(req["model"]) ?? S(req["modelId"]), ts, L(req["tokensIn"]), L(req["tokensOut"]),
                L(req["cacheReads"]), L(req["cacheWrites"]));
            return;
        }
        var t = o["stats"] as JsonObject ?? o["usage"] as JsonObject ?? o;
        var cache = L(t["cache_read"] ?? t["prompt_tokens_details"]?["cached_tokens"]);
        var input = L(t["input_tokens"] ?? t["prompt_tokens"] ?? t["prompt_eval_count"] ?? t["input"]);
        if (t.ContainsKey("prompt_tokens")) input = Math.Max(0, input - cache);
        Add(fc, name, S(o["model"]), ts, input,
            L(t["total_output_tokens"] ?? t["output_tokens"] ?? t["completion_tokens"] ?? t["eval_count"] ?? t["output"]),
            cache, L(t["cache_write"]), S(o["id"]), S(o["project"]), S(o["session"]));
    }

    static void Csv(string path, string name, FileCache fc)
    {
        using var parser = new TextFieldParser(path);
        parser.SetDelimiters(",");
        var header = parser.ReadFields() ?? [];
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields() ?? [];
            string? Get(params string[] keys) => fields.ElementAtOrDefault(Array.FindIndex(header,
                h => keys.Contains(h.Trim(), StringComparer.OrdinalIgnoreCase)));
            long Num(params string[] keys) => long.TryParse(Get(keys), NumberStyles.Integer | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out var n) ? n : 0;
            try
            {
                Add(fc, name, Get("Model"), Timestamp(Get("Date", "timestamp") is { Length: > 0 } date ? date : null), Num("Input Tokens (w/o Cache Write)", "input", "Input Tokens", "input_tokens"),
                    Num("output", "Output Tokens", "output_tokens"), Num("Cache Read", "cache_read", "Cache Read Tokens"),
                    Num("Cache Write", "cache_write", "Cache Write Tokens", "Input Tokens (Cache Write)", "Input Tokens (w/ Cache Write)"), Get("id"), Get("project"), Get("session"));
            }
            catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException) { fc.Invalid++; }
        }
    }

    static void Aider(string path, FileCache fc)
    {
        DateTime? time = null;
        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith("# aider chat started at ") && DateTime.TryParse(line[24..], CultureInfo.InvariantCulture, out var t)) time = t;
            var m = Regex.Match(line, @"Tokens:\s*([\d,.]+k?) sent,\s*([\d,.]+k?) received", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            long Count(string x) => (long)(double.Parse(x.TrimEnd('k', 'K'), CultureInfo.InvariantCulture) * (x.EndsWith('k') ? 1000 : 1));
            Add(fc, "Aider", null, time, Count(m.Groups[1].Value), Count(m.Groups[2].Value));
        }
    }

    static void Add(FileCache fc, string name, string? model, DateTime? time, long input, long output,
        long read = 0, long write = 0, string? id = null, string? project = null, string? session = null)
    {
        if (input < 0 || output < 0 || read < 0 || write < 0 || input + output + read + write <= 0) return;
        var record = new UsageRecord
        {
            Source = name,
            Model = model ?? "?",
            Time = time,
            Day = time is { } dt ? DateOnly.FromDateTime(dt) : null,
            Input = input,
            Output = output,
            CacheRead = read,
            CacheWrite = write,
            RequestId = id ?? "",
            Project = project ?? fc.Project,
            Session = session ?? fc.Session
        };
        if (string.IsNullOrEmpty(id)) fc.Records.Add(record);
        else fc.Keyed[id] = record;
    }
}
