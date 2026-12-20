using System.Text;
using System.Text.Json;
using System.Globalization;
using Microsoft.Win32;
using ClosedXML.Excel;
using PdfSharp.Pdf;
using PdfSharp.Drawing;

namespace AIUsageNet;

internal record ReportRow(string Period, string Tool, string Model, int Requests, long Input, long Output, long Read, long Write, long Total, double? USD);
static class Exporter
{
    public static List<ReportRow> Rows(IEnumerable<UsageRecord> data, Pricing prices, int period)
    {
        string Key(DateOnly? date)
        {
            if (date is not { } day) return "—";
            if (period == 1) return day.AddDays(-((int)day.DayOfWeek + 6) % 7).ToString("yyyy-MM-dd");
            return day.ToString(period == 2 ? "yyyy-MM" : "yyyy-MM-dd");
        }
        return data.GroupBy(r => (Period: Key(r.Day), r.Source, r.Model)).OrderBy(g => g.Key.Period).ThenBy(g => g.Key.Source).ThenBy(g => g.Key.Model)
            .Select(g => new ReportRow(g.Key.Period, g.Key.Source, g.Key.Model, g.Count(), g.Sum(r => r.Input), g.Sum(r => r.Output),
            g.Sum(r => r.CacheRead), g.Sum(r => r.CacheWrite), g.Sum(r => r.Total), g.Any(r => prices.Rate(r) == null) ? null : g.Sum(r => prices.Cost(r)))).ToList();
    }

    public static void Write(string path, List<ReportRow> rows)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".json": File.WriteAllText(path, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true })); break;
            case ".xlsx":
                using (var book = new XLWorkbook())
                {
                    var sheet = book.AddWorksheet("Usage");
                    sheet.Cell(1, 1).InsertTable(rows);
                    sheet.SheetView.FreezeRows(1);
                    sheet.Columns().AdjustToContents(1, Math.Min(500, rows.Count + 1));
                    sheet.Column(10).Style.NumberFormat.Format = "0.000000";
                    book.SaveAs(path);
                }
                break;
            case ".pdf": Pdf(path, rows); break;
            case ".csv":
                using (var file = new StreamWriter(path, false, new UTF8Encoding(true)))
                {
                    file.WriteLine("Period,Tool,Model,Requests,Input,Output,Read,Write,Total,USD");
                    string Quote(string s) => "\"" + ("=+-@".Contains(s.TrimStart().FirstOrDefault()) ? "'" : "") + s.Replace("\"", "\"\"") + "\"";
                    foreach (var r in rows) file.WriteLine(FormattableString.Invariant($"{Quote(r.Period)},{Quote(r.Tool)},{Quote(r.Model)},{r.Requests},{r.Input},{r.Output},{r.Read},{r.Write},{r.Total},{r.USD}"));
                }
                break;
            default: throw new NotSupportedException(path);
        }
    }
    static void Pdf(string path, List<ReportRow> rows)
    {
        using var doc = new PdfDocument();
        var font = new XFont("Segoe UI", 9);
        var title = new XFont("Segoe UI", 17, XFontStyleEx.Bold);
        int pageNo = 0;
        foreach (var chunk in rows.Chunk(25))
        {
            var page = doc.AddPage();
            page.Orientation = PdfSharp.PageOrientation.Landscape;
            using var g = XGraphics.FromPdfPage(page);
            g.DrawString("AIUsageNet    /    Usage    ·    USD", title, XBrushes.MidnightBlue, 24, 36);
            g.DrawString($"{++pageNo} / {(rows.Count + 24) / 25}", font, XBrushes.SlateGray, 760, 34);
            int[] left = [24, 95, 184, 350, 405, 470, 530, 600, 666, 740, 818];
            void Line(int y, string[] cells, XBrush brush)
            {
                for (int i = 0; i < cells.Length; i++)
                {
                    string s = cells[i];
                    while (s.Length > 1 && g.MeasureString(s, font).Width > left[i + 1] - left[i] - 6) s = s[..^1];
                    g.DrawString(s, font, brush, left[i], y);
                }
            }
            Line(65, ["Period", "Tool", "Model", "Requests", "Input", "Output", "Read", "Write", "Total", "USD"], XBrushes.SlateGray);
            int y = 86;
            foreach (var r in chunk)
            {
                if (y % 38 == 10) g.DrawRectangle(XBrushes.AliceBlue, 20, y - 12, 800, 18);
                Line(y, [r.Period, r.Tool, r.Model, $"{r.Requests}", $"{r.Input}", $"{r.Output}", $"{r.Read}", $"{r.Write}", $"{r.Total}", r.USD?.ToString("F6", CultureInfo.InvariantCulture) ?? "—"], XBrushes.MidnightBlue);
                y += 19;
            }
        }
        doc.Save(path);
    }
}

public partial class MainWindow
{
    void Reports(List<UsageRecord> rows)
    {
        if (Pref.Private) { Block(T("Dışa aktarmak için gizlilik modunu kapatın.", "Disable privacy mode to export.")); return; }
        var period = Choice([T("Gün", "Day"), T("Hafta", "Week"), T("Ay", "Month")]);
        var state = Text("", 13, "Accent");
        void Export(string ext)
        {
            var data = Exporter.Rows(rows, _pricing, period.SelectedIndex);
            if (data.Count == 0) { state.Text = L.T("chart.noData"); return; }
            var dialog = new SaveFileDialog { FileName = $"AIUsageNet-{Today:yyyyMMdd}.{ext}", Filter = $"{ext}|*.{ext}" };
            if (dialog.ShowDialog(this) != true) return;
            Exporter.Write(dialog.FileName, data);
            state.Text = dialog.FileName;
        }
        Block(T("Kullanım raporu", "Usage report"), Text($"{N(rows.Count)}   ·   {N(rows.Sum(x => x.Total))} tokens    ·    {Amount(rows)}", 18),
            Text(T("Filtrelenmiş kayıtlar. Haftalar pazartesi başlar. Tutarlar USD.", "Filtered records. Weeks start Monday. Amounts in USD."), 12, "Muted"),
            Row(period, ActionButton("CSV", () => Export("csv")), ActionButton("Excel", () => Export("xlsx")), ActionButton("JSON", () => Export("json")), ActionButton("PDF", () => Export("pdf"))), state);
        Block(T("Yedekleme", "Backup"), Text(T("Tüm kullanım, proje ve oturum adları, abonelikler ve tarihli tarifeler dahildir. Geri yüklemede mevcut oturumlar korunur.",
            "Includes all usage, project and session names, plans and dated rates. Restore keeps existing sessions.")),
            Row(ActionButton(T("Yedekle", "Back up"), () =>
            {
                var save = new SaveFileDialog { FileName = $"AIUsageNet-backup-{Today:yyyyMMdd}.json", Filter = "JSON|*.json" };
                if (save.ShowDialog(this) == true) File.WriteAllText(save.FileName, JsonSerializer.Serialize(new Archive.Backup(1, _records, Pref.Rates, Pref.Plans)));
            }), ActionButton(T("Geri yükle", "Restore"), () =>
            {
                var open = new OpenFileDialog { Filter = "JSON|*.json" };
                if (open.ShowDialog(this) != true || _loading) return;
                var backup = JsonSerializer.Deserialize<Archive.Backup>(File.ReadAllText(open.FileName)) ?? throw new InvalidDataException();
                Archive.Restore(Archive.PathName, backup);
                foreach (var r in backup.Rates)
                    if (!Pref.Rates.Any(x => x.Model == r.Model && x.From == r.From)) Pref.SetRate(r.Model, r.From, r.Rate);
                foreach (var p in backup.Plans) if (!Pref.Plans.Any(x => x.Tool == p.Tool)) Pref.Plans.Add(p);
                Pref.Archive = true; Pref.Save(); Refresh();
            })));
    }
}
