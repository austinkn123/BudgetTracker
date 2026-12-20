using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Models.Analysis;

namespace BudgetTracker.Domain.Engines;

public class BudgetAnalysisEngine : IBudgetAnalysisEngine
{
    private const string Expense = "Expense";
    private const string Income = "Income";
    private const string CoreBucket = "Core";
    private const string BufferBucket = "Buffer";

    /// <summary>Spending is "off pace" once it drifts this far from elapsed time, in either direction.</summary>
    private const decimal PacingTolerance = 0.05m;

    private const int MinTrendMonths = 1;
    private const int MaxTrendMonths = 24;

    // Uncategorized transactions carry a null CategoryId. Grouping is done with LINQ
    // (ToLookup/GroupBy) rather than Dictionary throughout, because Dictionary rejects null keys.

    public PlanPerformance AnalyzeMonth(IReadOnlyList<Transaction> transactions, BudgetPlan plan, DateTime now)
    {
        // The analysed month is the one containing `now`, NOT plan.PlanMonth: a plan takes effect
        // in its month and governs every month after it until a newer plan supersedes it.
        var analyzedMonth = new DateTime(now.Year, now.Month, 1);

        var monthTxns = transactions
            .Where(t => t.OccurredAt.Year == analyzedMonth.Year && t.OccurredAt.Month == analyzedMonth.Month)
            .ToList();
        var monthExpenses = monthTxns.Where(t => t.TransactionType == Expense).ToList();

        // Planned side: expense lines only, split by category and by bucket.
        // Plan entries always carry a concrete category id (or none at all), so a Dictionary is safe here.
        var plannedByCategory = new Dictionary<int, decimal>();
        var bucketByCategory = new Dictionary<int, string>();
        // Core lines are bills. Billed is what one charges when it posts: the full Amount, so an annual bill counts
        // whole in the month it lands, where its MonthlyEquivalent is only the share set aside each month.
        var billedByCategory = new Dictionary<int, decimal>();
        var coreMonthlyByCategory = new Dictionary<int, decimal>();
        decimal plannedTotal = 0, plannedCore = 0, plannedBuffer = 0;
        // A line with no category (the guide's "Other / not sorted yet") is the plan for uncategorized spending.
        decimal plannedUncategorized = 0;
        foreach (var line in plan.Entries)
        {
            if (line.LineType != Expense) continue;

            plannedTotal += line.MonthlyEquivalent;
            if (line.Bucket == CoreBucket) plannedCore += line.MonthlyEquivalent;
            else plannedBuffer += line.MonthlyEquivalent;
            if (line.CategoryId is null) plannedUncategorized += line.MonthlyEquivalent;

            if (line.CategoryId is int categoryId)
            {
                plannedByCategory[categoryId] = plannedByCategory.GetValueOrDefault(categoryId) + line.MonthlyEquivalent;
                bucketByCategory[categoryId] = line.Bucket;
                if (line.Bucket == CoreBucket)
                {
                    billedByCategory[categoryId] = billedByCategory.GetValueOrDefault(categoryId) + line.Amount;
                    coreMonthlyByCategory[categoryId] = coreMonthlyByCategory.GetValueOrDefault(categoryId) + line.MonthlyEquivalent;
                }
            }
        }

        // Actual side. BUD-18: expense amounts arrive signed (outflows negative), so negate to get spend;
        // a refund is a positive Expense and nets against it.
        var actualByCategory = monthExpenses.ToLookup(t => t.CategoryId);

        decimal actualTotal = 0, actualCore = 0, actualBuffer = 0;
        foreach (var t in monthExpenses)
        {
            var spend = -t.Amount;
            actualTotal += spend;

            // Spend in a category the plan doesn't budget for falls back to Buffer.
            var bucket = t.CategoryId is int id ? bucketByCategory.GetValueOrDefault(id) : null;
            if (bucket == CoreBucket) actualCore += spend;
            else actualBuffer += spend;
        }

        var categoryIds = new HashSet<int?>(actualByCategory.Select(g => g.Key));
        foreach (var id in plannedByCategory.Keys) categoryIds.Add(id);
        if (plannedUncategorized > 0) categoryIds.Add(null);

        var byCategory = categoryIds
            .Select(id => new CategoryPerformance(
                id,
                id is int planned ? plannedByCategory.GetValueOrDefault(planned) : plannedUncategorized,
                actualByCategory[id].Sum(t => -t.Amount)))
            .ToList();

        var byBucket = new List<BucketPerformance>
        {
            new(CoreBucket, plannedCore, actualCore),
            new(BufferBucket, plannedBuffer, actualBuffer)
        };

        // Same split as actualCore: a category whose spend counts as Core is a bill.
        var bills = bucketByCategory
            .Where(c => c.Value == CoreBucket)
            .Select(c => new Bill(
                billedByCategory.GetValueOrDefault(c.Key),
                coreMonthlyByCategory.GetValueOrDefault(c.Key),
                actualByCategory[c.Key].Sum(t => -t.Amount)))
            .ToList();

        return new PlanPerformance(
            new AnalyzedPlan(plan.Id, plan.Name, plan.PlanMonth),
            analyzedMonth,
            ComputePacing(analyzedMonth, now, plannedTotal, actualTotal, plannedBuffer, actualBuffer, bills),
            byCategory,
            byBucket,
            monthTxns.Where(t => t.TransactionType == Income).Sum(t => t.Amount),
            actualTotal);
    }

    public IReadOnlyList<CategorySpend> SummarizeSpend(IReadOnlyList<CategoryTypeTotal> totals) =>
        // BUD-18: Expense sums arrive signed (outflows negative, refunds positive and already netted in), so negating
        // the sum gives net spend. Income and Transfer are not spending.
        totals
            .Where(t => t.TransactionType == Expense)
            .GroupBy(t => t.CategoryId)
            .Select(g => new CategorySpend(g.Key, -g.Sum(t => t.Amount)))
            .ToList();

    public IReadOnlyList<CategoryMonthSpend> SummarizeByMonth(
        IReadOnlyList<Transaction> transactions, DateTime now, int months, IEnumerable<int?>? seedCategoryIds = null)
    {
        if (months <= 0) return [];

        // Oldest -> newest, ending with the month containing `now`.
        var window = Enumerable.Range(1 - months, months)
            .Select(offset => new DateTime(now.Year, now.Month, 1).AddMonths(offset))
            .ToList();

        // Every category that appears anywhere (in the rows or the seeds) gets the full window, so trend series are
        // gap-free. Seeds go after the present categories so the output order is unchanged when they add nothing new.
        var byCategory = transactions.ToLookup(t => t.CategoryId);
        var categoryIds = byCategory.Select(g => g.Key).Concat(seedCategoryIds ?? []).Distinct();

        return categoryIds
            .SelectMany(categoryId =>
            {
                var byMonth = byCategory[categoryId].ToLookup(t => new DateTime(t.OccurredAt.Year, t.OccurredAt.Month, 1));
                return window.Select(month => new CategoryMonthSpend(
                    categoryId,
                    month,
                    byMonth[month].Where(t => t.TransactionType == Income).Sum(t => t.Amount),
                    byMonth[month].Where(t => t.TransactionType == Expense).Sum(t => -t.Amount)));
            })
            .ToList();
    }

    public DateTime TrendStart(DateTime now, int months) => new DateTime(now.Year, now.Month, 1).AddMonths(1 - months);

    public string? ValidateTrendMonths(int months) =>
        months is < MinTrendMonths or > MaxTrendMonths
            ? $"trendMonths must be between {MinTrendMonths} and {MaxTrendMonths}"
            : null;

    /// <summary>One bill category this month: what it charges when it posts, its monthly cost, and what has posted.</summary>
    private sealed record Bill(decimal Billed, decimal Monthly, decimal Actual);

    private static PeriodPacing ComputePacing(
        DateTime month, DateTime now, decimal plannedExpenses, decimal actualExpenses,
        decimal plannedBuffer, decimal actualBuffer, IReadOnlyList<Bill> bills)
    {
        // `month` always contains `now` (the caller derives one from the other), so day-of-month
        // IS days elapsed — no clamping needed.
        var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
        var daysElapsed = now.Day;
        var daysLeft = Math.Max(daysInMonth - daysElapsed, 0);

        var daysPct = (decimal)daysElapsed / daysInMonth;
        var spentPct = plannedExpenses > 0 ? actualExpenses / plannedExpenses : 0;

        // Where spending would be today on plan. A bill counts as on plan the day it posts, up to what it bills, and
        // anything past that is overspending. Only flexible money is expected to go evenly, day by day.
        var expectedToDate = bills.Sum(b => Math.Min(b.Actual, b.Billed)) + plannedBuffer * daysPct;
        var expectedPct = plannedExpenses > 0 ? expectedToDate / plannedExpenses : 0;

        // Measured against the flexible money, since that is what a fast pace uses up. Against the whole plan only
        // when nothing is flexible, so $100 too fast is 25% of a $400 buffer, not 3% of a plan that is mostly rent.
        var paceBase = plannedBuffer > 0 ? plannedBuffer : plannedExpenses;
        var pacingDelta = paceBase > 0 ? (actualExpenses - expectedToDate) / paceBase : 0;

        var status = pacingDelta <= -PacingTolerance ? PacingStatus.Ahead
            : pacingDelta >= PacingTolerance ? PacingStatus.Behind
            : PacingStatus.OnTrack;

        // Bills still to come at their monthly cost, and flexible spending at its run rate so far.
        // With no elapsed days there is no run rate to extrapolate from.
        var billsToCome = bills.Sum(b => Math.Max(b.Monthly - b.Actual, 0));
        var flexibleToCome = daysElapsed > 0 ? actualBuffer / daysElapsed * daysLeft : 0;
        var projectedEnd = actualExpenses + billsToCome + flexibleToCome;

        var remaining = plannedExpenses - actualExpenses;

        return new PeriodPacing(
            daysElapsed, daysInMonth, daysPct, spentPct, expectedPct, projectedEnd, pacingDelta, status,
            plannedExpenses, actualExpenses, remaining,
            daysLeft > 0 ? (remaining - billsToCome) / daysLeft : 0);
    }
}
