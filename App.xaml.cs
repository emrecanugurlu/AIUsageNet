using System.Windows;

namespace AIUsageNet;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Language: saved choice in %APPDATA%\AIUsageNet\settings.json, otherwise the Windows display language.
        L.Load();

        // AIUsageNet.exe --dump report.txt  → writes a per-model summary to the file and exits.
        // Add --lang en or --lang tr to pick the language of the output.
        int li = Array.IndexOf(e.Args, "--lang");
        if (li >= 0 && li + 1 < e.Args.Length) L.Use(e.Args[li + 1] == "tr" ? Lang.Tr : Lang.En);

        int i = Array.IndexOf(e.Args, "--dump");
        if (i >= 0 && i + 1 < e.Args.Length)
        {
            WriteDump(e.Args[i + 1]);
            Shutdown();
            return;
        }

        // Show an unexpected UI error instead of closing the app without a word.
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(MainWindow, ex.Exception.Message, L.T("err.unexpected"), MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        base.OnStartup(e);
    }

    static void WriteDump(string path)
    {
        var c = L.Culture;
        var errors = new List<string>();
        var recs = UsageLoader.LoadAll(errors);
        var pricing = Pricing.Load();
        var lines = recs.GroupBy(r => (r.Source, r.Model))
            .OrderByDescending(g => g.Sum(r => r.Total))
            .Select(g =>
            {
                var costs = g.Select(pricing.Cost).ToList();
                var cost = costs.Any(x => x == null) ? "—" : AIUsageNet.MainWindow.Money(costs.Sum(x => x!.Value));
                var days = g.Where(r => r.Day != null).Select(r => r.Day!.Value).ToList();
                var fmt = L.T("fmt.dayShort");
                var span = days.Count > 0 ? $"{days.Min().ToString(fmt, c)} - {days.Max().ToString(fmt, c)}" : L.T("dump.noDate");
                string N(long v) => v.ToString("N0", c);
                return string.Join('\t',
                    g.Key.Source, g.Key.Model,
                    $"{L.T("dump.requests")}={N(g.Count())}",
                    $"{L.T("dump.input")}={N(g.Sum(r => r.Input))}",
                    $"{L.T("dump.output")}={N(g.Sum(r => r.Output))}",
                    $"{L.T("dump.cacheRead")}={N(g.Sum(r => r.CacheRead))}",
                    $"{L.T("dump.total")}={N(g.Sum(r => r.Total))}",
                    $"{L.T("dump.cost")}={cost}",
                    span);
            })
            .Concat(errors.Select(x => $"{L.T("dump.error")}: {x}"))
            .Concat(pricing.Error is { } pe ? [$"{L.T("dump.error")}: {L.T("status.pricesError", pe)}"] : []);
        System.IO.File.WriteAllLines(path, lines);
    }
}
