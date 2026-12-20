using System.Windows.Controls;

namespace AIUsageNet;

public partial class MainWindow
{
    void Plans()
    {
        var tool = Choice(Pref.Roots().Keys);
        var fee = Field("0");
        var date = new DatePicker { SelectedDate = DateTime.Today.AddMonths(1), Width = 130 };
        if (!Pref.Private)
            Block(T("Aylık abonelik", "Monthly plan"), Row(tool, Text("USD"), fee, Text(T("Yenileme", "Renewal")), date,
                ActionButton(T("Kaydet", "Save"), () =>
                {
                    var plan = new Plan((string)tool.SelectedItem, Number(fee), DateOnly.FromDateTime(date.SelectedDate ?? DateTime.Today));
                    Pref.Plans.RemoveAll(x => x.Tool == plan.Tool);
                    Pref.Plans.Add(plan); Pref.Save(); Render();
                }, true)));
        var list = Block(T("Bu ay · API karşılığı ve abonelik", "This month · API equivalent and fee"),
            Text(T("Karşılaştırma bu ayın bugüne kadarki tahmini maliyetini kullanır. + eksik fiyatı gösterir.",
                "Compares month-to-date estimates with the full fee. + indicates missing prices."), 12, "Muted"));
        double paid = 0, estimated = 0;
        foreach (var plan in Pref.Plans)
        {
            var records = ThisMonth.Where(r => r.Source == plan.Tool).ToList();
            double cost = Cost(records);
            paid += plan.MonthlyUsd; estimated += cost;
            int months = Math.Max(0, (Today.Year - plan.Renewal.Year) * 12 + Today.Month - plan.Renewal.Month);
            var next = plan.Renewal.AddMonths(months);
            if (next < Today) next = plan.Renewal.AddMonths(months + 1);
            list.Children.Add(Row(Text(plan.Tool, 16), Text($"{next:d}   ·   API {Amount(records)}   −   {Money(plan.MonthlyUsd)}   =   {Money(cost - plan.MonthlyUsd)}"),
                ActionButton(T("Kaldır", "Remove"), () => { Pref.Plans.Remove(plan); Pref.Save(); Render(); })));
        }
        list.Children.Add(Text($"{L.T("col.total")}    {Money(estimated)}  −  {Money(paid)}  =  {Money(estimated - paid)}", 18, "Accent"));
    }
    void Budget()
    {
        var daily = Field(Pref.Daily.ToString(L.Culture));
        var monthly = Field(Pref.Monthly.ToString(L.Culture));
        if (!Pref.Private)
            Block(T("Bütçeler · USD", "Budgets · USD"), Row(Text(T("Günlük", "Daily")), daily, Text(T("Aylık", "Monthly")), monthly,
                ActionButton(T("Kaydet", "Save"), () =>
                {
                    var d = Number(daily); var m = Number(monthly);
                    Pref.Daily = d; Pref.Monthly = m; Pref.Save(); UpdateDesktop(); Render();
                }, true)), Text(T("0 sınırı kapatır. Bildirim eşikleri %80 ve %100.", "0 disables a limit. Alerts fire at 80% and 100%."), 12, "Muted"));
        void Meter(string title, List<UsageRecord> records, double limit)
        {
            double used = Cost(records);
            var box = Block(title, Text(Amount(records) + (limit > 0 ? "   /   " + Money(limit) : ""), 21, "Accent"));
            if (limit > 0 && !Pref.Private)
            {
                box.Children.Add(new ProgressBar { Value = Math.Min(100, 100 * used / limit), Height = 8 });
                box.Children.Add(Text($"{used / limit:P1}"));
            }
        }
        Meter(L.T("period.today"), _records.Where(r => r.Day == Today).ToList(), Pref.Daily);
        Meter(T("Bu ay", "This month"), ThisMonth.ToList(), Pref.Monthly);
        var ratio = (double)DateTime.DaysInMonth(Today.Year, Today.Month) / Today.Day;
        Block(T("Ay sonu tahmini", "Month-end projection"), Text(Money(Cost(ThisMonth) * ratio) + "    ·    " + N((long)(ThisMonth.Sum(r => r.Total) * ratio)) + " tokens", 20),
            Text(T("Bu ayki günlük ortalamaya göre, yalnızca fiyatı bilinen modeller.", "Based on the month-to-date average. Cost includes priced models only."), 12, "Muted"));
    }

    void PriceEditor()
    {
        if (Pref.Private) { Block(T("Fiyatları düzenlemek için gizlilik modunu kapatın.", "Disable privacy mode to edit prices.")); return; }
        var names = _records.Select(r => r.Model).Concat(_pricing.Rates.Keys).Concat(Pref.Rates.Select(r => r.Model)).Distinct().Order().ToArray();
        var select = Choice(names);
        var model = Field("", 255);
        var date = new DatePicker { SelectedDate = DateTime.Today, Width = 135 };
        var input = Field(); var output = Field(); var read = Field(); var write = Field();
        void Fill()
        {
            model.Text = (string)select.SelectedItem;
            var p = _pricing.Rate(new UsageRecord { Source = "", Model = model.Text, Day = Today });
            input.Text = p?.Input.ToString(L.Culture) ?? "";
            output.Text = p?.Output.ToString(L.Culture) ?? "";
            read.Text = p?.CacheRead?.ToString(L.Culture) ?? "";
            write.Text = p?.CacheWrite?.ToString(L.Culture) ?? "";
        }
        select.SelectionChanged += (_, _) => Fill();
        Fill();
        Block(T("Tarihli tarife · 1 milyon token başına USD", "Dated price · USD per million tokens"),
            Row(select, model, Text(T("Başlangıç", "Effective")), date),
            Row(Text(L.T("col.input")), input, Text(L.T("col.output")), output, Text(L.T("col.cacheRead")), read, Text(L.T("col.cacheWrite")), write),
            Text(T("Model adı birebir eşleşir. Önbellek alanları boşsa standart oranlar uygulanır.", "Exact model name. Blank cache fields use standard multipliers."), 12, "Muted"),
            Row(ActionButton(T("Tarifeyi kaydet", "Save tariff"), () =>
            {
                if (string.IsNullOrWhiteSpace(model.Text) || date.SelectedDate == null) throw new FormatException();
                Pref.SetRate(model.Text.Trim(), DateOnly.FromDateTime(date.SelectedDate.Value),
                    new(Number(input), Number(output), read.Text == "" ? null : Number(read), write.Text == "" ? null : Number(write)));
                Pref.Save(); _pricing.History = Pref.Rates.ToList(); Render();
            }, true), ActionButton("prices.json", () => Prices_Click(this, new()))));
        var history = Block(T("Tarife geçmişi", "Price history"));
        foreach (var tariff in Pref.Rates)
            history.Children.Add(Row(Text($"{tariff.From:d}   ·   {tariff.Model}    {tariff.Rate.Input} / {tariff.Rate.Output}   ·   {tariff.Rate.CacheRead} / {tariff.Rate.CacheWrite}"),
                ActionButton(T("Kaldır", "Remove"), () => { Pref.Rates.Remove(tariff); Pref.Save(); _pricing.History = Pref.Rates.ToList(); Render(); })));
    }
}
