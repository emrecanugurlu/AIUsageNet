using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AIUsageNet;

public sealed class ModelRow
{
    public string Source { get; init; } = "";
    public string Model { get; init; } = "";
    public long Count { get; set; }
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheRead { get; set; }
    public long CacheWrite { get; set; }
    public long Total { get; set; }
    public double Share { get; set; }
    public double CostValue { get; set; }
    public bool Unpriced { get; set; }
    public string CostText => Unpriced ? "—" : MainWindow.Money(CostValue);
}

public partial class MainWindow : Window
{
    static readonly (string Key, int? Days)[] Periods =
        [("period.today", 1), ("period.7", 7), ("period.30", 30), ("period.90", 90), ("period.all", null), ("period.custom", null)];

    static readonly string[] CardKeys = ["cost", "total", "input", "output", "cacheRead", "cacheWrite", "count"];
    static readonly string[] ColumnKeys =
        ["col.source", "col.model", "col.requests", "col.input", "col.output",
         "col.cacheRead", "col.cacheWrite", "col.total", "col.share", "col.cost"];

    static readonly Color[] Series =
    [
        C("#D97757"), C("#5B9CF5"), C("#4FBF8F"), C("#E2B03C"),
        C("#B07CF0"), C("#E0679A"), C("#4CC3D4"), C("#9AA3B5"),
    ];

    List<UsageRecord> _records = [];
    List<string> _sources = [];
    List<string> _errors = [];
    DateTime _lastLoad;
    Pricing _pricing = Pricing.Load();
    bool _ready;
    bool _loading;
    readonly DispatcherTimer _autoRefresh = new() { Interval = TimeSpan.FromMinutes(1) };

    readonly Dictionary<string, TextBlock> _cardTitles = [];
    readonly Dictionary<string, TextBlock> _cardValues = [];
    readonly Dictionary<string, Color> _modelColors = [];
    int _bucketDays = 1;
    List<(DateOnly Day, Dictionary<string, double> ByModel)> _daily = [];
    readonly List<(double X0, double X1, int Index)> _hitAreas = [];
    Border? _tip;

    public MainWindow() : this(null) { }

    internal MainWindow(Snapshot? preview)
    {
        InitializeComponent();
        From.SelectedDate = DateTime.Today.AddDays(-29);
        Until.SelectedDate = DateTime.Today;
        From.DisplayDateStart = Until.DisplayDateStart = new DateTime(1970, 1, 1);
        From.DisplayDateEnd = Until.DisplayDateEnd = DateTime.Today;
        if (preview == null) SetupDesktop();
        else Theme();
        BuildCards();
        LanguageBox.SelectedIndex = L.Current == Lang.Tr ? 0 : 1;
        ApplyLanguage();
        PeriodBox.SelectedIndex = 2;
        _ready = true;
        SizeChanged += (_, _) => Cards.Rows = Pref.Compact || ActualWidth >= 1220 ? 1 : 2;
        if (preview != null)
        {
            ApplySnapshot(preview);
            Render();
            return;
        }
        Loaded += (_, _) => { Refresh(); if (Environment.GetCommandLineArgs().Contains("--hidden") && Pref.Tray) Hide(); };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F5) return;
            Refresh();
            e.Handled = true;
        };

        // Only new log lines are read on a refresh, so refreshing every minute is cheap.
        _autoRefresh.Tick += (_, _) => { Refresh(silent: true); };
        _autoRefresh.Start();
        Closed += (_, _) => _autoRefresh.Stop();
    }

    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static SolidColorBrush B(string hex) => new(C(hex));

    public static string Money(double v)
    {
        if (Pref.Private) return "•••";
        v *= Pref.Factor;
        var fmt = v >= 1 || v == 0 ? "N2" : "N4";
        return (Pref.Currency switch { "TRY" => "₺", "EUR" => "€", _ => "$" }) + v.ToString(fmt, L.Culture);
    }

    static string N(long v) => v.ToString("N0", L.Culture);

    static string Short(double n) => n switch
    {
        >= 1e9 => (n / 1e9).ToString("0.#", L.Culture) + "B",
        >= 1e6 => (n / 1e6).ToString("0.#", L.Culture) + "M",
        >= 1e3 => (n / 1e3).ToString("0.#", L.Culture) + "K",
        _ => n.ToString("0.##", L.Culture),
    };

    // ------------------------------------------------------------ language
    /// <summary>Sets every visible string from the current language and redraws.</summary>
    void ApplyLanguage()
    {
        bool wasReady = _ready;
        _ready = false;

        // Number formats in DataGrid bindings (StringFormat=N0 / P1) follow the window's Language.
        Language = XmlLanguage.GetLanguage(L.Culture.IetfLanguageTag);

        // InformationalVersion keeps the pre-release suffix (e.g. "0.1.0-beta"); drop the "+commit" part.
        var ver = typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
        Title = L.T("app.title") + (string.IsNullOrEmpty(ver) ? "" : $"  v{ver}");
        TitleText.Text = L.T("app.title");
        BuildNav();
        RefreshButton.Content = L.T("btn.refresh");
        RefreshButton.ToolTip = L.T("tip.refresh");
        LanguageBox.ToolTip = L.T("tip.language");
        ByModelTitle.Text = L.T("section.byModel");
        DailyTitle.Text = L.T("section.daily");
        ChartTokens.Content = L.T("chart.tokens");
        ChartCost.Content = L.T("chart.cost");
        ChartCost.Visibility = Pref.Private ? Visibility.Collapsed : Visibility.Visible;
        foreach (var key in CardKeys) _cardTitles[key].Text = L.T("card." + key);
        for (int i = 0; i < ColumnKeys.Length; i++) ModelGrid.Columns[i].Header = L.T(ColumnKeys[i]);

        // Rebuild the period list, keeping the selection.
        int period = PeriodBox.SelectedIndex;
        PeriodBox.Items.Clear();
        foreach (var p in Periods) PeriodBox.Items.Add(L.T(p.Key));
        PeriodBox.SelectedIndex = period;

        FillSourceBox();
        UpdateStatus();

        _ready = wasReady;
        if (_ready) Render();
    }

    /// <summary>Index 0 is "all tools"; the rest are the tool names found in the logs.</summary>
    void FillSourceBox()
    {
        var current = SourceBox.SelectedIndex > 0 ? SourceBox.SelectedItem as string : null;
        SourceBox.Items.Clear();
        SourceBox.Items.Add(L.T("filter.allSources"));
        foreach (var s in _sources) SourceBox.Items.Add(s);
        SourceBox.SelectedIndex = current != null && _sources.Contains(current) ? SourceBox.Items.IndexOf(current) : 0;
    }

    void UpdateStatus()
    {
        if (_lastLoad == default) { StatusText.Text = L.T("status.loading"); return; }
        var found = _sources.Count == 0 ? L.T("status.none") :
            $"{_sources.Count} {T("kaynak", "sources")}   ·   {L.T("status.requests", _records.Count)}";
        var problems = new List<string>(_errors);
        if (_pricing.Error is { } pe) problems.Add(L.T("status.pricesError", pe));
        StatusText.Text = L.T("status.found", found, _lastLoad)
                          + (problems.Count > 0 ? $"   ·   {L.T("status.error")}: " + string.Join("; ", problems) : "");
        StatusText.ToolTip = string.Join("\n", problems.Concat(_records.GroupBy(x => x.Source).Select(g => $"{g.Key} · {N(g.Count())}"))); // the line may be cut off
    }

    // ------------------------------------------------------------ cards
    void BuildCards()
    {
        for (int i = 0; i < CardKeys.Length; i++)
        {
            var title = new TextBlock { FontSize = 12 };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var value = new TextBlock { Text = "–", FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
            if (CardKeys[i] == "cost") value.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            var sp = new StackPanel();
            sp.Children.Add(title);
            // Big numbers (billions of cache tokens) are wider than a card: shrink them to fit instead of cutting them off.
            sp.Children.Add(new Viewbox
            {
                Child = value,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                Height = 32,
            });
            var card = new Border
            {
                Background = (Brush)FindResource("Panel"),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 12),
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0),
                Child = sp,
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            Cards.Children.Add(card);
            _cardTitles[CardKeys[i]] = title;
            _cardValues[CardKeys[i]] = value;
        }
    }

    // ------------------------------------------------------------ data
    /// <summary>Reloads the logs and prices. A silent refresh (the automatic one) doesn't show "Reading logs…".</summary>
    async void Refresh(bool silent = false)
    {
        if (_loading) return;
        _loading = true;
        RefreshButton.IsEnabled = false;
        if (!silent) StatusText.Text = L.T("status.loading");
        try
        {
            var options = new Preferences { Folders = new(Pref.Folders), Archive = Pref.Archive, Rates = [.. Pref.Rates] };
            var snapshot = await Task.Run(() => Snapshot.Read(options));
            ApplySnapshot(snapshot);
            UpdateDesktop();
            if (!silent || _view is 0 or 1 or 10 || Page.Children.Count == 0 ||
                (!Page.IsKeyboardFocusWithin && _view is 2 or 3 or 4 or 5 or 6 or 7)) Render();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"{L.T("status.error")}: {ex.Message}";
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = true;
        }
    }

    void ApplySnapshot(Snapshot snapshot)
    {
        _records = snapshot.Records;
        _pricing = snapshot.Prices;
        _pricing.History = Pref.Rates.ToList();
        _errors = snapshot.Errors;
        _counts = snapshot.Counts;
        From.DisplayDateEnd = Until.DisplayDateEnd = DateTime.Today;
        _sources = _records.Select(r => r.Source).Distinct().Order().ToList();
        _lastLoad = DateTime.Now;
        _ready = false;
        FillSourceBox();
        _ready = true;
        UpdateStatus();
    }

    IEnumerable<UsageRecord> Filtered()
    {
        var src = SourceBox.SelectedIndex > 0 ? SourceBox.SelectedItem as string : null;
        var start = StartDay;
        var end = EndDay;
        return _records.Where(r => (src == null || r.Source == src) &&
            (start == null ? r.Day == null || r.Day <= end : r.Day >= start && r.Day <= end));
    }

    void Render()
    {
        var recs = Filtered().ToList();
        if (!ShowSection(recs)) return;
        var rows = new Dictionary<(string, string), ModelRow>();
        long tIn = 0, tOut = 0, tRead = 0, tWrite = 0, tTotal = 0;
        double tCost = 0;
        var unpriced = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in recs)
        {
            if (!rows.TryGetValue((r.Source, r.Model), out var row))
                rows[(r.Source, r.Model)] = row = new ModelRow { Source = r.Source, Model = r.Model };
            row.Count++;
            row.Input += r.Input; row.Output += r.Output; row.CacheRead += r.CacheRead;
            row.CacheWrite += r.CacheWrite; row.Total += r.Total;
            tIn += r.Input; tOut += r.Output; tRead += r.CacheRead; tWrite += r.CacheWrite; tTotal += r.Total;
            if (_pricing.Cost(r) is { } c) { row.CostValue += c; tCost += c; }
            else { row.Unpriced = true; unpriced.Add(r.Model); }
        }
        foreach (var row in rows.Values) row.Share = tTotal == 0 ? 0 : (double)row.Total / tTotal;

        bool anyUnpriced = unpriced.Count > 0;
        _cardValues["cost"].Text = Money(tCost) + (anyUnpriced ? " +" : "");
        _cardValues["total"].Text = N(tTotal);
        _cardValues["input"].Text = N(tIn);
        _cardValues["output"].Text = N(tOut);
        _cardValues["cacheRead"].Text = N(tRead);
        _cardValues["cacheWrite"].Text = N(tWrite);
        _cardValues["count"].Text = N(recs.Count);
        _cardValues["cost"].ToolTip = anyUnpriced
            ? L.T("tip.costPartial", string.Join("\n", unpriced.Select(m => "• " + m)))
            : L.T("tip.costFull");

        var ordered = rows.Values.OrderByDescending(r => r.Total).ToList();

        // A new ItemsSource clears the column the user sorted by; put it back so a refresh keeps the order.
        var sort = ModelGrid.Items.SortDescriptions.ToList();
        var sortDirs = ModelGrid.Columns.Select(c => c.SortDirection).ToList();
        ModelGrid.ItemsSource = ordered;
        foreach (var s in sort) ModelGrid.Items.SortDescriptions.Add(s);
        for (int i = 0; i < sortDirs.Count; i++) ModelGrid.Columns[i].SortDirection = sortDirs[i];

        _modelColors.Clear();
        for (int i = 0; i < ordered.Count; i++)
            _modelColors.TryAdd(ordered[i].Model, Series[i % Series.Length]);

        // Prepare daily data
        bool costMode = ChartCost.IsChecked == true;
        var daily = new Dictionary<DateOnly, Dictionary<string, double>>();
        foreach (var r in recs)
        {
            if (r.Day is not { } day) continue;
            if (!daily.TryGetValue(day, out var m)) daily[day] = m = [];
            double v = costMode ? (_pricing.Cost(r) ?? 0) : r.Total;
            m[r.Model] = m.GetValueOrDefault(r.Model) + v;
        }
        int? days = StartDay is { } start ? EndDay.DayNumber - start.DayNumber + 1 : null;
        (_bucketDays, _daily) = GroupDays(daily, EndDay, days);
        DailyTitle.Text = _bucketDays == 1 ? L.T("section.daily") : L.T("section.grouped", _bucketDays);
        DrawChart();
    }

    internal static (int, List<(DateOnly Day, Dictionary<string, double> ByModel)>) GroupDays(
        Dictionary<DateOnly, Dictionary<string, double>> daily, DateOnly end, int? days)
    {
        if (daily.Count == 0) return (1, []);
        var first = days is { } d ? end.AddDays(1 - d) : daily.Keys.Min();
        int span = end.DayNumber - first.DayNumber + 1;
        int width = Math.Max(1, (span + 179) / 180);
        var buckets = new List<(DateOnly Day, Dictionary<string, double> ByModel)>();
        for (int offset = 0; offset < span; offset += width)
            buckets.Add((first.AddDays(offset), []));
        foreach (var (day, values) in daily)
        {
            if (day < first || day > end) continue;
            var target = buckets[(day.DayNumber - first.DayNumber) / width].ByModel;
            foreach (var (model, value) in values)
                target[model] = target.GetValueOrDefault(model) + value;
        }
        return (width, buckets);
    }

    // ------------------------------------------------------------ chart
    void DrawChart()
    {
        Chart.Children.Clear();
        _hitAreas.Clear();
        _tip = null;
        double w = Chart.ActualWidth, h = Chart.ActualHeight;
        if (w < 90 || h < 70) return;

        var muted = (Brush)FindResource("Muted");
        if (_daily.Count == 0 || _daily.All(d => d.ByModel.Count == 0))
        {
            var t = new TextBlock { Text = L.T("chart.noData"), Foreground = muted };
            t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(t, (w - t.DesiredSize.Width) / 2);
            Canvas.SetTop(t, (h - t.DesiredSize.Height) / 2);
            Chart.Children.Add(t);
            return;
        }

        bool costMode = ChartCost.IsChecked == true;
        double left = 64, right = 16, top = 38, bottom = 28;
        double pw = w - left - right, ph = h - top - bottom;
        double max = _daily.Max(d => d.ByModel.Values.Sum());
        if (max <= 0) max = 1;

        // Grid and axis labels
        for (int i = 0; i <= 4; i++)
        {
            double y = top + ph - ph * i / 4;
            Chart.Children.Add(new Line { X1 = left, X2 = w - right, Y1 = y, Y2 = y, Stroke = (Brush)FindResource("Border"), StrokeThickness = 1 });
            var v = max * i / 4;
            AddText(costMode ? Money(v) : Short(v), left - 8, y, muted, 11, alignRight: true);
        }

        int n = _daily.Count;
        double slot = pw / n;
        double bw = Math.Clamp(slot * 0.7, 1, 30);
        int labelEvery = Math.Max(1, (int)(64 / slot) + 1);
        var models = _modelColors.Keys.ToList();
        var dayFmt = L.T("fmt.dayShort");

        for (int i = 0; i < n; i++)
        {
            var (day, byModel) = _daily[i];
            double x0 = left + i * slot + (slot - bw) / 2;
            double y = top + ph;
            foreach (var model in models)
            {
                double v = byModel.GetValueOrDefault(model);
                if (v <= 0) continue;
                double bh = ph * v / max;
                var rect = new Rectangle { Width = bw, Height = Math.Max(bh, 0.5), Fill = new SolidColorBrush(_modelColors[model]) };
                Canvas.SetLeft(rect, x0);
                Canvas.SetTop(rect, y - bh);
                Chart.Children.Add(rect);
                y -= bh;
            }
            _hitAreas.Add((left + i * slot, left + (i + 1) * slot, i));
            if (i % labelEvery == 0 || i == n - 1)
                AddText(day.ToString(dayFmt, L.Culture), x0 + bw / 2, top + ph + 14, muted, 11, center: true);
        }

        // Legend: as many models as fit on one line, then "+N more".
        double lx = left;
        var fg = (Brush)FindResource("Fg");
        for (int i = 0; i < models.Count; i++)
        {
            var probe = new TextBlock { Text = models[i], FontSize = 11 };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double itemW = 15 + probe.DesiredSize.Width;
            double reserve = i < models.Count - 1 ? 90 : 0; // room for the "+N more" label
            if (lx + itemW + reserve > w - right)
            {
                AddText(L.T("chart.more", models.Count - i), lx, 18, muted, 11);
                break;
            }
            var sw = new Rectangle { Width = 10, Height = 10, RadiusX = 2, RadiusY = 2, Fill = new SolidColorBrush(_modelColors[models[i]]) };
            Canvas.SetLeft(sw, lx); Canvas.SetTop(sw, 13);
            Chart.Children.Add(sw);
            AddText(models[i], lx + 15, 18, fg, 11);
            lx += itemW + 16;
        }
    }

    TextBlock AddText(string text, double x, double yCenter, Brush brush, double size, bool alignRight = false, bool center = false)
    {
        var t = new TextBlock { Text = text, Foreground = brush, FontSize = size };
        t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double left = alignRight ? x - t.DesiredSize.Width : center ? x - t.DesiredSize.Width / 2 : x;
        Canvas.SetLeft(t, left);
        Canvas.SetTop(t, yCenter - t.DesiredSize.Height / 2);
        Chart.Children.Add(t);
        return t;
    }

    void Chart_MouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Chart);
        var hit = _hitAreas.FirstOrDefault(a => p.X >= a.X0 && p.X < a.X1);
        if (_tip != null) { Chart.Children.Remove(_tip); _tip = null; }
        if (hit == default) return;

        bool costMode = ChartCost.IsChecked == true;
        string F(double v) => costMode ? Money(v) : v.ToString("N0", L.Culture);
        var (day, byModel) = _daily[hit.Index];
        var label = day.ToString(L.T("fmt.dayLong"), L.Culture);
        if (_bucketDays > 1)
        {
            var last = hit.Index + 1 < _daily.Count ? _daily[hit.Index + 1].Day.AddDays(-1) : EndDay;
            label += " – " + last.ToString(L.T("fmt.dayLong"), L.Culture);
        }

        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = $"{label}  ·  {F(byModel.Values.Sum())}",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        foreach (var (model, v) in byModel.OrderByDescending(kv => kv.Value))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Rectangle
            {
                Width = 8,
                Height = 8,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(_modelColors.GetValueOrDefault(model, Colors.Gray)),
            });
            row.Children.Add(new TextBlock { Text = $"{model}: {F(v)}", FontSize = 12 });
            sp.Children.Add(row);
        }
        _tip = new Border
        {
            Background = (Brush)FindResource("PanelHi"),
            BorderBrush = (Brush)FindResource("Border"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Child = sp,
            IsHitTestVisible = false,
        };
        _tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double x = Math.Min(p.X + 14, Chart.ActualWidth - _tip.DesiredSize.Width - 6);
        double y = Math.Min(p.Y + 10, Chart.ActualHeight - _tip.DesiredSize.Height - 6);
        Canvas.SetLeft(_tip, Math.Max(x, 4));
        Canvas.SetTop(_tip, Math.Max(y, 4));
        Chart.Children.Add(_tip);
    }

    void Chart_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_tip != null) { Chart.Children.Remove(_tip); _tip = null; }
    }

    // ------------------------------------------------------------ events
    void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (_ready) Render(); }
    void ChartMode_Changed(object sender, RoutedEventArgs e) { if (_ready) Render(); }
    void Chart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();
    void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        var lang = LanguageBox.SelectedIndex == 0 ? Lang.Tr : Lang.En;
        if (lang == L.Current) return;
        L.Set(lang);
        ApplyLanguage();
    }

    void Prices_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_pricing.FilePath) { UseShellExecute = true }); }
        catch
        {
            try { Process.Start("notepad.exe", $"\"{_pricing.FilePath}\""); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, L.T("err.pricesOpen")); }
        }
    }
}
