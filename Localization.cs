using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace AIUsageNet;

public enum Lang { Tr, En }

/// <summary>UI strings and the user's language setting.</summary>
public static class L
{
    static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIUsageNet", "settings.json");

    static readonly CultureInfo TrCulture = new("tr-TR"), EnCulture = new("en-US");

    public static Lang Current { get; private set; } = DefaultLang();
    public static CultureInfo Culture => Current == Lang.Tr ? TrCulture : EnCulture;

    /// <summary>Turkish for Turkish Windows, English for everything else.</summary>
    static Lang DefaultLang() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr" ? Lang.Tr : Lang.En;

    public static void Load()
    {
        try
        {
            if (File.Exists(SettingsPath)
                && JsonNode.Parse(File.ReadAllText(SettingsPath)) is JsonObject o
                && o["language"]?.GetValue<string>() is { } code)
                Current = code == "tr" ? Lang.Tr : Lang.En;
        }
        catch { }
        ApplyCulture();
    }

    /// <summary>Switches the language for this run only (not saved).</summary>
    public static void Use(Lang lang)
    {
        Current = lang;
        ApplyCulture();
    }

    /// <summary>Switches the language and saves it as the user's choice.</summary>
    public static void Set(Lang lang)
    {
        Use(lang);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var o = new JsonObject { ["language"] = lang == Lang.Tr ? "tr" : "en" };
            File.WriteAllText(SettingsPath, o.ToJsonString());
        }
        catch { }
    }

    static void ApplyCulture()
    {
        var c = Culture;
        CultureInfo.DefaultThreadCurrentCulture = c;
        CultureInfo.DefaultThreadCurrentUICulture = c;
        Thread.CurrentThread.CurrentCulture = c;
        Thread.CurrentThread.CurrentUICulture = c;
    }

    public static string T(string key) =>
        Strings.TryGetValue(key, out var s) ? (Current == Lang.Tr ? s.Tr : s.En) : key;

    public static string T(string key, params object[] args) => string.Format(Culture, T(key), args);

    static readonly Dictionary<string, (string Tr, string En)> Strings = new()
    {
        ["app.title"] = ("AI Kullanım Takibi", "AI Usage Tracker"),

        ["filter.allSources"] = ("Tüm kaynaklar", "All tools"),
        ["period.custom"] = ("Özel aralık", "Custom dates"),
        ["period.today"] = ("Bugün", "Today"),
        ["period.7"] = ("Son 7 gün", "Last 7 days"),
        ["period.30"] = ("Son 30 gün", "Last 30 days"),
        ["period.90"] = ("Son 90 gün", "Last 90 days"),
        ["period.all"] = ("Tümü", "All time"),

        ["btn.prices"] = ("Fiyatlar", "Prices"),
        ["tip.prices"] = ("prices.json dosyasını aç", "Open prices.json"),
        ["btn.refresh"] = ("Yenile", "Refresh"),
        ["tip.refresh"] = ("Şimdi yenile (F5). Veriler her dakika kendiliğinden de yenilenir.",
                           "Refresh now (F5). The data also refreshes by itself every minute."),
        ["tip.language"] = ("Dil", "Language"),

        ["card.cost"] = ("Tahmini maliyet", "Estimated cost"),
        ["card.total"] = ("Toplam token", "Total tokens"),
        ["card.input"] = ("Girdi", "Input"),
        ["card.output"] = ("Çıktı", "Output"),
        ["card.cacheRead"] = ("Önbellek okuma", "Cache reads"),
        ["card.cacheWrite"] = ("Önbellek yazma", "Cache writes"),
        ["card.count"] = ("İstek sayısı", "Requests"),
        ["tip.costPartial"] = ("Bu modellerin fiyatı prices.json'da yok, toplama dahil değiller:\n{0}",
                               "These models have no price in prices.json and aren't included in the total:\n{0}"),
        ["tip.costFull"] = ("API fiyatlarıyla hesaplanan tahmini tutar.", "Estimated amount at API prices."),

        ["section.byModel"] = ("Modele göre kullanım", "Usage by model"),
        ["section.daily"] = ("Günlük kullanım", "Daily usage"),
        ["chart.tokens"] = ("Token", "Tokens"),
        ["chart.cost"] = ("Maliyet", "Cost"),
        ["chart.noData"] = ("Bu dönem için veri yok", "No data for this period"),
        ["chart.more"] = ("+{0} model daha", "+{0} more"),

        ["col.source"] = ("Kaynak", "Tool"),
        ["col.model"] = ("Model", "Model"),
        ["col.requests"] = ("İstek", "Requests"),
        ["col.input"] = ("Girdi", "Input"),
        ["col.output"] = ("Çıktı", "Output"),
        ["col.cacheRead"] = ("Önb. okuma", "Cache read"),
        ["col.cacheWrite"] = ("Önb. yazma", "Cache write"),
        ["col.total"] = ("Toplam", "Total"),
        ["col.share"] = ("Pay", "Share"),
        ["col.cost"] = ("Maliyet", "Cost"),

        ["status.loading"] = ("Kayıtlar okunuyor…", "Reading logs…"),
        ["status.none"] = ("kayıt bulunamadı", "no logs found"),
        ["status.requests"] = ("{0:N0} istek", "{0:N0} requests"),
        ["status.found"] = ("Bulunan kaynaklar → {0}   ·   Son güncelleme {1:HH:mm:ss}",
                            "Found → {0}   ·   Last updated {1:HH:mm:ss}"),
        ["status.error"] = ("Hata", "Error"),
        ["status.pricesError"] = ("prices.json okunamadı, varsayılan fiyatlar kullanılıyor: {0}",
                                  "Couldn't read prices.json, using the default prices: {0}"),
        ["err.pricesOpen"] = ("Fiyat dosyası açılamadı", "Couldn't open the price file"),
        ["err.unexpected"] = ("Beklenmeyen hata", "Unexpected error"),

        // Date formats
        ["fmt.dayShort"] = ("dd.MM", "MMM d"),
        ["fmt.dayLong"] = ("dd.MM.yyyy", "MMM d, yyyy"),

        // --dump output
        ["dump.requests"] = ("istek", "requests"),
        ["dump.input"] = ("girdi", "input"),
        ["dump.output"] = ("çıktı", "output"),
        ["dump.cacheRead"] = ("önb.okuma", "cache_read"),
        ["dump.cacheWrite"] = ("önb.yazma", "cache_write"),
        ["status.badRecords"] = ("{0} geçersiz kayıt atlandı", "Skipped {0} invalid records"),
        ["section.grouped"] = ("Dönemlere göre kullanım ({0} gün)", "Usage by period ({0} days)"),
        ["dump.total"] = ("toplam", "total"),
        ["dump.cost"] = ("maliyet", "cost"),
        ["dump.noDate"] = ("tarih yok", "no date"),
        ["dump.error"] = ("HATA", "ERROR"),
    };
}
