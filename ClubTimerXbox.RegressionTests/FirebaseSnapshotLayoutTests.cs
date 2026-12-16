using System.Text.Json;
using System.Text.Json.Nodes;
using ClubTimerXbox.Services;

internal static class FirebaseSnapshotLayoutTests
{
    public static void Run()
    {
        int assertions = 0;
        void Check(bool valid, string detail)
        {
            if (!valid) throw new InvalidOperationException("Snapshot monthly layout: " + detail);
            assertions++;
        }

        var original = JsonNode.Parse("""
            {
              "places":[{"paused":true}],
              "cash":{"carriedBalance":55},
              "employees":[{"employeeId":"test","pinCode":"fixture-pin"}],
              "reportsByMonth":{
                "2026-10":{"employees":[{"employeeId":"test","pinCode":"fixture-pin","owed":55}],"games":80},
                "2026-11":{"games":90},
                "2026-12":{"games":100}
              }
            }
            """)!.AsObject();
        var preserved = original.DeepClone();
        var split = FirebaseSnapshotLayout.SeparateMonths(original, "2026-12");
        Check(JsonNode.DeepEquals(original, preserved), "does not modify legacy document");
        var currentReports = split.Current["reportsByMonth"]!.AsObject();
        Check(currentReports.Count == 1 && JsonNode.DeepEquals(currentReports["2026-12"],
            original["reportsByMonth"]!["2026-12"]), "current retains the current month report only");
        Check(JsonNode.DeepEquals(split.Current["cash"], original["cash"]) &&
            JsonNode.DeepEquals(split.Current["places"], original["places"]) &&
            JsonNode.DeepEquals(split.Current["employees"], original["employees"]),
            "carryover, runtime state and roster remain intact");
        Check(split.HistoricalCandidates.Keys.SequenceEqual(["2026-10", "2026-11"]),
            "past month reports independently addressable");
        var octEmployee = split.HistoricalCandidates["2026-10"]["employees"]![0]!;
        Check(octEmployee["pinCode"] is null && octEmployee["owed"]!.GetValue<int>() == 55 &&
            octEmployee["employeeId"]!.GetValue<string>() == "test" &&
            split.HistoricalCandidates["2026-10"]["games"]!.GetValue<int>() == 80,
            "month candidate omits access code and preserves financial values and identity");
        Check(Throws(() => FirebaseSnapshotLayout.SeparateMonths(original, "2026-09")),
            "refuses partial split if the current month is missing");
        var future = (JsonObject)original.DeepClone();
        future["reportsByMonth"]!["2027-01"] = new JsonObject();
        Check(Throws(() => FirebaseSnapshotLayout.SeparateMonths(future, "2026-12")),
            "does not silently archive a future period");

        var previous = JsonNode.Parse("""{"reportsByMonth":{"2026-11":{"games":1}},"cash":{"amount":1}}""")!.AsObject();
        var next = JsonNode.Parse("""{"reportsByMonth":{"2026-11":{"games":2}},"cash":{"amount":3},"private/key":{"note":"\u0410\u0431"}}""")!.AsObject();
        var delta = FirebaseSnapshotDelivery.PreparePatch(previous, next, 10000, 1);
        var sizes = delta.SectionBytes;
        Check(sizes.Values.Sum() == delta.Utf8.Length && sizes["reportsByMonth"] > 0 &&
            sizes["cash"] > 0 && sizes["other"] > 0 && sizes["envelope"] > 0,
            "byte counts include nested slash keys and UTF-8, total matches exactly");
        Check(!JsonSerializer.Serialize(sizes).Contains("private", StringComparison.Ordinal),
            "diagnostics do not retain arbitrary paths or any values");
        var idle = FirebaseSnapshotDelivery.PreparePatch(next, next, 20000, delta.Revision);
        Check(idle.Utf8.Length == 0 && idle.SectionBytes.Count == 0, "unchanged state gains no payload");

        var reportMap = new JsonObject();
        string syntheticDetail = new('a', 960_000);
        for (int i = 0; i < 18; i++)
        {
            string monthKey = new DateTime(2026, 12, 1).AddMonths(-i).ToString("yyyy-MM");
            reportMap.Add(monthKey, new JsonObject { ["fixtureDetail"] = syntheticDetail });
        }
        var synthetic = new JsonObject { ["reportsByMonth"] = reportMap };
        var separated = FirebaseSnapshotLayout.SeparateMonths(synthetic, "2026-12");
        var full = FirebaseSnapshotDelivery.PreparePatch(null, synthetic, 20000, 0);
        var currentOnly = FirebaseSnapshotDelivery.PreparePatch(null, separated.Current, 20000, 0);
        Check(full.SectionBytes["reportsByMonth"] > 17_000_000 && currentOnly.Utf8.Length < 1_000_000 &&
            separated.HistoricalCandidates.Count == 17, "18-month fixture separates without losing reports");
        Console.WriteLine($"Snapshot layout: {assertions} checks. Synthetic initial bytes: legacy {full.Utf8.Length}, " +
            $"current-only {currentOnly.Utf8.Length}; archive candidates {separated.HistoricalCandidates.Count}. No Firebase I/O.");
    }

    private static bool Throws(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return true; }
        return false;
    }
}
