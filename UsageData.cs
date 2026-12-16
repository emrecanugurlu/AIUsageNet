using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIUsageNet;

/// <summary>Token usage of a single API request.</summary>
public sealed class UsageRecord
{
    public required string Source { get; init; }
    public required string Model { get; init; }
    public DateOnly? Day { get; init; }
    public long Input { get; init; }
    public long Output { get; init; }
    public long CacheRead { get; init; }
    public long CacheWrite { get; init; }      // total cache writes
    public long CacheWrite1h { get; init; }    // part written with a 1-hour TTL (2x price)
    public bool Fast { get; init; }            // fast mode (2x price)
    public long Total => Input + Output + CacheRead + CacheWrite;
}

/// <summary>
/// What was read from one log file. Kept between refreshes, so a refresh only reads files that changed,
/// and for JSONL files only the lines appended since the last read.
/// </summary>
sealed class FileCache
{
    public string? Stamp;                                  // size + last write time when last read; null = read again
    public long Offset;                                    // JSONL: bytes read so far, always at a line boundary
    public string? Model;                                  // Codex: model in effect at Offset
    public readonly Dictionary<string, UsageRecord> Keyed = [];
    public readonly List<UsageRecord> Records = [];

    public static string StampOf(string path)
    {
        var f = new FileInfo(path);
        return f.Exists ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}" : "-";
    }

    /// <summary>Forgets files that no longer exist.</summary>
    public static void Prune(Dictionary<string, FileCache> cache, HashSet<string> seen)
    {
        foreach (var gone in cache.Keys.Where(k => !seen.Contains(k)).ToList()) cache.Remove(gone);
    }
}

/// <summary>Reads the log files of local AI tools (read-only).</summary>
public static class UsageLoader
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly object Gate = new();

    static readonly Dictionary<string, FileCache> ClaudeFiles = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, FileCache> CodexFiles = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, FileCache> GeminiFiles = new(StringComparer.OrdinalIgnoreCase);

    // Only lines containing one of these are parsed; most log lines are long and carry no usage.
    static readonly byte[][] ClaudeNeedles = ["\"usage\""u8.ToArray()];
    static readonly byte[][] CodexNeedles = ["token_count"u8.ToArray(), "turn_context"u8.ToArray(), "session_meta"u8.ToArray()];

    public static List<UsageRecord> LoadAll(List<string>? errors = null)
    {
        lock (Gate) // the caches are shared; an automatic refresh may overlap a manual one
        {
            var all = new List<UsageRecord>();
            foreach (var (name, fn) in new (string, Func<List<UsageRecord>>)[]
                     {
                         ("Claude Code", LoadClaudeCode), ("Codex CLI", LoadCodex), ("Gemini CLI", LoadGemini),
                         ("Antigravity", AntigravityLoader.Load),
                     })
            {
                try { all.AddRange(fn()); }
                catch (Exception e) { errors?.Add($"{name}: {e.Message}"); }
            }
            return all;
        }
    }

    // ------------------------------------------------------------ helpers
    static IEnumerable<string> Files(string root, string pattern)
    {
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.EnumerateFiles(root, pattern, new EnumerationOptions
            { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList();
        }
        catch { return []; }
    }

    /// <summary>Brings every file's cache up to date and drops files that were deleted.</summary>
    static List<FileCache> UpdateAll(Dictionary<string, FileCache> cache, IEnumerable<string> paths, Action<string, FileCache> update)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<FileCache>();
        foreach (var path in paths)
        {
            seen.Add(path);
            if (!cache.TryGetValue(path, out var fc)) cache[path] = fc = new FileCache();
            try { update(path, fc); } catch { /* keep what was read; tried again on the next refresh */ }
            result.Add(fc);
        }
        FileCache.Prune(cache, seen);
        return result;
    }

    /// <summary>
    /// Reads the lines appended to a JSONL file since the last call, or the whole file again if it got shorter.
    /// </summary>
    static void UpdateJsonl(string path, FileCache fc, byte[][] needles, Action<FileCache, JsonObject> handle)
    {
        var stamp = FileCache.StampOf(path);
        if (stamp == fc.Stamp) return;
        if (new FileInfo(path).Length < fc.Offset)
        {
            fc.Offset = 0; fc.Model = null; fc.Keyed.Clear(); fc.Records.Clear();
        }

        // Another app may be writing the file; open it in shared mode.
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.Seek(fc.Offset, SeekOrigin.Begin);
            var buf = new byte[1 << 20];
            int filled = 0;
            while (true)
            {
                if (filled == buf.Length) Array.Resize(ref buf, buf.Length * 2); // a line longer than the buffer
                int n = fs.Read(buf, filled, buf.Length - filled);
                if (n == 0) break;
                filled += n;

                int start = 0, nl;
                while ((nl = buf.AsSpan(start, filled - start).IndexOf((byte)'\n')) >= 0)
                {
                    var line = buf.AsSpan(start, nl);
                    foreach (var needle in needles)
                    {
                        if (line.IndexOf(needle) < 0) continue;
                        if (ParseLine(line) is { } obj) handle(fc, obj);
                        break;
                    }
                    start += nl + 1;
                    fc.Offset += nl + 1;
                }
                Buffer.BlockCopy(buf, start, buf, 0, filled - start);
                filled -= start;
            }

            // A last line without a newline counts only if it is complete JSON; otherwise it is still being written.
            if (filled > 0 && ParseLine(buf.AsSpan(0, filled)) is { } last)
            {
                handle(fc, last);
                fc.Offset += filled;
            }
        }
        fc.Stamp = stamp;
    }

    static JsonObject? ParseLine(ReadOnlySpan<byte> line)
    {
        if (line.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) line = line[3..]; // UTF-8 BOM
        line = line.Trim(" \t\r"u8);
        if (line.IsEmpty) return null;
        try { return JsonNode.Parse(line) as JsonObject; } catch { return null; }
    }

    static long L(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<double>(out var d)) return (long)d;
        }
        return 0;
    }

    static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static DateOnly? Day(JsonNode? n)
    {
        var s = S(n);
        if (s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return DateOnly.FromDateTime(dto.LocalDateTime);
        if (n is JsonValue v && v.TryGetValue<double>(out var num))
        {
            var dt = num > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)num) : DateTimeOffset.FromUnixTimeSeconds((long)num);
            return DateOnly.FromDateTime(dt.LocalDateTime);
        }
        return null;
    }

    // ------------------------------------------------------------ Claude Code
    static List<UsageRecord> LoadClaudeCode()
    {
        var files = UpdateAll(ClaudeFiles, Files(Path.Combine(Home, ".claude", "projects"), "*.jsonl"),
            (path, fc) => UpdateJsonl(path, fc, ClaudeNeedles, ClaudeLine));

        // A resumed or forked session repeats earlier messages in a new file; count each message once.
        var merged = new Dictionary<string, UsageRecord>();
        var anon = new List<UsageRecord>();
        foreach (var fc in files)
        {
            foreach (var (key, rec) in fc.Keyed) merged[key] = rec;
            anon.AddRange(fc.Records);
        }
        return [.. merged.Values, .. anon];
    }

    static void ClaudeLine(FileCache fc, JsonObject d)
    {
        if (d["message"] is not JsonObject msg) return;
        if (msg["usage"] is not JsonObject u) return;
        var model = S(msg["model"]);
        if (string.IsNullOrEmpty(model) || model == "<synthetic>") return;

        var rec = new UsageRecord
        {
            Source = "Claude Code",
            Model = model,
            Day = Day(d["timestamp"]),
            Input = L(u["input_tokens"]),
            Output = L(u["output_tokens"]),
            CacheRead = L(u["cache_read_input_tokens"]),
            CacheWrite = L(u["cache_creation_input_tokens"]),
            CacheWrite1h = L((u["cache_creation"] as JsonObject)?["ephemeral_1h_input_tokens"]),
            Fast = S(u["speed"]) == "fast",
        };
        // The same API response is written to several lines while streaming; the last line holds the final value.
        var id = S(msg["id"]);
        if (id != null) fc.Keyed[$"{id}:{S(d["requestId"])}"] = rec;
        else fc.Records.Add(rec);
    }

    // ------------------------------------------------------------ Codex CLI
    static List<UsageRecord> LoadCodex()
    {
        var baseDir = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Home, ".codex");
        var files = UpdateAll(CodexFiles, Files(Path.Combine(baseDir, "sessions"), "*.jsonl"),
            (path, fc) => UpdateJsonl(path, fc, CodexNeedles, CodexLine));
        return files.SelectMany(fc => fc.Records).ToList();
    }

    static void CodexLine(FileCache fc, JsonObject d)
    {
        var type = S(d["type"]);
        if (d["payload"] is not JsonObject p) return;
        if ((type == "turn_context" || type == "session_meta") && S(p["model"]) is { } m) fc.Model = m;
        if (type == "event_msg" && S(p["type"]) == "token_count"
            && (p["info"] as JsonObject)?["last_token_usage"] is JsonObject u)
        {
            var cached = L(u["cached_input_tokens"]);
            fc.Records.Add(new UsageRecord
            {
                Source = "Codex CLI",
                Model = fc.Model ?? "codex (unknown model)",
                Day = Day(d["timestamp"]),
                Input = Math.Max(L(u["input_tokens"]) - cached, 0),
                Output = L(u["output_tokens"]),
                CacheRead = cached,
            });
        }
    }

    // ------------------------------------------------------------ Gemini CLI
    static List<UsageRecord> LoadGemini()
    {
        // ~/.gemini/tmp/<project>/chats/*.json
        var tmp = Path.Combine(Home, ".gemini", "tmp");
        var paths = Files(tmp, "*.json").Where(p =>
            string.Equals(Path.GetFileName(Path.GetDirectoryName(p)), "chats", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(p))), tmp, StringComparison.OrdinalIgnoreCase));
        var files = UpdateAll(GeminiFiles, paths, UpdateGeminiChat);
        return files.SelectMany(fc => fc.Records).ToList();
    }

    static void UpdateGeminiChat(string path, FileCache fc)
    {
        var stamp = FileCache.StampOf(path);
        if (stamp == fc.Stamp) return;
        var data = JsonNode.Parse(File.ReadAllText(path)); // throws while the file is half written: keep the old records
        var msgs = data is JsonObject o ? o["messages"] as JsonArray : data as JsonArray;
        fc.Records.Clear();
        foreach (var node in msgs ?? [])
        {
            if (node is not JsonObject m || m["tokens"] is not JsonObject t) continue;
            var cached = L(t["cached"]);
            fc.Records.Add(new UsageRecord
            {
                Source = "Gemini CLI",
                Model = S(m["model"]) ?? "gemini (unknown model)",
                Day = Day(m["timestamp"]),
                Input = Math.Max(L(t["input"]) - cached, 0),
                Output = L(t["output"]) + L(t["thoughts"]),
                CacheRead = cached,
            });
        }
        fc.Stamp = stamp;
    }
}

/// <summary>Prices in USD per 1M tokens. Editable via prices.json.</summary>
public sealed class Pricing
{
    public sealed record Price(double Input, double Output, double? CacheRead, double? CacheWrite = null);

    readonly Dictionary<string, Price> _prices;
    readonly Dictionary<string, Price?> _byModel = new(StringComparer.OrdinalIgnoreCase);
    public string FilePath { get; }

    /// <summary>Why the user's prices.json couldn't be used (the defaults are used instead), or null.</summary>
    public string? Error { get; }

    // Sources: Anthropic API pricing (October 2026) and Google Gemini API standard-tier pricing (November 2026).
    // If cache_read is missing, it defaults to 10% of the input price.
    // If cache_write is missing, Anthropic's rule applies: 5-minute writes = 1.25x input, 1-hour writes = 2x input.
    // Note: Google is doubling Gemini 4 Argon prices on December 1, 2026 and Gemini 3.8 Flash prices on January 1, 2027.
    const string DefaultJson = """
    {
      "_comment": "USD per 1M tokens. A price applies when the model name starts with its key (the longest match wins).",
      "claude-fable-5-1": { "input": 10.0, "output": 50.0, "cache_read": 0.25 },
      "claude-fable-5": { "input": 10.0, "output": 50.0 },
      "claude-mythos": { "input": 10.0, "output": 50.0 },
      "claude-opus-5-5": { "input": 4.0, "output": 20.0, "cache_read": 0.20 },
      "claude-opus-5": { "input": 5.0, "output": 25.0 },
      "claude-opus-4": { "input": 5.0, "output": 25.0 },
      "claude-sonnet-5-5": { "input": 2.0, "output": 10.0, "cache_read": 0.20 },
      "claude-sonnet-5": { "input": 2.0, "output": 10.0 },
      "claude-sonnet-4": { "input": 3.0, "output": 15.0 },
      "claude-haiku-5-5": { "input": 0.10, "output": 0.50 },
      "claude-haiku-4": { "input": 1.0, "output": 5.0 },

      "gemini-4-argon": { "input": 2.0, "output": 10.0, "cache_read": 0.10, "cache_write": 2.0 },
      "gemini-3.8-flash": { "input": 0.75, "output": 3.75, "cache_read": 0.075, "cache_write": 0.75 },
      "gemini-3.6-flash": { "input": 0.75, "output": 3.75, "cache_read": 0.075, "cache_write": 0.75 },
      "gemini-3.5-flash-lite": { "input": 0.30, "output": 2.50, "cache_read": 0.03, "cache_write": 0.30 },
      "gemini-3.1-flash-lite": { "input": 0.25, "output": 1.50, "cache_read": 0.025, "cache_write": 0.25 },
      "gemini-3.1-pro": { "input": 2.0, "output": 12.0, "cache_read": 0.20, "cache_write": 2.0 },
      "gemini-3-flash": { "input": 0.50, "output": 3.0, "cache_read": 0.05, "cache_write": 0.50 },
      "gemini-2.5-pro": { "input": 1.25, "output": 10.0, "cache_read": 0.125, "cache_write": 1.25 },
      "gemini-2.5-flash-lite": { "input": 0.10, "output": 0.40, "cache_read": 0.01, "cache_write": 0.10 },
      "gemini-2.5-flash": { "input": 0.30, "output": 2.50, "cache_read": 0.03, "cache_write": 0.30 }
    }
    """;

    Pricing(string path, Dictionary<string, Price> prices, string? error) { FilePath = path; _prices = prices; Error = error; }

    public static Pricing Load()
    {
        // Per-user location that is always writable: %APPDATA%\AIUsageNet\prices.json
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIUsageNet");
        var path = Path.Combine(dir, "prices.json");
        string json = DefaultJson;
        try
        {
            Directory.CreateDirectory(dir);
            // Older versions wrote the file next to the exe; migrate it if present.
            var legacy = Path.Combine(AppContext.BaseDirectory, "prices.json");
            if (!File.Exists(path) && File.Exists(legacy)) File.Copy(legacy, path);
            if (File.Exists(path)) json = File.ReadAllText(path);
            else File.WriteAllText(path, DefaultJson);
        }
        catch { }

        // Defaults first, then the user's file (user values take precedence).
        var dict = new Dictionary<string, Price>();
        Parse(DefaultJson, dict);
        var defaults = new HashSet<string>(dict.Keys);
        string? error = null;
        try { Parse(json, dict); } catch (Exception e) { error = e.Message; }
        if (error == null) AddMissingDefaults(path, json, defaults);
        return new Pricing(path, dict, error);
    }

    /// <summary>Adds newly added default models to an older prices.json that lacks them.</summary>
    static void AddMissingDefaults(string path, string userJson, HashSet<string> defaultKeys)
    {
        try
        {
            if (JsonNode.Parse(userJson) is not JsonObject user || JsonNode.Parse(DefaultJson) is not JsonObject def) return;
            bool changed = false;
            foreach (var key in defaultKeys)
            {
                if (user.ContainsKey(key)) continue;
                user[key] = def[key]!.DeepClone();
                changed = true;
            }
            if (changed)
                File.WriteAllText(path, user.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
        }
        catch { }
    }

    static void Parse(string json, Dictionary<string, Price> dict)
    {
        if (JsonNode.Parse(json) is not JsonObject root) return;
        foreach (var (key, val) in root)
        {
            if (val is not JsonObject p) continue;
            double D(string k) => p[k] is JsonValue v && v.TryGetValue<double>(out var x) ? x : 0;
            double? cr = p["cache_read"] is JsonValue cv && cv.TryGetValue<double>(out var c) ? c : null;
            double? cw = p["cache_write"] is JsonValue wv && wv.TryGetValue<double>(out var w) ? w : null;
            dict[key] = new Price(D("input"), D("output"), cr, cw);
        }
    }

    public Price? For(string model)
    {
        if (_byModel.TryGetValue(model, out var cached)) return cached;
        Price? best = null; int bestLen = -1;
        foreach (var (k, p) in _prices)
            if (model.StartsWith(k, StringComparison.OrdinalIgnoreCase) && k.Length > bestLen) { best = p; bestLen = k.Length; }
        return _byModel[model] = best;
    }

    public double? Cost(UsageRecord r)
    {
        var p = For(r.Model);
        if (p == null) return null;
        var read = p.CacheRead ?? p.Input * 0.1;
        var cw5m = r.CacheWrite - r.CacheWrite1h;
        var write = p.CacheWrite is { } cwp
            ? r.CacheWrite * cwp
            : cw5m * p.Input * 1.25 + r.CacheWrite1h * p.Input * 2.0;
        var usd = (r.Input * p.Input + r.Output * p.Output + r.CacheRead * read + write) / 1e6;
        return r.Fast ? usd * 2 : usd;
    }
}
