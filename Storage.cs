using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AIUsageNet;

record Tariff(string Model, DateOnly From, Pricing.Price Rate);
record Plan(string Tool, double MonthlyUsd, DateOnly Renewal);
sealed class Preferences
{
    internal static string Dir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIUsageNet");
    static string PathName => Path.Combine(Dir, "dashboard.json");
    public string Theme { get; set; } = "System";
    public string Currency { get; set; } = "USD";
    public double TryRate { get; set; }
    public double EurRate { get; set; }
    public double Daily { get; set; }
    public double Monthly { get; set; }
    public bool Tray { get; set; }
    public bool Live { get; set; } = true;
    public bool Compact { get; set; }
    public bool Private { get; set; }
    public bool Pinned { get; set; }
    public bool Archive { get; set; } = true;
    public bool Alerts { get; set; } = true;
    public Dictionary<string, string> Folders { get; set; } = [];
    public HashSet<string> Hidden { get; set; } = [];
    public List<Plan> Plans { get; set; } = [];
    public List<Tariff> Rates { get; set; } = [];
    public Dictionary<string, string> Notified { get; set; } = [];
    [JsonIgnore] public double Factor => Currency switch { "TRY" => TryRate, "EUR" => EurRate, _ => 1 };
    public static Preferences Load()
    {
        if (!File.Exists(PathName)) return new();
        try { return JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PathName)) ?? new(); }
        catch (Exception ex) when (ex is JsonException or IOException) { return new(); }
    }
    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(PathName + ".new", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(PathName + ".new", PathName, true);
    }
    public Dictionary<string, string> Roots() => UsageLoader.Roots(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), this);
    public void SetRate(string model, DateOnly from, Pricing.Price price)
    {
        Rates.RemoveAll(x => x.Model.Equals(model, StringComparison.OrdinalIgnoreCase) && x.From == from);
        Rates.Add(new(model, from, price));
        Rates = Rates.OrderByDescending(x => x.From).ToList();
    }
}

sealed record Snapshot(List<UsageRecord> Records, Pricing Prices, Dictionary<string, int> Counts, List<string> Errors)
{
    internal static Snapshot Read(Preferences settings)
    {
        var errors = new List<string>();
        var live = UsageLoader.LoadLocal(errors, settings);
        var counts = live.GroupBy(x => x.Source).ToDictionary(g => g.Key, g => g.Count());
        var prices = Pricing.Load();
        prices.History = settings.Rates.ToList();
        if (settings.Archive)
        {
            try { live = Archive.Merge(Archive.PathName, live); }
            catch (Exception ex) { errors.Add("SQLite · " + ex.Message); }
        }
        return new(live, prices, counts, errors);
    }
}

static class Archive
{
    public static string PathName => Path.Combine(Preferences.Dir, "usage.db");
    static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS sessions (source TEXT, session TEXT, payload TEXT NOT NULL, PRIMARY KEY(source,session))";
        cmd.ExecuteNonQuery();
        return db;
    }
    public static List<UsageRecord> Merge(string path, List<UsageRecord> live)
    {
        using var db = Open(path);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var seen = new HashSet<(string, string)>();
        cmd.CommandText = """
            INSERT INTO sessions VALUES($src,$id,$json)
            ON CONFLICT(source,session) DO UPDATE SET payload=excluded.payload
            WHERE sessions.payload <> excluded.payload
            """;
        var src = cmd.Parameters.Add("$src", SqliteType.Text);
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        var json = cmd.Parameters.Add("$json", SqliteType.Text);
        foreach (var g in live.GroupBy(x => (x.Source, x.Session)))
        {
            seen.Add(g.Key);
            src.Value = g.Key.Source;
            id.Value = g.Key.Session;
            json.Value = JsonSerializer.Serialize(g.ToArray());
            cmd.ExecuteNonQuery();
        }
        var result = new List<UsageRecord>(live);
        var ids = live.Where(r => r.RequestId.Length > 0).Select(r => (r.Source, r.RequestId)).ToHashSet();
        cmd.CommandText = "SELECT source,session,payload FROM sessions";
        cmd.Parameters.Clear();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                if (seen.Contains((reader.GetString(0), reader.GetString(1)))) continue;
                foreach (var item in JsonSerializer.Deserialize<UsageRecord[]>(reader.GetString(2))!)
                    if (item.RequestId.Length == 0 || ids.Add((item.Source, item.RequestId))) result.Add(item);
            }
        tx.Commit();
        return result;
    }
    internal record Backup(int Version, List<UsageRecord> Records, List<Tariff> Rates, List<Plan> Plans);
    internal static void Restore(string path, Backup backup)
    {
        if (backup.Version != 1 || backup.Records.Any(x => x.Session == null || x.RequestId == null ||
            x.Project == null || string.IsNullOrWhiteSpace(x.Source) || string.IsNullOrWhiteSpace(x.Model) ||
            x.Input < 0 || x.Output < 0 || x.CacheRead < 0 || x.CacheWrite < 0 || x.CacheWrite1h < 0 || x.CacheWrite1h > x.CacheWrite)
            || backup.Rates.Any(x => string.IsNullOrWhiteSpace(x.Model) || x.Rate.Input < 0 || x.Rate.Output < 0 ||
                x.Rate.CacheRead < 0 || x.Rate.CacheWrite < 0)
            || backup.Plans.Any(x => string.IsNullOrWhiteSpace(x.Tool) || x.MonthlyUsd < 0))
            throw new InvalidDataException("AIUsageNet backup");
        var old = Merge(path, []);
        var known = old.Select(x => (x.Source, x.Session)).ToHashSet();
        Merge(path, backup.Records.Where(x => !known.Contains((x.Source, x.Session))).ToList());
    }
}
