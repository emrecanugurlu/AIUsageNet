using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIUsageNet;

/// <summary>Token usage of a single API request.</summary>
public sealed record UsageRecord
{
    public string Session { get; init; } = "";
    public string Project { get; init; } = "";
    public DateTime? Time { get; init; }
    public string RequestId { get; init; } = "";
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
    public string Session = "", Project = "";
    public Quota? Limit;
    public byte[] Boundary = [];
    public long? CodexTotal;
    public int Invalid;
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
public static partial class UsageLoader
{
    static readonly object Gate = new();

    static readonly Dictionary<string, FileCache> ClaudeFiles = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, FileCache> CodexFiles = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, FileCache> GeminiFiles = new(StringComparer.OrdinalIgnoreCase);

    // Only lines containing one of these are parsed; most log lines are long and carry no usage.
    static readonly byte[][] ClaudeNeedles = ["\"usage\""u8.ToArray()];
    static readonly byte[][] CodexNeedles = ["token_count"u8.ToArray(), "turn_context"u8.ToArray(), "session_meta"u8.ToArray()];

    public static List<UsageRecord> LoadAll(List<string>? errors = null) => LoadLocal(errors ?? [], Preferences.Load());

    internal static List<UsageRecord> LoadLocal(List<string> errors, Preferences options)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return LoadAll(home, Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex"), errors, options);
    }

    internal static List<UsageRecord> LoadAll(string home, string codex, List<string> errors, Preferences? options = null)
    {
        lock (Gate) // the caches are shared; an automatic refresh may overlap a manual one
        {
            var roots = Roots(home, codex, options);
            var all = new List<UsageRecord>();
            foreach (var (name, fn) in new (string, Func<List<UsageRecord>>)[]
                     {
                         ("Claude Code", () => LoadClaudeCode(roots["Claude Code"], errors)), ("Codex CLI", () => LoadCodex(roots["Codex CLI"], errors)),
                         ("Gemini CLI", () => LoadGemini(roots["Gemini CLI"], errors)),
                         ("Antigravity", () => AntigravityLoader.Load(roots["Antigravity"], errors)),
                     })
            {
                try { all.AddRange(fn()); }
                catch (Exception e) { errors.Add($"{name}: {e.Message}"); }
            }
            if (options != null) CollectExtras(roots, errors, all);
            return all;
        }
    }

    // ------------------------------------------------------------ helpers
    static IEnumerable<string> Files(string root, string pattern)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, pattern, new EnumerationOptions
        { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList();
    }

    /// <summary>Brings every file's cache up to date and drops files that were deleted.</summary>
    static List<FileCache> UpdateAll(Dictionary<string, FileCache> cache, IEnumerable<string> paths, List<string> errors, Action<string, FileCache> update)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<FileCache>();
        foreach (var path in paths)
        {
            seen.Add(path);
            if (!cache.TryGetValue(path, out var fc)) cache[path] = fc = new FileCache();
            if (fc.Session.Length == 0) fc.Session = Path.GetFileNameWithoutExtension(path);
            try { update(path, fc); }
            catch (Exception e) { errors.Add($"{Path.GetFileName(path)}: {e.Message}"); }
            if (fc.Invalid > 0) errors.Add($"{Path.GetFileName(path)}: {AIUsageNet.L.T("status.badRecords", fc.Invalid)}");
            result.Add(fc);
        }
        FileCache.Prune(cache, seen);
        return result;
    }

    /// <summary>
    /// Reads the lines appended to a JSONL file since the last call, or the whole file again if it was rewritten.
    /// </summary>
    static void UpdateJsonl(string path, FileCache fc, byte[][] needles, Action<FileCache, JsonObject> handle)
    {
        var stamp = FileCache.StampOf(path);
        if (stamp == fc.Stamp) return;
        void Process(JsonObject obj)
        {
            try { handle(fc, obj); }
            catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or JsonException)
            {
                fc.Invalid++;
            }
        }

        // Another app may be writing the file; open it in shared mode.
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            // Check a small sample at the old boundary before treating growth as an append.
            // Open successfully before discarding the last good data on a rewrite.
            var length = fs.Length;
            bool rewrite = length <= fc.Offset || fc.Stamp?.StartsWith($"{length}:") == true;
            if (!rewrite && fc.Boundary.Length > 0)
            {
                Span<byte> sample = stackalloc byte[fc.Boundary.Length];
                fs.Position = fc.Offset - sample.Length;
                fs.ReadExactly(sample);
                rewrite = !sample.SequenceEqual(fc.Boundary);
            }
            if (rewrite)
            {
                fc.Invalid = 0;
                fc.CodexTotal = null;
                fc.Offset = 0;
                fc.Model = null;
                fc.Session = Path.GetFileNameWithoutExtension(path);
                fc.Project = "";
                fc.Limit = null;
                fc.Keyed.Clear();
                fc.Records.Clear();
            }
            fs.Position = fc.Offset;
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
                        if (ParseLine(line) is { } obj) Process(obj);
                        else fc.Invalid++;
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
                Process(last);
                fc.Offset += filled;
            }
            fc.Boundary = new byte[Math.Min(256, fc.Offset)];
            fs.Position = fc.Offset - fc.Boundary.Length;
            fs.ReadExactly(fc.Boundary);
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

    static DateOnly? Day(JsonNode? n) => Timestamp(n) is { } dt ? DateOnly.FromDateTime(dt) : null;

    static DateTime? Timestamp(JsonNode? n)
    {
        var s = S(n);
        if (s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.LocalDateTime;
        if (n is JsonValue v && v.TryGetValue<double>(out var num))
        {
            var dt = num > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)num) : DateTimeOffset.FromUnixTimeSeconds((long)num);
            return dt.LocalDateTime;
        }
        if (n != null) throw new FormatException("timestamp");
        return null;
    }

    // ------------------------------------------------------------ Claude Code
    static List<UsageRecord> LoadClaudeCode(string home, List<string> errors)
    {
        var files = UpdateAll(ClaudeFiles, Files(home, "*.jsonl"), errors,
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
            RequestId = S(msg["id"]) ?? "",
            Session = S(d["sessionId"]) ?? fc.Session,
            Project = Folder(S(d["cwd"])),
            Time = Timestamp(d["timestamp"]),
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
    static List<UsageRecord> LoadCodex(string baseDir, List<string> errors)
    {
        var files = UpdateAll(CodexFiles, Files(baseDir, "*.jsonl"), errors,
            (path, fc) => UpdateJsonl(path, fc, CodexNeedles, CodexLine));
        Latest = files.Select(x => x.Limit).OfType<Quota>().Where(q => q.Primary != null || q.Secondary != null).MaxBy(q => q.At);
        return files.SelectMany(fc => fc.Records).ToList();
    }

    static void CodexLine(FileCache fc, JsonObject d)
    {
        var type = S(d["type"]);
        if (d["payload"] is not JsonObject p) return;
        if (type == "session_meta") fc.Session = S(p["id"]) ?? fc.Session;
        if (type is "turn_context" or "session_meta" && S(p["cwd"]) is { } cwd) fc.Project = Folder(cwd);
        if (S(p["type"]) == "token_count" && p["rate_limits"] is JsonObject limits)
        {
            try { fc.Limit = new Quota(Timestamp(d["timestamp"]) ?? DateTime.MinValue, Window(limits["primary"]), Window(limits["secondary"])); }
            catch (Exception e) when (e is FormatException or ArgumentException) { fc.Invalid++; }
        }
        if ((type == "turn_context" || type == "session_meta") && S(p["model"]) is { } m) fc.Model = m;
        if (type == "event_msg" && S(p["type"]) == "token_count"
            && (p["info"] as JsonObject)?["last_token_usage"] is JsonObject u)
        {
            var total = (p["info"]?["total_token_usage"] as JsonObject)?["total_tokens"];
            long? cumulative = total is JsonValue value && value.TryGetValue<long>(out var n) ? n : null;
            // Rate-limit updates may repeat the previous usage snapshot.
            if (cumulative > 0 && cumulative == fc.CodexTotal) return;
            var cached = L(u["cached_input_tokens"]);
            fc.Records.Add(new UsageRecord
            {
                Source = "Codex CLI",
                Session = fc.Session,
                Project = fc.Project,
                Time = Timestamp(d["timestamp"]),
                Model = fc.Model ?? "codex (unknown model)",
                Day = Day(d["timestamp"]),
                Input = Math.Max(L(u["input_tokens"]) - cached, 0),
                Output = L(u["output_tokens"]),
                CacheRead = cached,
            });
            fc.CodexTotal = cumulative;
        }
    }

    // ------------------------------------------------------------ Gemini CLI
    static List<UsageRecord> LoadGemini(string home, List<string> errors)
    {
        // ~/.gemini/tmp/<project>/chats/*.json
        var tmp = home;
        var paths = Files(tmp, "*.json").Where(p =>
            string.Equals(Path.GetFileName(Path.GetDirectoryName(p)), "chats", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(p))), tmp, StringComparison.OrdinalIgnoreCase));
        var files = UpdateAll(GeminiFiles, paths, errors, UpdateGeminiChat);
        return files.SelectMany(fc => fc.Records).ToList();
    }

    static void UpdateGeminiChat(string path, FileCache fc)
    {
        var stamp = FileCache.StampOf(path);
        if (stamp == fc.Stamp) return;
        var data = JsonNode.Parse(File.ReadAllText(path)); // throws while the file is half written: keep the old records
        var msgs = data is JsonObject o ? o["messages"] as JsonArray : data as JsonArray;
        if (msgs == null) throw new JsonException("messages");
        fc.Invalid = 0;
        fc.Records.Clear();
        foreach (var node in msgs)
        {
            if (node is not JsonObject m || m["tokens"] is not JsonObject t) continue;
            DateOnly? day;
            try { day = Day(m["timestamp"]); }
            catch (Exception e) when (e is ArgumentOutOfRangeException or FormatException) { fc.Invalid++; continue; }
            var cached = L(t["cached"]);
            fc.Records.Add(new UsageRecord
            {
                Source = "Gemini CLI",
                Session = fc.Session,
                Project = new FileInfo(path).Directory?.Parent?.Name ?? "",
                Time = Timestamp(m["timestamp"]),
                Model = S(m["model"]) ?? "gemini (unknown model)",
                Day = day,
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

    // OpenAI standard text rates (short context): https://developers.openai.com/api/docs/pricing/
    // Sources: Anthropic API pricing (October 2026) and Google Gemini API standard-tier pricing (November 2026).
    // If cache_read is missing, it defaults to 10% of the input price.
    // If cache_write is missing, Anthropic's rule applies: 5-minute writes = 1.25x input, 1-hour writes = 2x input.
    // Note: Google is doubling Gemini 4 Argon prices on December 1, 2026 and Gemini 3.8 Flash prices on January 1, 2027.
    const string DefaultJson = """
    {
      "_comment": "USD per 1M tokens. GPT keys match exact or dated versions. Other models use the longest matching prefix.",
      "gpt-6.3-astra": { "input": 8, "output": 40, "cache_read": 0.4 },
      "gpt-6.2-astra": { "input": 8, "output": 40, "cache_read": 0.4 },
      "gpt-6.2-sol": { "input": 2, "output": 10, "cache_read": 0.1 },
      "gpt-6.1-terra": { "input": 1, "output": 5, "cache_read": 0.05 },
      "gpt-6-luna": { "input": 0.1, "output": 0.5, "cache_read": 0.01 },
      "gpt-5.5": { "input": 5, "output": 30, "cache_read": 0.5 },
      "gpt-5.4-mini": { "input": 0.75, "output": 4.5, "cache_read": 0.075 },
      "gpt-5.4-nano": { "input": 0.2, "output": 1.25, "cache_read": 0.02 },
      "gpt-5.4": { "input": 2.5, "output": 15, "cache_read": 0.25 },
      "gpt-5.3-codex": { "input": 1.75, "output": 14, "cache_read": 0.175 },
      "gpt-5.2-codex": { "input": 1.75, "output": 14, "cache_read": 0.175 },
      "gpt-5.2": { "input": 1.75, "output": 14, "cache_read": 0.175 },
      "gpt-5.1-codex-mini": { "input": 0.25, "output": 2, "cache_read": 0.025 },
      "gpt-5.1-codex-max": { "input": 1.25, "output": 10, "cache_read": 0.125 },
      "gpt-5.1-codex": { "input": 1.25, "output": 10, "cache_read": 0.125 },
      "gpt-5.1": { "input": 1.25, "output": 10, "cache_read": 0.125 },
      "gpt-5-codex": { "input": 1.25, "output": 10, "cache_read": 0.125 },
      "gpt-5": { "input": 1.25, "output": 10, "cache_read": 0.125 },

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

    public static Pricing Load() => Load(Path.Combine(
        Preferences.Dir, "prices.json"));

    internal static Pricing Load(string path)
    {
        var defaults = new Dictionary<string, Price>(StringComparer.OrdinalIgnoreCase);
        Parse(DefaultJson, defaults);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var legacy = Path.Combine(AppContext.BaseDirectory, "prices.json");
            if (!File.Exists(path) && File.Exists(legacy)) File.Copy(legacy, path);
            if (!File.Exists(path)) File.WriteAllText(path, DefaultJson);
            var json = File.ReadAllText(path);
            var prices = new Dictionary<string, Price>(defaults, StringComparer.OrdinalIgnoreCase);
            Parse(json, prices);
            AddMissingDefaults(path, json, new HashSet<string>(defaults.Keys));
            return new Pricing(path, prices, null);
        }
        catch (Exception e)
        {
            return new Pricing(path, defaults, e.Message);
        }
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
                if (user.Any(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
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
        if (JsonNode.Parse(json) is not JsonObject root) throw new JsonException("prices.json");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, val) in root)
        {
            if (key == "_comment") continue;
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key) || val is not JsonObject p)
                throw new JsonException($"prices.json [{key}]");
            double Read(string field)
            {
                if (p[field] is JsonValue v && v.TryGetValue<double>(out var x) && double.IsFinite(x) && x >= 0)
                    return x;
                throw new JsonException($"{key}.{field}");
            }
            dict[key] = new Price(Read("input"), Read("output"),
                p.ContainsKey("cache_read") ? Read("cache_read") : null,
                p.ContainsKey("cache_write") ? Read("cache_write") : null);
        }
    }

    public IReadOnlyDictionary<string, Price> Rates => _prices;
    public Price? For(string model)
    {
        if (_byModel.TryGetValue(model, out var cached)) return cached;
        Price? best = null; int bestLen = -1;
        foreach (var (k, p) in _prices)
        {
            if (k.Length <= bestLen || !model.StartsWith(k, StringComparison.OrdinalIgnoreCase)) continue;
            // Do not charge a new GPT variant (e.g. Pro) at a base model's rate.
            if (k.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) && model.Length != k.Length &&
                !(model[k.Length] == '-' && DateOnly.TryParseExact(model[(k.Length + 1)..], "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _))) continue;
            best = p;
            bestLen = k.Length;
        }
        return _byModel[model] = best;
    }

    internal List<Tariff> History = [];
    public Price? Rate(UsageRecord r) => History.FirstOrDefault(h => h.Model.Equals(r.Model, StringComparison.OrdinalIgnoreCase)
        && r.Day >= h.From)?.Rate ?? For(r.Model);
    public double? Cost(UsageRecord r) => Cost(r, Rate(r));
    public static double? Cost(UsageRecord r, Price? p)
    {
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
