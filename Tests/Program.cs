using AIUsageNet;
using System.IO;

static void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine($"PASS {description}");
}

var root = Directory.CreateTempSubdirectory("AIUsageNet-tests-");
try
{
    Preferences.Dir = root.FullName;
    var sessions = root.CreateSubdirectory("sessions");
    var path = Path.Combine(sessions.FullName, "log.jsonl");
    var errors = new List<string>();
    List<UsageRecord> Read()
    {
        errors.Clear();
        return UsageLoader.LoadAll(root.FullName, root.FullName, errors);
    }

    const string context = """{"type":"turn_context","payload":{"model":"gpt-5.4"}}""";
    const string row = """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"total_tokens":120},"last_token_usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":20}}}}""";
    File.WriteAllLines(path, [context, row]);
    Check(Read().Single() is { Total: 120, Input: 60, Model: "gpt-5.4" }, "cached input counted once");
    File.AppendAllLines(path, [row, row.Replace("120", "240")]);
    Check(Read().Sum(r => r.Total) == 240 && Read().Count == 2, "deduplicate across refresh, keep equal-size calls");
    var stamp = File.GetLastWriteTimeUtc(path);
    File.WriteAllText(path, File.ReadAllText(path).Replace("100", "200"));
    File.SetLastWriteTimeUtc(path, stamp.AddSeconds(2));
    Check(Read().Sum(r => r.Total) == 440, "same-size rewrite");
    File.WriteAllText(path, "");
    Check(Read().Count == 0, "truncation");
    File.AppendAllLines(path, [row.Insert(1, "\"timestamp\":999999999999999999,"), row]);
    Check(Read().Single().Total == 120 && errors.Count == 1, "invalid timestamp followed by valid record");
    Check(Read().Count == 1 && errors.Count == 1, "cached diagnostics");
    File.AppendAllText(path, row[..45]);
    Check(Read().Count == 1, "partial JSON");
    File.AppendAllText(path, row.Replace("120", "360")[45..]);
    Check(Read().Count == 2, "completed JSON without newline");
    File.WriteAllLines(path, [context, row, row.Replace("120", "240"), row.Replace("120", "360")]);
    Check(Read().Count == 3 && errors.Count == 0, "replacement larger than previous log");
    File.Delete(path);
    Check(Read().Count == 0 && errors.Count == 0, "deleted logs");

    var prices = Path.Combine(root.FullName, "prices.json");
    File.WriteAllText(prices, """{"custom":{"input":2,"output":3}}""");
    var pricing = Pricing.Load(prices);
    Check(pricing.Error == null && pricing.For("custom-v2")?.Input == 2 &&
        File.ReadAllText(prices).Contains("gpt-5.4"), "merge defaults into existing prices");
    Check(pricing.For("gpt-5.4-mini-2026-03-17")?.Input == 0.75 && pricing.For("gpt-5.4-pro") == null,
        "dated models and unknown variants");
    Check(pricing.Cost(new UsageRecord
    {
        Source = "Codex CLI",
        Model = "gpt-5.4",
        Input = 1000000,
        Output = 1000000,
        CacheRead = 1000000
    }) == 17.75, "OpenAI cost");
    foreach (var invalid in new[] { "\"3.0\"", "-1", "null", "1e999" })
    {
        var json = """{"custom":{"input":2,"output":3},"bad":{"input":VALUE,"output":1}}""".Replace("VALUE", invalid);
        File.WriteAllText(prices, json);
        var fallback = Pricing.Load(prices);
        Check(fallback.Error != null && fallback.For("custom") == null && fallback.For("gpt-5.4") != null &&
            File.ReadAllText(prices) == json, $"reject {invalid} without partial overrides");
    }

    var today = new DateOnly(2026, 12, 20);
    var daily = new Dictionary<DateOnly, Dictionary<string, double>>
    {
        [today.AddDays(-365)] = new() { ["a"] = 10 },
        [today.AddDays(-364)] = new() { ["a"] = 15 },
        [today] = new() { ["b"] = 5 }
    };
    var (width, buckets) = MainWindow.GroupDays(daily, today, null);
    Check(width == 3 && buckets.Count == 122 && buckets[0].ByModel["a"] == 25 &&
        buckets[^1].ByModel["b"] == 5, "all-time chart keeps oldest and newest usage");
    Check(MainWindow.GroupDays(daily, today, 7).Item2.Count == 7, "daily chart");
    var record = new UsageRecord { Source = "Claude Code", Model = "custom", CacheWrite = 23, Input = 10 };
    foreach (var lang in new[] { Lang.En, Lang.Tr })
    {
        L.Use(lang);
        var line = App.DumpLines([record], pricing, []).Single();
        Check(line.Contains(lang == Lang.En ? "cache_write=23" : "önb.yazma=23") &&
            line.Contains("=33"), $"dump {lang}");
    }
    BetaTests.Run(root.FullName, Check);
}
finally
{
    root.Delete(recursive: true);
}
