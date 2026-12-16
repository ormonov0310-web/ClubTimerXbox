using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClubTimerXbox.Models;

namespace ClubTimerXbox.Services;

internal static class FirebaseSnapshotLayout
{
    internal static string[] HistoryKeys(string currentKey, IEnumerable<CashRecord> cash,
        IEnumerable<DateTime> transactionTimes, IEnumerable<DateTime> cashlessDates,
        IEnumerable<string> ledgerKeys)
    {
        var current = BusinessCalendarService.GetBusinessMonthByKey(currentKey).StartInclusive.Date;
        var months = new HashSet<DateTime>();
        void AddDate(DateTime date)
        {
            if (date.Year >= 2000 && date < current)
                months.Add(new DateTime(date.Year, date.Month, 1));
        }
        void AddKey(string key)
        {
            if (BusinessCalendarService.TryParseMonthKey(key, out var date)) AddDate(date);
        }
        void AddTransaction(DateTime at)
        {
            if (at.Year >= 2000) AddDate(BusinessCalendarService.GetBusinessDate(at));
        }

        foreach (var record in cash)
        {
            AddTransaction(record.CreatedAt);
            AddKey(record.SalaryMonthKey);
            AddKey(record.AccountingMonthKey);
        }
        foreach (var at in transactionTimes) AddTransaction(at);
        // Cashless reconciliation dates and explicit ledger keys are already calendar anchors.
        foreach (var date in cashlessDates) AddDate(date);
        foreach (var key in ledgerKeys) AddKey(key);
        // The existing 18-month reporting window includes the current month.
        return months.OrderByDescending(date => date).Take(17).Select(date => date.ToString("yyyy-MM")).ToArray();
    }

    internal static void ValidateReport(string key, JsonObject report)
    {
        if (!BusinessCalendarService.TryParseMonthKey(key, out _) ||
            report["monthKey"]?.GetValue<string>() != key || report["cash"] is not JsonObject ||
            report["financialPace"]?["monthKey"]?.GetValue<string>() is string paceKey && paceKey != key ||
            report["autoSalary"]?["monthKey"]?.GetValue<string>() is string salaryKey && salaryKey != key)
            throw new InvalidDataException("Incomplete or mismatched month report.");
    }

    internal static void ValidateCurrent(JsonObject snapshot, string key)
    {
        if (snapshot["autoSalary"]?["monthKey"]?.GetValue<string>() != key ||
            snapshot["reportsByMonth"] is not JsonObject { Count: 1 } reports ||
            reports[key] is not JsonObject report)
            throw new InvalidDataException("Expected exactly the current business month.");
        ValidateReport(key, report);
    }

    private static void RemoveAccessCodes(JsonObject report)
    {
        if (report["employees"] is JsonArray employees)
            foreach (var employee in employees)
                if (employee is JsonObject item)
                    item.Remove("pinCode");
    }

    // Only the detached report is modified. The acknowledgement file stores no report bodies.
    internal static string HistoricalDigest(string key, JsonObject report)
    {
        ValidateReport(key, report);
        RemoveAccessCodes(report);
        var pace = report["financialPace"]?.DeepClone();
        if (pace?["days"] is JsonArray days)
            foreach (var day in days)
                if (day is JsonObject row && row["calculatedAt"] is JsonValue stamp &&
                    stamp.TryGetValue<string>(out _))
                    row["calculatedAt"] = "";

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (field, value) in report)
            {
                writer.WritePropertyName(field);
                var node = field == "financialPace" ? pace : value;
                if (node == null) writer.WriteNullValue();
                else node.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    internal sealed record MonthPartition(
        JsonObject Current, IReadOnlyDictionary<string, JsonObject> HistoricalCandidates);

    // Candidates are report views, not sealed accounting archives or permission to delete.
    internal static MonthPartition SeparateMonths(JsonObject snapshot, string currentMonthKey)
    {
        if (!BusinessCalendarService.TryParseMonthKey(currentMonthKey, out var currentMonth) ||
            snapshot["reportsByMonth"] is not JsonObject reports ||
            reports[currentMonthKey] is not JsonObject currentReport)
            throw new InvalidDataException("The current business month report is missing.");

        var historical = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (monthKey, report) in reports)
        {
            if (!BusinessCalendarService.TryParseMonthKey(monthKey, out var month) ||
                month > currentMonth || report is not JsonObject reportObject)
                throw new InvalidDataException("Invalid month report in snapshot.");
            if (month == currentMonth)
                continue;

            var candidate = (JsonObject)reportObject.DeepClone();
            // A historical view must not retain an employee's access code.
            RemoveAccessCodes(candidate);
            historical.Add(monthKey, candidate);
        }

        var current = new JsonObject();
        foreach (var (key, value) in snapshot)
            if (key != "reportsByMonth")
                current.Add(key, value?.DeepClone());
        current.Add("reportsByMonth", new JsonObject { [currentMonthKey] = currentReport.DeepClone() });
        return new MonthPartition(current, historical);
    }

    internal static Dictionary<string, int> MeasurePatchSections(ReadOnlySpan<byte> utf8)
    {
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        if (utf8.IsEmpty)
            return sizes;

        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Expected a JSON patch object.");
        int rowBytes = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            int start = checked((int)reader.TokenStartIndex);
            string key = reader.GetString()!;
            int separator = key.IndexOf('/');
            string section = Section(separator < 0 ? key : key[..separator]);
            if (!reader.Read())
                throw new InvalidDataException("Expected a JSON patch value.");
            reader.Skip();
            int bytes = checked((int)reader.BytesConsumed - start);
            rowBytes += bytes;
            sizes[section] = sizes.GetValueOrDefault(section) + bytes;
        }
        sizes["envelope"] = utf8.Length - rowBytes;
        return sizes;
    }

    // Keep label count bounded and never copy names or arbitrary keys into diagnostics.
    private static string Section(string key) => key switch
    {
        "reportsByMonth" or "employees" or "cash" or "financialPace" or "autoSalary" or
        "stock" or "stockPurchases" or "saleItems" or "places" or "clubLoans" or
        "employeeDebts" => key,
        "updatedAt" or "updatedAtUnixMs" => "revision",
        _ => "other"
    };
}
