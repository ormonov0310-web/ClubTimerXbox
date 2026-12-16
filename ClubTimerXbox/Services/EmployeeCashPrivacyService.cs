using System;
using ClubTimerXbox.Models;

namespace ClubTimerXbox.Services
{
    public static class EmployeeCashPrivacyService
    {
        public const string RecountMessage = "Обнаружено расхождение. Пересчитайте наличные";

        // Project only what the employee may see. Keep the original event for owner reports.
        public static (string Reason, string Details) GetRatingText(EmployeeRatingEvent item)
        {
            string code = (item.RuleCode ?? "").Trim().ToUpperInvariant();
            string source = (item.SourceType ?? "").Trim().ToUpperInvariant();
            string id = item.SourceId ?? "";
            if (code == "TIME_CONFIRMED_SHIFT_EXTRA" || source == "CONFIRMEDSHIFTEXTRA" ||
                id.StartsWith("confirmed-shift-extra:", StringComparison.OrdinalIgnoreCase))
                return ("Подтверждённый излишек смены", "");

            if (code == "REVENUE_CONFIRMED_EXTRA" || source == "CONFIRMEDCASHEXTRA" ||
                id.StartsWith("cash-extra:", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("acceptance-extra:", StringComparison.OrdinalIgnoreCase))
                return ("Подтверждённый излишек", "");

            string title = item.Title?.Trim() ?? "";
            string details = item.Description ?? "";
            bool confirmedLoss = code is "REVENUE_CONFIRMED_LOSS_SMALL" or "REVENUE_CONFIRMED_LOSS_LARGE" ||
                                 source == "CONFIRMEDLOSS";
            // Old events may lack a rule code. A shortage can also mention an offsetting surplus.
            bool cash = IsCashDiscrepancy(title, details);
            bool stock = title.Equals("Недостача товара", StringComparison.OrdinalIgnoreCase);
            if ((confirmedLoss && !stock) ||
                (cash && (title.Contains("недостач", StringComparison.OrdinalIgnoreCase) ||
                          details.Contains("недостач", StringComparison.OrdinalIgnoreCase))))
                return ("Подтверждённая потеря", "");
            if (!stock && (title.Contains("излиш", StringComparison.OrdinalIgnoreCase) ||
                           details.Contains("излиш", StringComparison.OrdinalIgnoreCase)))
                return ("Подтверждённый излишек", "");

            return (title.Length == 0 ? "Причина не указана" : title,
                details.Equals(title, StringComparison.OrdinalIgnoreCase) ? "" : details);
        }

        public static bool IsCashDiscrepancy(string title, string description)
        {
            string text = $"{title} {description}";
            return (text.Contains("недостач", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("излиш", StringComparison.OrdinalIgnoreCase)) &&
                   (text.Contains("налич", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("касс", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("безнал", StringComparison.OrdinalIgnoreCase));
        }
    }
}
