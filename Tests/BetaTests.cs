using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AIUsageNet;
using Microsoft.Data.Sqlite;
using ClosedXML.Excel;

static class BetaTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        check(MainWindow.ReleaseOrder("v0.1.0-beta.10") > MainWindow.ReleaseOrder("0.1.0-beta.5") &&
            MainWindow.ReleaseOrder("0.1.0") > MainWindow.ReleaseOrder("0.1.0-beta.10"), "release ordering");
        var prefs = new Preferences();
        foreach (var key in prefs.Roots().Keys)
            prefs.Folders[key] = Directory.CreateDirectory(Path.Combine(root, key)).FullName;
        string PathFor(string tool, string file) => Path.Combine(prefs.Folders[tool], file);
        void Put(string tool, string file, string text) => File.WriteAllText(PathFor(tool, file), text);
        void Database(string tool, string file, string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = PathFor(tool, file), Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        Put("Claude Code", "test.jsonl", """{"sessionId":"s","cwd":"D:/sample","message":{"model":"claude-opus-5","usage":{"input_tokens":23}}}""");
        Put("Codex CLI", "test.jsonl", """
        {"type":"session_meta","payload":{"id":"test","cwd":"D:/demo","model":"gpt-5.4"}}
        {"type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":35,"window_minutes":300}},"info":{"last_token_usage":{"input_tokens":20,"output_tokens":3}}}}
        """);
        Directory.CreateDirectory(PathFor("Gemini CLI", "test/chats"));
        Put("Gemini CLI", "test/chats/log.json", """{"messages":[{"model":"gemini-2.5-pro","tokens":{"input":22,"output":1}}]}""");
        Database("Antigravity", "test.db", "CREATE TABLE steps(idx,metadata); CREATE TABLE gen_metadata(data); INSERT INTO gen_metadata VALUES (X'0A089A01016122021017')");
        Database("OpenCode", "opencode.db", """
            CREATE TABLE message(id,session_id,data);
            INSERT INTO message VALUES ('1','s','{"role":"assistant","modelID":"foo","tokens":{"input":22,"output":1}}')
            """);
        Put("GitHub Copilot", "events.jsonl", """{"type":"session.usage_record","data":{"usage":{"model":"model","inputTokens":22,"outputTokens":1,"accounting":{"usageId":"id"}}}}""");
        foreach (var tool in new[] { "Cline", "Roo Code", "Kilo Code" })
            Put(tool, "ui_messages.json", """[{"say":"api_req_started","text":"{\"tokensIn\":22,\"tokensOut\":1}"}]""");
        Put("Cursor", "test.csv", "Date,Model,Input Tokens (w/o Cache Write),Output Tokens\n2026-10-01,gpt-5,22,1");
        Put("Windsurf", "test.jsonl", """{"model":"foo","input":21,"output":2,"id":"1"}""");
        Put("Ollama", "test.json", """{"model":"foo","prompt_eval_count":22,"eval_count":1}""");
        Put("LM Studio", "test.json", """{"model":"foo","stats":{"input_tokens":20,"total_output_tokens":3}}""");
        Put("Aider", ".aider.chat.history.md", "> Tokens: 21 sent, 2 received.");
        var errors = new List<string>();
        var live = UsageLoader.LoadAll(root, root, errors, prefs);
        check(errors.Count == 0, string.Join(", ", errors) + " source diagnostics");
        foreach (var tool in prefs.Folders.Keys)
            check(live.SingleOrDefault(r => r.Source == tool)?.Total == 23, tool);
        check(UsageLoader.Latest?.Primary?.Used == 35 && live.Single(x => x.Source == "Codex CLI").Project == "demo", "quota and project");
        var file = Path.Combine(root, "db.sqlite");
        Archive.Merge(file, live);
        check(Archive.Merge(file, []).Count == 14 && Archive.Merge(file, live).Count == 14, "archive re-read and deduplication");
        Archive.Restore(file, new(1, [.. live, live[0] with { Session = "new" }], [], []));
        check(Archive.Merge(file, []).Count == 15, "restore without replacing current sessions");
        var prices = Pricing.Load(Path.Combine(root, "base.json"));
        prefs.SetRate("gpt-5.4", new(2026, 1, 1), new(4, 20, null));
        prices.History = prefs.Rates;
        var request = live.Single(r => r.Source == "Codex CLI");
        check(prices.Rate(request with { Day = new DateOnly(2026, 2, 1) })?.Input == 4 &&
            prices.Rate(request with { Day = new DateOnly(2025, 12, 31) })?.Input == 2.5, "dated rates");
        var sample = Enumerable.Range(0, 180).Select(i => live[i % live.Count] with
        {
            Day = DateOnly.FromDateTime(DateTime.Today.AddDays(-(i % 29))),
            Time = DateTime.Today.AddHours(i % 24),
            Model = new[] { "gpt-5.4", "claude-opus-5", "gemini-2.5-pro" }[i % 3],
            Input = i * 1123,
            Output = i * 147,
            CacheRead = i * 2195,
            Project = "Project " + i % 5
        }).ToList();
        var rows = Exporter.Rows(sample, prices, 1);
        foreach (string ext in new[] { "xlsx", "csv", "json", "pdf" })
        {
            var dest = Path.Combine(root, "test." + ext);
            Exporter.Write(dest, rows);
            check(new FileInfo(dest).Length > 100, ext);
            if (ext == "xlsx") { using var book = new XLWorkbook(dest); check(book.Worksheet(1).RowsUsed().Count() == rows.Count + 1, "xlsx rows"); }
        }
        if (Environment.GetEnvironmentVariable("AIUSAGE_TEST_LOCAL") == "1")
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var first = Snapshot.Read(new());
            Console.WriteLine($"Local scan {watch.ElapsedMilliseconds} ms / {first.Errors.Count} errors");
            foreach (var entry in first.Counts) Console.WriteLine($"{entry.Key} · {entry.Value}");
            watch.Restart();
            var second = Snapshot.Read(new());
            Console.WriteLine($"Refresh {watch.ElapsedMilliseconds} ms / {second.Errors.Count} errors");
        }
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                L.Use(Lang.Tr);
                var w = new MainWindow(new Snapshot(sample, prices, [], [])) { ShowActivated = false, ShowInTaskbar = false, Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };
                w.Show();
                for (int i = 0; i < 12; i++)
                {
                    w.Navigate(i);
                    w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    w.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("AIUSAGE_PREVIEW") is string folder)
                    {
                        var bitmap = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render((Visual)w.Content);
                        var png = new PngBitmapEncoder();
                        png.Frames.Add(BitmapFrame.Create(bitmap));
                        using var output = File.Create(Path.Combine(folder, i + ".png"));
                        png.Save(output);
                    }
                }
                w.Width = 1040; w.Height = 700;
                w.Navigate(0);
                w.PeriodBox.SelectedIndex = w.PeriodBox.Items.Count - 1;
                w.From.SelectedDate = DateTime.Today.AddDays(-6);
                w.Until.SelectedDate = DateTime.Today;
                w.UpdateLayout();
                check(w.ModelGrid.Items.Count > 0 && w.Chart.ActualHeight > 70, "custom dates and narrow window");
                w.Close();
            }
            catch (Exception e) { error = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (error != null) throw new Exception("UI", error);
        check(true, "all dashboard pages");
    }
}
