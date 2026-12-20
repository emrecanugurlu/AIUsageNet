using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace AIUsageNet;

public partial class MainWindow
{
    static readonly Preferences Pref = Preferences.Load();
    Dictionary<string, int> _counts = [];
    int _view;
    double _zoom = 1;
    static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);
    bool Custom => PeriodBox.SelectedIndex == Periods.Length - 1;
    DateOnly EndDay => Custom ? DateOnly.FromDateTime(Until.SelectedDate ?? DateTime.Today) : Today;
    DateOnly? StartDay => Custom ? DateOnly.FromDateTime(From.SelectedDate ?? DateTime.Today)
        : Periods[Math.Max(0, PeriodBox.SelectedIndex)].Days is int d ? Today.AddDays(1 - d) : null;
    static string T(string tr, string en) => L.Current == Lang.Tr ? tr : en;
    static string[] Sections => [T("Genel bakış","Overview"), T("Analizler","Analytics"), T("Projeler","Projects"),
        T("Oturumlar","Sessions"), T("Modeller","Models"), T("Abonelikler","Subscriptions"), T("Bütçe","Budget"),
        T("Raporlar","Reports"), T("Fiyatlar","Pricing"), T("Ayarlar","Settings"), T("Kaynaklar","Sources"), T("Hakkında","About")];
    static readonly string[] Glyphs = ["\uE80F", "\uE9D2", "\uE8B7", "\uE81C", "\uE8A9", "\uE8C7", "\uE825", "\uE896", "\uE8EC", "\uE713", "\uE968", "\uE946"];
    void Dates_Changed(object sender, SelectionChangedEventArgs e) { if (_ready && Custom) Render(); }
    void ZoomIn(object sender, RoutedEventArgs e) { _zoom = Math.Min(8, _zoom * 2); ResizeChart(); }
    void ZoomOut(object sender, RoutedEventArgs e) { _zoom = Math.Max(1, _zoom / 2); ResizeChart(); }
    void HostChanged(object sender, SizeChangedEventArgs e) => ResizeChart();
    void ResizeChart() => Chart.Width = Math.Max(0, ChartHost.ActualWidth - 1) * _zoom;

    TextBlock Text(string value, double size = 13, string color = "Fg") => new()
    {
        Text = value,
        FontSize = size,
        Foreground = (Brush)FindResource(color),
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 3, 10, 3),
        FontWeight = size >= 16 ? FontWeights.SemiBold : FontWeights.Normal
    };
    Button ActionButton(string label, Action action, bool primary = false)
    {
        var b = new Button { Content = label, Style = (Style)FindResource(primary ? "PrimaryButton" : "GhostButton"), Margin = new Thickness(0, 4, 8, 4) };
        b.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception e) { MessageBox.Show(this, e.Message, L.T("status.error")); }
        };
        return b;
    }
    static WrapPanel Row(params UIElement[] children)
    {
        var p = new WrapPanel { Margin = new Thickness(0, 3, 0, 3) };
        foreach (var c in children) p.Children.Add(c);
        return p;
    }
    StackPanel Block(string heading, params UIElement[] items)
    {
        var p = new StackPanel();
        p.Children.Add(Text(heading, 17));
        foreach (var item in items) p.Children.Add(item);
        Page.Children.Add(new Border
        {
            Background = (Brush)FindResource("Panel"),
            CornerRadius = new(12),
            Padding = new(18, 12, 18, 16),
            Margin = new(0, 0, 0, 12),
            Child = p
        });
        return p;
    }
    static ComboBox Choice(IEnumerable<string> items, string? selected = null)
    {
        var b = new ComboBox { ItemsSource = items.ToArray(), SelectedIndex = 0, MaxWidth = 330, Margin = new(0, 3, 10, 3) };
        if (selected != null && b.Items.Contains(selected)) b.SelectedItem = selected;
        return b;
    }
    static TextBox Field(string value = "", int width = 108) => new() { Text = value, Width = width, Margin = new(0, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
    static double Number(TextBox box)
    {
        if (double.TryParse(box.Text, NumberStyles.Float, L.Culture, out var v) && double.IsFinite(v) && v >= 0) return v;
        throw new FormatException(T("Sıfır veya pozitif bir sayı girin.", "Enter a nonnegative number."));
    }
    CheckBox Toggle(string label, bool current, Action<bool> save)
    {
        var c = new CheckBox { Content = label, IsChecked = current };
        c.Click += (_, _) => { save(c.IsChecked == true); Pref.Save(); };
        return c;
    }
    void BuildNav()
    {
        Nav.Children.Clear();
        for (int i = 0; i < Sections.Length; i++)
        {
            int index = i;
            var button = ActionButton("", () => Navigate(index), i == _view);
            button.Margin = new(0, i is 5 or 8 ? 16 : 2, 0, 2);
            button.Padding = new(12, 9, 6, 9);
            if (i != _view) button.Background = (Brush)FindResource("Panel");
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = Text(Glyphs[i], 15);
            icon.FontFamily = new FontFamily("Segoe MDL2 Assets");
            var title = Text(Sections[i], 14);
            if (i == _view) icon.Foreground = title.Foreground = Brushes.White;
            label.Children.Add(icon);
            label.Children.Add(title);
            button.Content = label;
            Nav.Children.Add(button);
        }
        TitleText.Text = Sections[_view];
    }
    internal void Navigate(int index)
    {
        _view = index;
        BuildNav();
        PageScroll.ScrollToTop();
        Render();
    }
    double Cost(IEnumerable<UsageRecord> rows) => rows.Sum(r => _pricing.Cost(r) ?? 0);
    string Amount(IEnumerable<UsageRecord> rows) => Money(Cost(rows)) + (rows.Any(r => _pricing.Rate(r) == null) ? " +" : "");
    bool ShowSection(List<UsageRecord> rows)
    {
        bool filter = _view <= 4 || _view == 7;
        Filters.Visibility = filter ? Visibility.Visible : Visibility.Collapsed;
        Range.Visibility = Custom ? Visibility.Visible : Visibility.Collapsed;
        bool invalid = filter && StartDay > EndDay;
        Overview.Visibility = _view == 0 && !invalid ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.Visibility = Overview.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        Page.Children.Clear();
        Comparison.Text = "";
        if (invalid) { Block(T("Başlangıç tarihi bitişten sonra olamaz.", "Start must precede end.")); return false; }
        if (filter && StartDay is { } start)
        {
            int length = EndDay.DayNumber - start.DayNumber + 1;
            long prev = _records.Where(r => r.Day < start && r.Day?.DayNumber >= start.DayNumber - length &&
                (SourceBox.SelectedIndex <= 0 || r.Source == SourceBox.SelectedItem as string)).Sum(r => r.Total);
            Comparison.Text = T("Önceki dönem", "Previous period") + "   " + N(prev) + "  ·  " +
                (prev == 0 ? "—" : ((double)rows.Sum(x => x.Total) / prev - 1).ToString("+0.0%;-0.0%;0%"));
        }
        switch (_view)
        {
            case 0:
                ChartCost.Visibility = Pref.Private ? Visibility.Collapsed : Visibility.Visible;
                for (int i = 0; i < CardKeys.Length; i++) Cards.Children[i].Visibility = Pref.Hidden.Contains(CardKeys[i]) ? Visibility.Collapsed : Visibility.Visible;
                Cards.Rows = Pref.Compact || ActualWidth >= 1220 ? 1 : 2;
                ModelGrid.RowHeight = Pref.Compact ? 24 : 32;
                return true;
            case 1: Analytics(rows); break;
            case 2: Breakdown(rows, false); break;
            case 3: Breakdown(rows, true); break;
            case 4: Simulate(rows); break;
            case 5: Plans(); break;
            case 6: Budget(); break;
            case 7: Reports(rows); break;
            case 8: PriceEditor(); break;
            case 9: Settings(); break;
            case 10: Sources(); break;
            case 11: About(); break;
        }
        return false;
    }
    DataGrid Table(System.Collections.IEnumerable rows, params (string Header, string Field)[] columns)
    {
        var table = new DataGrid { MaxHeight = 480, MinHeight = 80, ItemsSource = rows, Margin = new(0, 10, 0, 0), RowHeight = Pref.Compact ? 25 : 34 };
        foreach (var (header, field) in columns)
            table.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(field),
                MinWidth = 100,
                Width = new DataGridLength(field == "Name" ? 2 : 1, DataGridLengthUnitType.Star)
            });
        return table;
    }
    void Breakdown(List<UsageRecord> rows, bool session)
    {
        var data = rows.GroupBy(r => session ? (r.Source, r.Session) : ("", r.Project))
            .Select(g =>
            {
                var times = g.Where(x => x.Time != null).Select(x => x.Time!.Value).Order().ToArray();
                var models = g.OrderBy(r => r.Time).Select(r => r.Model).ToArray();
                return new
                {
                    Name = string.IsNullOrEmpty(g.Key.Item2) ? "—" : g.Key.Item2,
                    Source = string.Join(", ", g.Select(r => r.Source).Distinct()),
                    Project = string.Join(", ", g.Select(x => x.Project).Distinct()),
                    Count = g.Count(),
                    Total = g.Sum(x => x.Total),
                    Amount = Amount(g),
                    Models = string.Join(", ", models.Distinct()),
                    Changes = models.Zip(models.Skip(1)).Count(x => x.First != x.Second),
                    Start = times.Length == 0 ? "—" : times[0].ToString("g"),
                    Duration = times.Length < 2 ? "—" : (times[^1] - times[0]).ToString(@"d\.hh\:mm")
                };
            }).OrderByDescending(x => x.Total).ToArray();
        var search = Field("", 265);
        var grid = Table(data, (Sections[_view], "Name"), (L.T("col.source"), "Source"), (L.T("col.total"), "Total"), (L.T("col.cost"), "Amount"),
            (L.T("col.requests"), "Count"), (Sections[4], "Models"));
        if (session)
            foreach (var (h, k) in new[] { (Sections[2], "Project"), (T("Başlangıç", "Start"), "Start"), (T("Süre", "Span"), "Duration"), (T("Geçiş", "Switches"), "Changes") })
                grid.Columns.Add(new DataGridTextColumn { Header = h, Binding = new Binding(k), MinWidth = 100 });
        search.TextChanged += (_, _) => grid.ItemsSource = data.Where(x => (x.Name + x.Project + x.Models + x.Source).Contains(search.Text, StringComparison.OrdinalIgnoreCase));
        Block($"{Sections[_view]}   ·   {data.Length}", Row(Text(T("Ara", "Search")), search, Text(Amount(rows), 16, "Accent")), grid,
            Text(T("—  Günlükte bilgi yok. Süre ilk ve son kayıt arasındadır.", "—  Missing metadata. Span covers first to last record."), 12, "Muted"));
    }

    void Analytics(List<UsageRecord> rows)
    {
        double savings = rows.Sum(r => _pricing.Rate(r) is { } p ?
            (Pricing.Cost(r with { Input = r.Input + r.CacheRead, CacheRead = 0 }, p) - Pricing.Cost(r, p)) ?? 0 : 0);
        var priced = rows.Where(r => _pricing.Rate(r) != null).ToList();
        Block(T("Seçilen dönem", "Selected period"), Row(Text(N(rows.Sum(r => r.Total)) + " tokens", 22, "Accent"), Text(Amount(rows), 22)),
            Text(T("Fiyatı bilinen istek başına", "Per priced request") + "   " + (priced.Count == 0 ? "—" : Money(Cost(priced) / priced.Count)) +
            "      ·      " + T("Önbellek okuma tasarrufu", "Cache read savings") + "   " + Money(savings)));
        var comparison = Block(T("Dönem karşılaştırması", "Period comparison"));
        var source = _records.Where(x => SourceBox.SelectedIndex <= 0 || x.Source == SourceBox.SelectedItem as string).ToArray();
        var month = new DateOnly(Today.Year, Today.Month, 1);
        foreach (var (title, start, previous) in new[]{(T("Bugün","Today"),Today,Today.AddDays(-1)),(T("Son 7 gün","Last 7 days"),Today.AddDays(-6),Today.AddDays(-13)),
            (T("Bu ay","This month"),month,month.AddMonths(-1))})
        {
            var a = source.Where(x => x.Day >= start && x.Day <= Today).ToList();
            var b = source.Where(x => x.Day >= previous && x.Day < start).ToList();
            comparison.Children.Add(Text($"{title}     {N(a.Sum(r => r.Total))}  ·  {Amount(a)}     /     {T("önceki", "previous")}   {N(b.Sum(r => r.Total))}  ·  {Amount(b)}"));
        }
        var hours = new long[24];
        foreach (var row in rows) if (row.Time is { } time) hours[time.Hour] += row.Total;
        var bars = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Height = 128, Margin = new(0, 12, 0, 0) };
        for (int i = 0; i < 24; i++)
        {
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, ToolTip = $"{i:00}:00 · {N(hours[i])}" };
            stack.Children.Add(new Rectangle { Height = 2 + 92d * hours[i] / Math.Max(1, hours.Max()), Fill = (Brush)FindResource(hours[i] > 0 ? "Accent" : "Border"), Margin = new(2, 0, 2, 0) });
            stack.Children.Add(Text($"{i:00}", 11, "Muted"));
            bars.Children.Add(stack);
        }
        Block(T("Saatlik kullanım · yerel saat", "Hourly usage · local time"), bars);
        var heat = new System.Windows.Controls.Primitives.UniformGrid { Rows = 7, Columns = 53, Height = 112 };
        var totals = source.Where(x => x.Day != null).GroupBy(r => r.Day!.Value).ToDictionary(g => g.Key, g => g.Sum(x => x.Total));
        var max = Math.Max(1, totals.Values.DefaultIfEmpty().Max());
        var monday = EndDay.AddDays(-((int)EndDay.DayOfWeek + 6) % 7);
        for (int day = 0; day < 7; day++) for (int week = 0; week < 53; week++)
        {
            var date = monday.AddDays((week - 52) * 7 + day);
            var n = totals.GetValueOrDefault(date);
            heat.Children.Add(new Border
            {
                Margin = new(1),
                CornerRadius = new(2),
                Background = (Brush)FindResource(n > 0 ? "Accent" : "Border"),
                Opacity = date > EndDay ? 0 : n == 0 ? 1 : 0.2 + 0.8 * Math.Sqrt((double)n / max),
                ToolTip = $"{date:d} · {N(n)}"
            });
        }
        Block(T("Son 53 hafta", "Last 53 weeks") + "  ·  " + EndDay.ToString("d"), heat);
        Distribution(rows.GroupBy(x => x.Model), Sections[4], true);
        Distribution(rows.GroupBy(x => x.Project), Sections[2], false);
    }
    void Distribution(IEnumerable<IGrouping<string, UsageRecord>> groups, string title, bool ring)
    {
        var parts = groups.Select(g => (g.Key, Total: g.Sum(r => r.Total))).OrderByDescending(x => x.Total).ToList();
        double total = parts.Sum(x => x.Total);
        if (total <= 0) return;
        if (parts.Count > 7) parts = [.. parts.Take(6), (T("Diğer", "Other"), parts.Skip(6).Sum(x => x.Total))];
        var c = new Canvas { Width = 170, Height = 160 };
        var legend = new StackPanel();
        double angle = -Math.PI / 2;
        Point At(double a) => new(80 + 72 * Math.Cos(a), 80 + 72 * Math.Sin(a));
        for (int i = 0; i < parts.Count; i++)
        {
            var (key, n) = parts[i];
            if (n <= 0) continue;
            double share = n / total, end = angle + Math.Tau * share;
            var brush = new SolidColorBrush(Series[i % Series.Length]);
            var figure = new PathFigure { StartPoint = new(80, 80), IsClosed = true };
            figure.Segments.Add(new LineSegment(At(angle), true));
            foreach (var a in new[] { (angle + end) / 2, end }) figure.Segments.Add(new ArcSegment(At(a), new(72, 72), 0, false, SweepDirection.Clockwise, true));
            c.Children.Add(new System.Windows.Shapes.Path { Data = new PathGeometry([figure]), Fill = brush, ToolTip = $"{key} · {N(n)}" });
            angle = end;
            var label = Text($"●   {key}   {share:P1}    {N(n)}");
            label.Foreground = brush;
            legend.Children.Add(label);
        }
        if (ring) c.Children.Add(new Ellipse { Width = 84, Height = 84, Margin = new(38, 38, 0, 0), Fill = (Brush)FindResource("Panel") });
        Block(title, Row(c, legend));
    }
    void Simulate(List<UsageRecord> rows)
    {
        var model = Choice(_pricing.Rates.Keys.Concat(Pref.Rates.Select(x => x.Model)).Distinct().Order());
        var result = Text("", 19, "Accent");
        void Update() => result.Text = Amount(rows.Select(r => r with { Model = (string)model.SelectedItem, Fast = false }).ToList());
        model.SelectionChanged += (_, _) => Update();
        Update();
        Block(T("Maliyet simülatörü", "Cost simulator"), Text(T("Aynı token dağılımı, standart hız", "Same token distribution at standard speed")),
            Row(Text(Amount(rows), 19), Text(" → "), model, result));
        Block(Sections[4], Table(rows.GroupBy(r => r.Model).Select(g => new { Name = g.Key, Total = g.Sum(x => x.Total), Count = g.Count(), Amount = Amount(g) })
            .OrderByDescending(x => x.Total), (L.T("col.model"), "Name"), (L.T("col.requests"), "Count"), (L.T("col.total"), "Total"), (L.T("col.cost"), "Amount")));
    }
}
