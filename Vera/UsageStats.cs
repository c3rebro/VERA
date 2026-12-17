using System.Globalization;

/// <summary>Turns the token ledger into the overview shown on the "Usage & cost" tab. Money is an ESTIMATE at configured list prices.</summary>
public static class UsageStats
{
    private static double? Cost(UsageRow r, Dictionary<string, ModelPrice> prices)
    {
        // A variant name with a suffix such as "-zdr" (zero data retention) is priced like the model it wraps.
        var key = r.Model.EndsWith("-zdr", StringComparison.OrdinalIgnoreCase) ? r.Model[..^4] : r.Model;
        if (!prices.TryGetValue(key, out var p)) return null;
        var cacheRead = p.CacheRead ?? p.Input * 0.10;
        var cacheWrite = p.CacheWrite ?? p.Input * 1.25;
        return (r.InputTokens * p.Input + r.OutputTokens * p.Output + r.CacheReadTokens * cacheRead + r.CacheWriteTokens * cacheWrite) / 1_000_000.0;
    }

    private static object Sum(List<(UsageRow r, double? cost)> items)
    {
        var n = items.Count;
        long fresh = items.Sum(i => i.r.InputTokens), read = items.Sum(i => i.r.CacheReadTokens), write = items.Sum(i => i.r.CacheWriteTokens);
        long output = items.Sum(i => i.r.OutputTokens);
        var cost = items.Sum(i => i.cost ?? 0);
        return new
        {
            calls = n,
            inputTokens = fresh + read + write, cacheRead = read, cacheWrite = write, outputTokens = output,
            estCost = cost,
            unpricedCalls = items.Count(i => i.cost is null),
            avgInput = n == 0 ? 0 : (fresh + read + write) / (double)n,
            avgOutput = n == 0 ? 0 : output / (double)n,
            avgSeconds = n == 0 ? 0 : items.Average(i => i.r.Millis) / 1000.0,
            avgCost = n == 0 ? 0 : cost / n
        };
    }

    /// <summary>Average spend per analysis call (one call per mail and run; retries are rare). Used to estimate what a rule saves.</summary>
    public static double AnalysisCostPerMail(List<UsageRow> rows, Dictionary<string, ModelPrice> prices)
    {
        var calls = rows.Where(r => r.Purpose == "analysis").ToList();
        return calls.Count == 0 ? 0 : calls.Sum(r => Cost(r, prices) ?? 0) / calls.Count;
    }

    /// <summary>Estimated spend of all calls between two moments (UTC, ISO 8601): what one morning run cost.</summary>
    public static double CostBetween(List<UsageRow> rows, Dictionary<string, ModelPrice> prices, string fromUtc, string? toUtc)
    {
        static DateTime Parse(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
        var from = Parse(fromUtc);
        var to = toUtc is null ? DateTime.UtcNow : Parse(toUtc).AddSeconds(1);   // the run's own timestamps are rounded to whole seconds
        return rows.Where(r => { var at = Parse(r.At); return at >= from.AddSeconds(-1) && at <= to; }).Sum(r => Cost(r, prices) ?? 0);
    }

    /// <summary>Average cost of a report whose reference starts with the given period ("daily", "weekly"), or null if none was written yet.</summary>
    public static double? AverageReportCost(List<UsageRow> rows, Dictionary<string, ModelPrice> prices, string period)
    {
        var reports = rows.Where(r => r.Purpose == "report" && r.Reference?.StartsWith(period) == true).ToList();
        return reports.Count == 0 ? null : reports.Sum(r => Cost(r, prices) ?? 0) / reports.Count;
    }

    private static string LocalDay(string utcIso) =>
        DateTime.Parse(utcIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime().ToString("yyyy-MM-dd");

    public static object Summarize(List<UsageRow> rows, Dictionary<string, ModelPrice> prices, int ruleMails = 0)
    {
        var items = rows.Select(r => (r, cost: Cost(r, prices))).ToList();

        var analysis = items.Where(i => i.r.Purpose == "analysis").ToList();
        var reports = items.Where(i => i.r.Purpose == "report").ToList();
        double Avg(IEnumerable<(UsageRow r, double? cost)> g)
        {
            var l = g.ToList();
            return l.Count == 0 ? 0 : l.Sum(i => i.cost ?? 0) / l.Count;
        }
        // Cost per mail = all analysis spend / analysis calls. (Dividing by distinct mails overstated it once a mail was analyzed
        // in several runs.) Named "distinctMails" for the code below; it is the number of analysis calls.
        var distinctMails = analysis.Count;

        return new
        {
            currency = "USD",
            note = "Estimate at the list prices configured under Pricing:Models. Your gateway or contract may bill differently.",
            since = rows.Count == 0 ? null : LocalDay(rows[0].At),
            totals = Sum(items),
            fastRules = new { mails = ruleMails, estSaved = ruleMails * (analysis.Count == 0 ? 0.0 : analysis.Sum(i => i.cost ?? 0) / analysis.Count) },
            byPurpose = items.GroupBy(i => i.r.Purpose).Select(g => new { purpose = g.Key, s = Sum(g.ToList()) }).ToList(),
            byModel = items.GroupBy(i => i.r.Model).Select(g => new { model = g.Key, s = Sum(g.ToList()) }).ToList(),
            byDay = items.GroupBy(i => LocalDay(i.r.At)).OrderByDescending(g => g.Key).Take(14)
                .Select(g => new { day = g.Key, s = Sum(g.ToList()) }).ToList(),
            averages = new
            {
                perMail = distinctMails == 0 ? (double?)null : analysis.Sum(i => i.cost ?? 0) / distinctMails,
                mailsMeasured = distinctMails,
                perDailyReport = reports.Any(i => i.r.Reference?.StartsWith("daily") == true)
                    ? Avg(reports.Where(i => i.r.Reference?.StartsWith("daily") == true)) : (double?)null,
                perWeeklyReport = reports.Any(i => i.r.Reference?.StartsWith("weekly") == true)
                    ? Avg(reports.Where(i => i.r.Reference?.StartsWith("weekly") == true)) : (double?)null,
                perReport = reports.Count == 0 ? (double?)null : Avg(reports)
            },
            recent = items.TakeLast(15).Reverse().Select(i => new
            {
                at = DateTime.Parse(i.r.At, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime().ToString("MM-dd HH:mm:ss"),
                purpose = i.r.Purpose, reference = i.r.Reference, model = i.r.Model,
                inputTokens = i.r.InputTokens + i.r.CacheReadTokens + i.r.CacheWriteTokens, outputTokens = i.r.OutputTokens,
                seconds = i.r.Millis / 1000.0, cost = i.cost
            }).ToList(),
            prices = prices.Select(kv => new
            {
                model = kv.Key, input = kv.Value.Input, output = kv.Value.Output,
                cacheRead = kv.Value.CacheRead ?? kv.Value.Input * 0.10, cacheWrite = kv.Value.CacheWrite ?? kv.Value.Input * 1.25
            }).ToList()
        };
    }
}
