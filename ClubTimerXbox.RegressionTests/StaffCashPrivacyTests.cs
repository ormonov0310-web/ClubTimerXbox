using System.Windows;
using System.Windows.Controls;
using ClubTimerXbox;
using ClubTimerXbox.Models;
using ClubTimerXbox.Services;

internal static class StaffCashPrivacyTests
{
    public static void Run()
    {
        CheckRecount();
        CheckRatings();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckStaffViews(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new InvalidOperationException("Staff cash view", failure);
        Console.WriteLine("Staff cash privacy: recount, journal, ratings and WPF revenue view passed.");
    }

    private static void CheckRecount()
    {
        Require(EmployeeCashPrivacyService.RecountMessage ==
            "Обнаружено расхождение. Пересчитайте наличные", "Recount text");
        foreach (int delta in new[] { -500, -499, 0, 499, 500 })
        {
            var status = new ShiftAcceptanceStatus();
            var now = new DateTime(2026, 12, 16, 12, 0, 0);
            CashRecountDecision Count(DateTime at) =>
                CashAcceptanceRecountPolicy.Evaluate(status, "test", 5555, 5555 + delta, at);
            if (Math.Abs(delta) < 500)
            {
                Require(Count(now) == CashRecountDecision.Proceed, "Unchanged acceptance threshold");
                continue;
            }
            Require(Count(now) == CashRecountDecision.RecountRequired, "Recount");
            Require(Count(now.AddSeconds(59)) == CashRecountDecision.Locked, "Recount lock");
            Require(Count(now.AddMinutes(1)) == CashRecountDecision.Proceed, "Recount unlock");
        }
    }

    private static void CheckRatings()
    {
        const string details = "Подтверждён излишек 144 сом. Наличка: +200, безнал: -56 сом.";
        foreach (var item in new[]
        {
            new EmployeeRatingEvent { RuleCode = "TIME_CONFIRMED_SHIFT_EXTRA" },
            new EmployeeRatingEvent { RuleCode = "REVENUE_CONFIRMED_EXTRA" },
            new EmployeeRatingEvent { RuleCode = "LEGACY", SourceId = "cash-extra:old" },
            new EmployeeRatingEvent { SourceType = "ConfirmedShiftExtra" },
            new EmployeeRatingEvent { Title = "Излишек 144 сом" }
        })
        foreach (var status in Enum.GetValues<EmployeeRatingEventStatus>())
        {
            item.Status = status;
            string raw = item.Title.Length == 0 ? "Наличка: +200, безнал: -56 сом." : details;
            item.Description = raw;
            var text = EmployeeCashPrivacyService.GetRatingText(item);
            Require(text.Reason is "Подтверждённый излишек" or "Подтверждённый излишек смены"
                && text.Details == "", "Surplus amount visible");
            Require(item.Description == raw && item.Status == status, "Original rating changed");
        }
        var loss = new EmployeeRatingEvent { RuleCode = "REVENUE_CONFIRMED_LOSS_LARGE",
            Title = "Недостача кассы", Description = "По программе 5555 сом, факт 5055 сом" };
        Require(EmployeeCashPrivacyService.GetRatingText(loss) == ("Подтверждённая потеря", ""),
            "Loss details visible");
        Require(EmployeeCashPrivacyService.IsCashDiscrepancy(loss.Title, loss.Description),
            "Unfiltered cash loss note");
        var stock = new EmployeeRatingEvent { RuleCode = loss.RuleCode, SourceType = "ConfirmedLoss",
            Title = "Недостача товара", Description = "Чай, 1 шт." };
        Require(EmployeeCashPrivacyService.GetRatingText(stock) == (stock.Title, stock.Description),
            "Stock detail hidden");
        var late = new EmployeeRatingEvent { Title = "Опоздание", Description = "На 10 минут" };
        Require(EmployeeCashPrivacyService.GetRatingText(late) == (late.Title, late.Description),
            "Unrelated rating changed");
    }

    private static void CheckStaffViews()
    {
        foreach (bool provisional in new[] { false, true })
        {
            string? first = null;
            foreach (int delta in new[] { -710, 0, 710 })
            {
                var card = ActionLogWindow.CreateCashAcceptanceCard(new CashAcceptanceItem
                {
                    CreatedAt = new DateTime(2026, 12, 16, 12, 0, 0),
                    ExpectedCashAmount = 5555, ActualCashAmount = 5555 + delta, Difference = delta,
                    IsProvisional = provisional, ResponsibleEmployeeName = "А", CheckedByEmployeeName = "Б",
                    Note = "Принято: " + (5555 + delta)
                });
                string text = string.Join("\n", Descendants(card).OfType<TextBlock>().Select(b => b.Text));
                first ??= text;
                Require(text == first && text.Contains("А → Б") && !text.Contains("5555") &&
                    !text.Contains("4845") && !text.Contains("6265"), "Handover outcome exposed");
            }
        }
        var window = new CashReportWindow(_ => new StaffRevenue("16.12.2026", 300, 125));
        try
        {
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(610, 450));
            content.Arrange(new Rect(0, 0, 610, 450));
            var controls = Descendants(content).ToArray();
            var money = controls.OfType<TextBlock>().Select(b => b.Text)
                .Where(t => t.EndsWith(" сом")).ToArray();
            Require(money.SequenceEqual(new[] { "425 сом", "300 сом", "125 сом" }),
                "Unexpected totals or cash breakdown");
            Require(controls.OfType<Button>().Count() == 4, "Expected period pickers and close only");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }
}
