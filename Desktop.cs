using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using System.Diagnostics;
using System.Text.Json;
using System.Net.Http;

namespace AIUsageNet;

public partial class MainWindow
{
    readonly Forms.NotifyIcon _tray = new();
    readonly List<FileSystemWatcher> _watchers = [];
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromSeconds(2) };
    Window? _mini;
    TextBlock? _miniText;
    internal void RestoreWindow()
    {
        _mini?.Close();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    void Mini_Click(object sender, RoutedEventArgs e)
    {
        if (_mini != null) { _mini.Activate(); return; }
        _miniText = Text("", 15);
        _mini = new Window
        {
            Title = "AIUsageNet",
            Topmost = true,
            Background = (Brush)FindResource("Panel"),
            Width = 360,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new Border { Padding = new(14), Child = Row(_miniText, ActionButton(T("Genişlet", "Expand"), RestoreWindow)) }
        };
        _mini.Closed += (_, _) => { if (_mini == null) return; _mini = null; _miniText = null; Show(); };
        UpdateDesktop();
        _mini.Show();
        Hide();
    }
    void Theme()
    {
        bool light = Pref.Theme == "Light" || Pref.Theme == "System" &&
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 1;
        string[] keys = ["Bg", "Panel", "PanelHi", "Alt", "Border", "Fg", "Muted", "Accent", "AccentHi"];
        string[] colors = light ? ["#F0F3F8", "#FFFFFF", "#F3F5FA", "#F8FAFC", "#D8DFEA", "#172136", "#52637B", "#B04420", "#95391C"]
            : ["#101218", "#191D27", "#232938", "#1D2230", "#343D50", "#F1F4FA", "#A9B6CC", "#DA714C", "#C45934"];
        for (int i = 0; i < keys.Length; i++) Application.Current.Resources[keys[i]] = B(colors[i]);
    }
    void SetupDesktop()
    {
        Theme();
        Topmost = Pref.Pinned;
        _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        _tray.Visible = Pref.Tray;
        _tray.DoubleClick += (_, _) => RestoreWindow();
        _tray.ContextMenuStrip = new();
        _tray.ContextMenuStrip.Items.Add(T("Aç", "Open"), null, (_, _) => RestoreWindow());
        _tray.ContextMenuStrip.Items.Add(T("Çıkış", "Exit"), null, (_, _) => Close());
        StateChanged += (_, _) => { if (Pref.Tray && WindowState == WindowState.Minimized) Hide(); };
        _debounce.Tick += (_, _) => { if (!_loading) { _debounce.Stop(); Refresh(true); } };
        Watch();
        Closed += (_, _) =>
        {
            _debounce.Stop();
            foreach (var w in _watchers) w.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            if (_mini != null) { var mini = _mini; _mini = null; mini.Close(); }
        };
    }
    void Watch()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        if (!Pref.Live) return;
        foreach (var path in Pref.Roots().Values.Distinct().Where(Directory.Exists))
        {
            try
            {
                var watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
                };
                void Changed(object s, FileSystemEventArgs e)
                {
                    if (Path.GetExtension(e.FullPath).ToLowerInvariant() is ".jsonl" or ".json" or ".db" or ".db-wal" or ".csv" or ".md")
                        Dispatcher.InvokeAsync(() => { if (!_debounce.IsEnabled) _debounce.Start(); });
                }
                watcher.Created += Changed; watcher.Changed += Changed; watcher.Deleted += Changed; watcher.Renamed += Changed;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { /* periodic refresh remains active */ }
        }
    }
    IEnumerable<UsageRecord> ThisMonth => _records.Where(r => r.Day >= new DateOnly(Today.Year, Today.Month, 1) && r.Day <= Today);
    void UpdateDesktop()
    {
        var today = _records.Where(r => r.Day == Today).ToList();
        var summary = $"{L.T("period.today")}   {N(today.Sum(x => x.Total))} tokens  ·  {Amount(today)}";
        _tray.Text = summary[..Math.Min(120, summary.Length)];
        if (_miniText != null) _miniText.Text = summary;
        if (!Pref.Alerts) return;
        void Notify(string key, string period, double limit, double used, string name)
        {
            if (limit <= 0 || used < limit * .8) return;
            int percent = used >= limit ? 100 : 80;
            string stamp = $"{period}-{percent}";
            if (Pref.Notified.GetValueOrDefault(key) == stamp) return;
            Pref.Notified[key] = stamp;
            Pref.Save();
            _tray.Visible = true;
            _tray.ShowBalloonTip(6000, "AIUsageNet", $"{name} · {percent}% · {Money(used)}", Forms.ToolTipIcon.Info);
            if (!Pref.Tray)
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                timer.Tick += (_, _) => { timer.Stop(); if (!Pref.Tray && IsLoaded) _tray.Visible = false; };
                timer.Start();
            }
        }
        Notify("day", Today.ToString("yyyyMMdd"), Pref.Daily, Cost(today), T("Günlük bütçe", "Daily budget"));
        Notify("month", Today.ToString("yyyyMM"), Pref.Monthly, Cost(ThisMonth), T("Aylık bütçe", "Monthly budget"));
    }
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("AIUsageNet", "\"" + Environment.ProcessPath + "\" --hidden");
        else key.DeleteValue("AIUsageNet", false);
    }
    void Settings()
    {
        var themes = Choice([T("Sistem", "System"), T("Açık", "Light"), T("Koyu", "Dark")]);
        themes.SelectedIndex = Pref.Theme == "Light" ? 1 : Pref.Theme == "Dark" ? 2 : 0;
        themes.SelectionChanged += (_, _) => { Pref.Theme = new[] { "System", "Light", "Dark" }[themes.SelectedIndex]; Pref.Save(); Theme(); BuildNav(); Render(); };
        Block(T("Görünüm", "Appearance"), Row(themes, Toggle(T("Kompakt", "Compact"), Pref.Compact, x => Pref.Compact = x),
            Toggle(T("Hep üstte", "Always on top"), Pref.Pinned, x => Topmost = Pref.Pinned = x),
            Toggle(T("Tutarları gizle", "Hide amounts"), Pref.Private, x => { Pref.Private = x; ChartTokens.IsChecked = true; UpdateDesktop(); })));
        Block(T("Özet kartları", "Summary cards"), Row(CardKeys.Select(k => Toggle(L.T("card." + k), !Pref.Hidden.Contains(k), x =>
        {
            if (x) Pref.Hidden.Remove(k); else Pref.Hidden.Add(k);
        })).ToArray()));
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        Block("Windows", Row(Toggle(T("Tepsiye küçült", "Minimize to tray"), Pref.Tray, x => _tray.Visible = Pref.Tray = x),
            Toggle(T("Oturum açıldığında başlat", "Start at sign-in"), key?.GetValue("AIUsageNet") != null, SetStartup),
            Toggle(T("Canlı takip", "Watch logs"), Pref.Live, x => { Pref.Live = x; Watch(); }),
            Toggle(T("Bütçe bildirimleri", "Budget alerts"), Pref.Alerts, x => Pref.Alerts = x)),
            Text(T("Tepsi açıksa Windows ile gizli başlar. F5 ile elle yenileyin.", "Starts hidden when tray mode is on. Press F5 to refresh."), 12, "Muted"));
        var currency = Choice(["USD", "EUR", "TRY"], Pref.Currency);
        var tl = Field(Pref.TryRate.ToString(L.Culture)); var eu = Field(Pref.EurRate.ToString(L.Culture));
        Block(T("Gösterim para birimi", "Display currency"), Row(currency, Text("1 USD → TRY"), tl, Text("1 USD → EUR"), eu,
            ActionButton(T("Kaydet", "Save"), () =>
            {
                var a = Number(tl); var b = Number(eu); var code = (string)currency.SelectedItem;
                if (code == "TRY" && a == 0 || code == "EUR" && b == 0) throw new FormatException(T("Kuru girin.", "Enter exchange rate."));
                Pref.TryRate = a; Pref.EurRate = b; Pref.Currency = code; Pref.Save(); UpdateDesktop(); Render();
            }, true)), Text(T("Kurlar elle girilir. Bütçe ve tarifeler USD olarak saklanır.", "Manual rates. Budgets and prices are stored in USD."), 12, "Muted"));
        Block(T("Yerel geçmiş", "Local history"), Toggle(T("Silinen günlüklerin istatistiklerini SQLite'ta tut", "Keep statistics after logs are deleted"), Pref.Archive, x => { Pref.Archive = x; _debounce.Start(); }),
            Text(Archive.PathName, 12, "Muted"), Text(T("Kapatmak arşivi silmez. Değişiklik bir sonraki yenilemede uygulanır.", "Disabling keeps the archive on disk. Changes apply on refresh.")));
    }

    void Sources()
    {
        if (UsageLoader.Latest is { } q)
        {
            var box = Block("Codex CLI" + (q.At == DateTime.MinValue ? "" : "  ·  " + q.At.ToString("g")));
            foreach (var w in new[] { q.Primary, q.Secondary }.OfType<LimitWindow>())
                box.Children.Add(Text($"{w.Minutes} min   ·   {w.Used:N1}%   ·   {T("Sıfırlama", "Reset")}  {w.Reset?.ToString("g") ?? "—"}"));
        }
        Block(T("Günlük klasörleri", "Log folders"), Text(T("Sayılar diskteki isteklerdir. İçe aktarma için ayrı klasörler kullanın.", "Counts reflect live logs. Use separate folders for imports.")),
            Text(T("Cursor ve Windsurf için CSV veya JSON, Ollama ve LM Studio için kaydedilmiş yanıtlar, Aider için sohbet geçmişi seçin.",
                "Choose CSV or JSON for Cursor and Windsurf, saved responses for Ollama and LM Studio, or chat history for Aider."), 12, "Muted"),
            Text(string.Join("\n", _errors), 12, "Accent"));
        string[] icons = ["claude-color", "openai", "gemini-color", "antigravity-color", "githubcopilot", "opencode", "cline", "roocode", "kilocode", "cursor", "windsurf", "ollama", "lmstudio", ""];
        int i = 0;
        foreach (var (name, path) in Pref.Roots())
        {
            var icon = icons[i];
            string mode = i++ >= 9 ? T("Dosyadan", "Import") : T("Yerel", "Local");
            var label = Text(name, 15);
            label.Width = 144;
            var count = _counts.GetValueOrDefault(name);
            var status = Text(mode + "  ·  " + (count > 0 ? N(count) : Directory.Exists(path) ? T("Veri yok", "No data") : T("Klasör yok", "Missing folder")), 13, count > 0 ? "Accent" : "Muted");
            var badge = new Border
            {
                Background = Brushes.White,
                CornerRadius = new(7),
                Padding = new(4),
                Margin = new(0, 3, 12, 3),
                Width = 32,
                Height = 32,
                Child = icon.Length == 0 ? new TextBlock { Text = name[..1], Foreground = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Center } :
                    new Image { Source = new BitmapImage(new Uri($"pack://application:,,,/AIUsageNet;component/Assets/providers/{icon}.png")) }
            };
            Page.Children.Add(Row(badge, label, status, ActionButton(T("Seç", "Browse"), () =>
            {
                var picker = new OpenFolderDialog();
                if (picker.ShowDialog(this) == true) { Pref.Folders[name] = picker.FolderName; Pref.Save(); Watch(); Refresh(); }
            }), ActionButton(T("Varsayılan", "Default"), () => { Pref.Folders.Remove(name); Pref.Save(); Watch(); Refresh(); })));
            Page.Children.Add(Text(path, 12, "Muted"));
        }
    }
    internal static Version? ReleaseOrder(string? tag)
    {
        var parts = tag?.TrimStart('v').Split('-', 2);
        if (parts == null || !Version.TryParse(parts[0], out var core) || core.Build < 0) return null;
        int beta = int.MaxValue;
        if (parts.Length > 1)
        {
            var suffix = parts[1].Split('.');
            if (suffix[0] != "beta" || suffix.Length > 2) return null;
            beta = 1;
            if (suffix.Length == 2 && (!int.TryParse(suffix[1], out beta) || beta < 0)) return null;
        }
        return new Version(core.Major, core.Minor, core.Build, beta);
    }
    void About()
    {
        var result = Text("", 13, "Muted");
        Block("AIUsageNet    ·    0.1.0-beta.5", Text("© Emre Can UĞURLU    ·    MIT"),
            Text(T("Kullanım verileri bilgisayarınızda kalır. Aşağıdaki düğme GitHub sürümlerini sorgular.", "Usage stays local. The button below contacts GitHub for releases.")),
            Row(ActionButton(T("Güncellemeleri denetle", "Check for updates"), async () =>
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("AIUsageNet/0.1.0-beta.5");
                    using var list = JsonDocument.Parse(await http.GetStringAsync("https://api.github.com/repos/emrecanugurlu/AIUsageNet/releases"));
                    var latest = list.RootElement.EnumerateArray().Select(x => x.GetProperty("tag_name").GetString())
                        .Where(x => ReleaseOrder(x) != null).MaxBy(ReleaseOrder);
                    var installed = typeof(App).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().First().InformationalVersion.Split('+')[0];
                    result.Text = latest == null ? T("Sürüm bulunamadı", "No releases found") :
                        (ReleaseOrder(latest) > ReleaseOrder(installed) ? T("Yeni sürüm", "Update available") : T("Güncel", "Up to date")) + "  ·  " + latest;
                }
                catch (Exception e) { result.Text = e.Message; }
            }), ActionButton("GitHub", () => Process.Start(new ProcessStartInfo("https://github.com/emrecanugurlu/AIUsageNet/releases") { UseShellExecute = true })), result));
        using var reader = new StreamReader(typeof(MainWindow).Assembly.GetManifestResourceStream("AIUsageNet.Assets.providers.LICENSE.txt")!);
        Block("Lobe Icons", Text(reader.ReadToEnd(), 12, "Muted"));
    }
}
