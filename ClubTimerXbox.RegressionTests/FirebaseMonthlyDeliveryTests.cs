using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClubTimerXbox.Models;
using ClubTimerXbox.Services;
using Delivery = ClubTimerXbox.Services.FirebaseSnapshotDelivery;

internal static class FirebaseMonthlyDeliveryTests
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Monthly delivery: " + reason);
    }

    // Apply exactly the serialized multi-location PATCH. Writing the parent would erase siblings.
    private sealed class Server
    {
        public readonly JsonObject Root = new();
        public readonly List<(string Key, int Bytes)> Writes = new();
        public string FailOnce = "";
        public string Reject = "";
        public int Rejections;
        public bool LoseAck;
        public Task Send(Delivery.PreparedPatch part)
        {
            var patch = JsonNode.Parse(part.Utf8)!.AsObject();
            Check(!patch.ContainsKey("reportsByMonth"), "parent update would erase the archive");
            var keys = patch.Select(p => p.Key).Where(k => k.StartsWith("reportsByMonth/"))
                .Select(k => k.Split('/')[1]).Distinct().ToArray();
            Check(keys.Length <= 1, "multiple months sent together");
            string key = keys.SingleOrDefault() ?? "live";
            Check(part.Revision > (Root["updatedAtUnixMs"]?.GetValue<long>() ?? 0), "revision reused");
            if (key == Reject)
            {
                Rejections++;
                throw new HttpRequestException("mock rejection", null, HttpStatusCode.BadRequest);
            }
            if (key == FailOnce)
            {
                FailOnce = "";
                throw new HttpRequestException("mock offline", null, HttpStatusCode.ServiceUnavailable);
            }
            foreach (var (path, value) in patch)
            {
                var nodes = path.Split('/');
                var parent = Root;
                foreach (string node in nodes.SkipLast(1))
                    parent = (parent[node] ??= new JsonObject()).AsObject();
                if (value == null) parent.Remove(nodes[^1]);
                else parent[nodes[^1]] = value.DeepClone();
            }
            Writes.Add((key, part.Utf8.Length));
            if (LoseAck) { LoseAck = false; throw new TaskCanceledException(); }
            return Task.CompletedTask;
        }
    }

    private static JsonObject Report(string key, int income = 100) => new()
    {
        ["monthKey"] = key, ["cash"] = new JsonObject { ["income"] = income },
        ["financialPace"] = new JsonObject { ["monthKey"] = key,
            ["days"] = new JsonArray(new JsonObject { ["calculatedAt"] = "now", ["sales"] = 100 }) },
        ["employees"] = new JsonArray(new JsonObject { ["employeeId"] = "a", ["pinCode"] = "fake-pin" })
    };

    private static Delivery.CapturedSnapshot Capture(JsonObject current, Dictionary<string, JsonObject> history,
        int version, bool closing = false)
    {
        string key = current["monthKey"]!.GetValue<string>();
        var plan = new Delivery.MonthlyPlan(key, new(version, 1, 1, new DateTime(2026, 12, 1)),
            history.Keys.ToArray(), closing ? null : month =>
                Task.FromResult(new Delivery.CapturedSnapshot(history[month].DeepClone().AsObject())));
        return new(new JsonObject
        {
            ["autoSalary"] = new JsonObject { ["monthKey"] = key },
            ["cash"] = current["cash"]!.DeepClone(), ["isOpen"] = !closing,
            ["reportsByMonth"] = new JsonObject { [key] = current.DeepClone() }
        }, Months: plan);
    }

    public static async Task Run()
    {
        var dir = Directory.CreateTempSubdirectory("clubtimer-monthly-");
        try
        {
            CheckMonthSelection();
            await CheckDelivery(Path.Combine(dir.FullName, "delivery.json"));
            await CheckInterruptedClose(Path.Combine(dir.FullName, "close.json"));
            await CheckRejection(Path.Combine(dir.FullName, "blocked.json"));
            await CheckRollover(Path.Combine(dir.FullName, "rollover.json"));
            await CheckVolume(Path.Combine(dir.FullName, "volume.json"));
        }
        finally { dir.Delete(true); }
    }

    private static void CheckMonthSelection()
    {
        var cut = new DateTime(2026, 12, 1, 6, 0, 0);
        var keys = FirebaseSnapshotLayout.HistoryKeys("2026-12",
            [new CashRecord { CreatedAt = cut, SalaryMonthKey = "2026-10", AccountingMonthKey = "2026-09" }],
            [cut.AddMinutes(-1), cut], [new DateTime(2026, 8, 1)],
            ["2026-06", "2026-05", "2026-10", "2026-12", "2027-01", ""]);
        Check(keys.SequenceEqual(["2026-11", "2026-10", "2026-09", "2026-08", "2026-06", "2026-05"]),
            "business cutoff, reconciliation date, payroll and debt-only keys");
        Check(FirebaseSnapshotLayout.HistoryKeys("2026-12", [], [cut], [], []).Length == 0, "06:00 cutoff");
        Check(FirebaseSnapshotLayout.HistoryKeys("2026-12", [], [], [],
            Enumerable.Range(1, 24).Select(i => cut.AddMonths(-i).ToString("yyyy-MM"))).Length == 17, "history bound");
    }

    private static async Task CheckInterruptedClose(string path)
    {
        const long now = 2000;
        var delivery = new Delivery(path, () => now);
        var server = new Server();
        var current = Report("2026-12");
        var past = new Dictionary<string, JsonObject> { ["2026-11"] = Report("2026-11") };
        delivery.Request("a:one", now, true);
        Check(!await delivery.PublishCapturedAsync(() => Capture(current, past, 1),
            patch => server.Writes.Count == 0 ? server.Send(patch) : throw new OperationCanceledException(), now)
            && !delivery.CanAttempt(now), "archive cancellation must back off");
        delivery.Request("a:one", now, urgent: true, finalClose: true);
        Check(await delivery.PublishCapturedAsync(() => Capture(current, past, 1, true), server.Send, now)
            && !server.Root["isOpen"]!.GetValue<bool>() && delivery.Pending && server.Writes.Count == 2,
            "close should preempt retry, not drop history");
        delivery = new Delivery(path, () => now);
        Check(await delivery.PublishCapturedAsync(() => Capture(current, past, 1), server.Send, now)
            && !delivery.Pending && server.Writes.Last().Key == "2026-11", "resume archive after close");
    }

    private static async Task CheckDelivery(string path)
    {
        long now = 100000;
        var delivery = new Delivery(path, () => now);
        var server = new Server();
        var current = Report("2026-12");
        var past = new Dictionary<string, JsonObject> { ["2026-11"] = Report("2026-11"), ["2026-10"] = Report("2026-10") };
        server.Root["reportsByMonth"] = new JsonObject { ["2021-01"] = Report("2021-01", 701) };
        async Task<bool> Push(int version, bool closing = false)
        {
            now += 200000;
            delivery.Request("a:one", now, true);
            return await delivery.PublishCapturedAsync(() => Capture(current, past, version, closing), server.Send, now);
        }
        server.FailOnce = "2026-10";
        Check(!await Push(1) && delivery.Pending, "failure discarded");
        Check(server.Writes.Select(x => x.Key).SequenceEqual(["2026-12","2026-11"]), "live first, independent commits");
        Check(delivery.Revision == server.Root["updatedAtUnixMs"]!.GetValue<long>(), "failed month acknowledged");
        Check(!delivery.CanAttempt(now + 1), "no retry backoff");
        Check(!File.ReadAllText(path).Contains("fake-pin"), "sensitive checkpoint");
        delivery = new Delivery(path, () => now);
        now += 200000;
        Check(delivery.Pending && await delivery.PublishCapturedAsync(() => Capture(current, past, 1), server.Send, now),
            "offline restart");
        Check(!delivery.Pending && server.Writes.Count(w => w.Key == "2026-11") == 1, "replayed acknowledged month");
        var archive = server.Root["reportsByMonth"]!;
        Check(archive["2021-01"]!["cash"]!["income"]!.GetValue<int>() == 701, "old month deleted");
        Check(archive["2026-10"]!["employees"]![0]!["pinCode"] == null &&
            archive["2026-12"]!["employees"]![0]!["pinCode"] != null, "PIN retention boundary");
        server.Writes.Clear();
        past["2026-11"]["financialPace"]!["days"]![0]!["calculatedAt"] = "later";
        Check(await Push(2) && server.Writes.Count == 0, "metadata triggered history rewrite");
        past["2026-11"]["cash"]!["income"] = 111;
        Check(await Push(3) && server.Writes.Single().Key == "2026-11", "historical correction");
        current["cash"]!["income"] = 280;
        Check(await Push(4) && server.Writes.Last().Key == "2026-12" && server.Writes.Count == 2,
            "current edit resends history");
        server.LoseAck = true;
        current["cash"]!["income"] = 777;
        Check(!await Push(5) && delivery.Pending, "lost ACK cleared queue");
        current["cash"]!["income"] = 280;
        Check(await Push(6) && archive["2026-12"]!["cash"]!["income"]!.GetValue<int>() == 280,
            "return to prior balance after ambiguous commit");
        Check(await Push(7, true) && !server.Root["isOpen"]!.GetValue<bool>() &&
            archive["2026-11"]!["cash"]!["income"]!.GetValue<int>() == 111, "close lost old month");
        past["2026-10"]["monthKey"] = "2025-11";
        Check(!await Push(8) && delivery.Pending && archive["2026-10"]!["monthKey"]!.GetValue<string>() == "2026-10",
            "bad history replaced existing report");
        past["2026-10"]["monthKey"] = "2026-10";
        var other = new Server();
        delivery.Request("b:two", now, true);
        Check(await delivery.PublishCapturedAsync(() => Capture(current, past, 8), other.Send, now) &&
            other.Writes.Count == 3, "club change reused the wrong digests");
        Console.WriteLine("Monthly delivery: correction, idle, restart, lost ACK, PIN, old sibling, close and binding passed.");
    }

    private static async Task CheckRejection(string path)
    {
        long now = 100000;
        var delivery = new Delivery(path, () => now);
        var server = new Server { Reject = "2026-11" };
        var current = Report("2026-12");
        var history = new Dictionary<string, JsonObject> { ["2026-11"] = Report("2026-11"), ["2026-10"] = Report("2026-10") };
        async Task<bool> Push(int version)
        {
            now += 10000;
            delivery.Request("club:pc", now, urgent: false);
            now += 2100;
            Check(delivery.CanAttempt(now), "archived 400 blocked live publication");
            return await delivery.PublishCapturedAsync(() => Capture(current, history, version), server.Send, now);
        }
        Check(!await Push(1) && delivery.Pending && !delivery.CanAttempt(now + 900000), "archive error retry storm");
        Check(server.Writes.Select(w => w.Key).SequenceEqual(["2026-12", "2026-10"]), "rejection blocked another month");
        current["cash"]!["income"] = 109;
        Check(!await Push(2) && server.Root["cash"]!["income"]!.GetValue<int>() == 109 && server.Rejections == 1,
            "live change lost or rejected content retried");
        delivery = new Delivery(path, () => now);
        Check(!await Push(3) && server.Rejections == 1 && delivery.Pending, "lost quarantine on restart");
        history["2026-11"]["cash"]!["income"] = 120;
        server.Reject = "";
        Check(await Push(4) && !delivery.Pending && server.Writes.Last().Key == "2026-11", "corrected report stuck");
        Console.WriteLine("Archive 400: other months and live edit sent; no repeat on restart; correction acknowledged.");
    }

    private static async Task CheckRollover(string path)
    {
        var start = new DateTime(2026, 12, 1, 6, 0, 0);
        var nov = BusinessCalendarService.GetBusinessMonth(start.AddSeconds(-1));
        var dec = BusinessCalendarService.GetBusinessMonth(start);
        Check(nov.Key == "2026-11" && dec.Key == "2026-12", "06:00 rollover");
        var contract = new EmployeeDebtContract { Id = "loan", DebtorEmployeeId = "a", CreditorEmployeeId = "b",
            CreatedAt = start.AddDays(-2), Status = EmployeeDebtStatus.Active, DeductionPercent = 30 };
        EmployeeDebtEvent Event(EmployeeDebtEventKind kind, DateTime at, int amount) => new()
        {
            ContractId = contract.Id, Kind = kind, CreatedAt = at, UpdatedAt = at, Amount = amount,
            Id = Guid.NewGuid().ToString("N"), OperationId = Guid.NewGuid().ToString("N"),
            SalarySourceMonthKey = BusinessCalendarService.GetBusinessMonthKey(at), NewPercent = 30
        };
        var ledger = new EmployeeDebtState { Contracts = [contract], Events = [
            Event(EmployeeDebtEventKind.Created, contract.CreatedAt, 1000),
            Event(EmployeeDebtEventKind.SalaryRepayment, start.AddMinutes(-1), 200),
            Event(EmployeeDebtEventKind.SalaryRepayment, start.AddMinutes(1), 100)] };
        var checkpoint = new CashBalanceCheckpointItem { CreatedAt = start.AddDays(-1), CashAmount = 600 };
        PaymentRecord[] payments = [
            new() { CreatedAt = start.AddSeconds(-1), MBankAmount = 12, TotalAmount = 12 },
            new() { CreatedAt = start, MBankAmount = 31, TotalAmount = 31 }];
        CashRecord[] expenses = [
            new() { CreatedAt = start, Category = "Расходы", PaymentMethod = "Наличные", Amount = 105 },
            new() { CreatedAt = start.AddMinutes(1), Category = "Расходы", PaymentMethod = "Безнал", Amount = 20 }];
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        JsonObject Calculate(BusinessPeriodRange period, int carry)
        {
            var cash = CashPhysicalBalancePolicy.Calculate([], [checkpoint], payments, expenses,
                period.StartInclusive, period.EndExclusive);
            int expected = CashBalanceSummaryService.CashFromCheckpoint(checkpoint.CashAmount, checkpoint.CreatedAt,
                period.EndExclusive, payments, expenses);
            int bank = CashBalanceSummaryService.BankFromCheckpoint(100, checkpoint.CreatedAt,
                period.EndExclusive, payments, expenses);
            Check(expected == cash.Amount, "physical and expected cash differ");
            var debtor = EmployeeDebtLedgerCalculator.BuildEmployeeSnapshot(ledger, "a", period, (_, name) => name);
            var creditor = EmployeeDebtLedgerCalculator.BuildEmployeeSnapshot(ledger, "b", period, (_, name) => name);
            var input = new CapturedSalaryMonth.EmployeeInput
            {
                EmployeeId = "a", EmployeeName = "Alice", CarryIn = carry, DebtTransferred = debtor.RepaidDebtAmount,
                ClosedPayroll = period == nov ? new EmployeePayrollObligation
                    { AccruedAmount = 1000, PaidAmount = 300, PenaltyAmount = 50 } : null,
                Bonuses = period == dec ? [new AutoSalaryBonusItem { Amount = 320, CreatedAt = start.AddHours(1) }] : []
            };
            var salary = new CapturedSalaryMonth(period.StartInclusive, new AutoSalaryReport { MonthKey = period.Key },
                [input], new SalaryAccrualFixture(0, 0).Capture()).Calculate(false).Report.Employees.Single();
            return JsonSerializer.SerializeToNode(new
            {
                monthKey = period.Key, cash = new { programCashBalanceMonth = expected,
                    expectedCashBalanceMonth = expected, programCashlessBalanceMonth = bank },
                employees = new object[] { new { employeeId = "a", autoSalary = salary, debt = debtor },
                    new { employeeId = "b", debt = creditor } }
            }, options)!.AsObject();
        }
        var before = Calculate(nov, 0);
        int carry = before["employees"]![0]!["autoSalary"]!["remainingAmount"]!.GetValue<int>();
        Check(carry == 450, "prior salary");
        var after = Calculate(dec, carry);
        var delivery = new Delivery(path, () => 1000);
        var server = new Server();
        delivery.Request("club:one", 1000, true);
        Check(await delivery.PublishCapturedAsync(() => Capture(before, new(), 1), server.Send, 1000), "November");
        delivery.Request("club:one", 2000, true);
        Check(await delivery.PublishCapturedAsync(() => Capture(after, new() { [nov.Key] = before }, 2),
            server.Send, 2000), "December");
        var months = server.Root["reportsByMonth"]!;
        Check(JsonNode.DeepEquals(months[nov.Key], before) && JsonNode.DeepEquals(months[dec.Key], after),
            "financial data changed on the wire");
        var employee = months[dec.Key]!["employees"]![0]!;
        int Amount(JsonNode node, string field) => node[field]!.GetValue<int>();
        Check(Amount(employee["autoSalary"]!, "carryInAmount") == 450 &&
            Amount(employee["autoSalary"]!, "remainingAmount") == 670, "salary not carried exactly once");
        Check(Amount(employee["debt"]!, "openingDebtAmount") == 800 &&
            Amount(employee["debt"]!, "closingDebtAmount") == 700, "debt");
        var credit = months[dec.Key]!["employees"]![1]!["debt"]!;
        Check(Amount(credit, "openingCreditAmount") == 200 && Amount(credit, "closingCreditAmount") == 300,
            "credit");
        Check(Amount(months[nov.Key]!["cash"]!, "programCashBalanceMonth") == 600 &&
            Amount(months[dec.Key]!["cash"]!, "programCashBalanceMonth") == 495 &&
            Amount(months[nov.Key]!["cash"]!, "programCashlessBalanceMonth") == 112 &&
            Amount(months[dec.Key]!["cash"]!, "programCashlessBalanceMonth") == 123 &&
            Amount(server.Root["cash"]!, "programCashlessBalanceMonth") == 123, "cash and bank");
        Console.WriteLine("06:00 rollover on wire: salary 450 -> 670; loan 800 -> 700; credit 200 -> 300; cash 600 -> 495, bank 112 -> 123.");
    }

    private static async Task CheckVolume(string path)
    {
        string detail = new('X', 960000);
        var now = new DateTime(2026, 12, 1);
        var reports = Enumerable.Range(0, 18).ToDictionary(i => now.AddMonths(-i).ToString("yyyy-MM"),
            i => Report(now.AddMonths(-i).ToString("yyyy-MM")));
        foreach (var report in reports.Values) report["detail"] = detail;
        var current = reports["2026-12"];
        reports.Remove("2026-12");
        var server = new Server();
        var delivery = new Delivery(path);
        async Task Publish(int version)
        {
            delivery.Request("volume:one", version, true);
            Check(await delivery.PublishCapturedAsync(() => Capture(current, reports, version), server.Send, version),
                "large synthetic publication");
        }
        await Publish(1);
        int initial = server.Writes.Sum(w => w.Bytes), max = server.Writes.Max(w => w.Bytes);
        Check(server.Writes.Count == 18 && initial > 17000000 && max < 1000000, "history batch too large");
        current["cash"]!["income"] = 210;
        await Publish(2);
        int delta = server.Writes.Last().Bytes;
        Check(server.Writes.Count == 19 && delta < 350, "small delta not isolated");
        Console.WriteLine($"18 months: first {server.Writes[0].Bytes} B, initial {initial} B, max PATCH {max} B, edit {delta} B.");
    }
}
