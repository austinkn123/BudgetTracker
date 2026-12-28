using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Models.MoneyMap;

namespace BudgetTracker.Domain.Engines;

/// <summary>
/// Plan vs monthly averages, plus what is coming: lump-sum bills projected from when they were last paid, and the
/// months a biweekly paycheck lands three times.
/// </summary>
public class MoneyMapEngine : IMoneyMapEngine
{
    private const string Income = "Income";
    private const string Expense = "Expense";
    private const string Annual = "Annual";
    private const int MaxMonths = 24;
    private const int TopPayeeCount = 3;
    private const int BiweeklyDays = 14;
    private const int RecentPaychecks = 6;
    private const string ExtraPaycheckLabel = "Extra paycheck";
    private const string Uncategorized = "Uncategorized";

    /// <summary>A plan line with no category: the budget guide's line for spending that isn't sorted yet.</summary>
    private const string UnsortedPlanLine = "Other / not sorted yet";

    // A payment is the bill itself, not a fee or top-up, when it is at least this share of the plan's yearly amount.
    private const decimal BillShareOfAnnual = 0.25m;

    // Payments this close together are parts of one bill, not two months' bills.
    private const int SameBillDays = 14;

    // This far apart, two payments to one payee are the same yearly bill, the later one paid up to a month early.
    private const int AlmostAYearDays = 330;
    private const decimal SimilarAmountShare = 0.25m;

    // A shorter cycle may cost this much more than the plan's yearly amount, as after a price rise.
    private const decimal MaxCycleCostOverAnnual = 1.5m;

    // One month is here so that parts paid a month or two apart aren't read as quarterly. It is never itself projected: a
    // payment large enough to be a bill would cost three times the plan's yearly amount.
    private static readonly int[] BillingPeriods = [1, 3, 6, 12];

    /// <inheritdoc />
    public Result<MoneyMap> Build(
        IEnumerable<BudgetPlan> plans, IReadOnlyList<Transaction> transactions, IEnumerable<Category> categories, DateTime today, int months,
        DateTime? historyStart)
    {
        ArgumentNullException.ThrowIfNull(plans);
        ArgumentNullException.ThrowIfNull(transactions);
        ArgumentNullException.ThrowIfNull(categories);

        if (ValidateMonths(months) is string error)
            return Result<MoneyMap>.Failure(error);

        today = today.Date;
        var (from, divisor) = AveragingWindow(historyStart, today, months);
        var plan = EffectivePlan(plans, today);
        var names = categories.ToDictionary(c => c.Id, c => c.Name);
        var window = transactions.Where(t => t.OccurredAt.Date >= from && t.OccurredAt.Date <= today).ToList();
        var spend = window.Where(t => t.TransactionType == Expense).ToList();

        var upcoming = plan is null
            ? []
            : ProjectBills(plan, transactions, names, today).Concat(ProjectExtraPaychecks(plan, transactions, today)).OrderBy(u => u.Date).ToList();

        return Result<MoneyMap>.Success(new MoneyMap(
            plan?.Name,
            from,
            today,
            months,
            plan?.NetIncomeMonthly ?? 0m,
            Round(window.Where(t => t.TransactionType == Income).Sum(t => t.Amount) / divisor),
            BuildLines(plan, spend, names, divisor),
            upcoming,
            divisor,
            // Kept apart from Lines, which drop a category that nets to zero or less: unsorted paybacks larger than
            // unsorted spending would otherwise vanish without a trace.
            Average(spend.Where(t => t.CategoryId is null).ToList(), divisor)));
    }

    /// <summary>
    /// Where the window starts and how many months it divides by: the whole window, or, when the history starts inside
    /// it, the most whole months back from today that the history covers. A bill or paycheck lands once in each whole
    /// month, so the oldest part-month is left out: dividing by its fraction counted four rents over 3.3 months (QA M2).
    /// Under one whole month, the history is shown as one month as it is rather than multiplied up.
    /// </summary>
    private static (DateTime From, int Months) AveragingWindow(DateTime? historyStart, DateTime today, int months)
    {
        var full = WindowStart(today, months);
        if (historyStart?.Date is not DateTime start || start <= full)
            return (full, months);

        for (var whole = months - 1; whole >= 1; whole--)
        {
            if (WindowStart(today, whole) >= start)
                return (WindowStart(today, whole), whole);
        }

        return (full, 1);
    }

    /// <inheritdoc />
    public Result<MoneyMapHistory> DescribeHistory(IEnumerable<BudgetPlan> plans, DateTime today, int months)
    {
        ArgumentNullException.ThrowIfNull(plans);

        if (ValidateMonths(months) is string error)
            return Result<MoneyMapHistory>.Failure(error);

        today = today.Date;
        var windowStart = WindowStart(today, months);
        var billLookback = BillLookbackStart(today);
        var payCategories = EffectivePlan(plans, today)?.Entries
            .Where(e => e.LineType == Income && e.CategoryId is not null)
            .Select(e => e.CategoryId!.Value)
            .ToHashSet() ?? [];

        return Result<MoneyMapHistory>.Success(new MoneyMapHistory(
            windowStart < billLookback ? windowStart : billLookback, payCategories, RecentPaychecks));
    }

    /// <inheritdoc />
    public decimal PaycheckFloor(decimal latestPay) => Floor(latestPay);

    /// <summary>A paycheck is at least half the latest one, so a refund or small deposit in between doesn't count.</summary>
    private static decimal Floor(decimal latestPay) => latestPay / 2;

    private static string? ValidateMonths(int months) =>
        months is < 1 or > MaxMonths ? $"months must be between 1 and {MaxMonths}" : null;

    /// <summary>
    /// The first day of the <paramref name="months"/> months ending today (Dec 3 for 12 months to Dec 2). Rolling, not
    /// from the 1st: a window from the 1st holds only a few days of its newest month early in a month, yet still divides
    /// by the full month count, so every average dipped on the 1st and recovered by the 30th.
    /// </summary>
    private static DateTime WindowStart(DateTime today, int months) => today.AddMonths(-months).AddDays(1);

    /// <summary>The bill projection reads payments dated after this day; fetching from it is inclusive and harmless.</summary>
    private static DateTime BillLookbackStart(DateTime today) => today.AddMonths(-12);

    /// <summary>
    /// The newest active plan dated on or before <paramref name="today"/>: the same rule as
    /// <see cref="BudgetPlanEngine.SelectEffectivePlan"/>, so a plan made ahead for next month doesn't take over this
    /// month's map while the Dashboard still shows the current one.
    /// </summary>
    private static BudgetPlan? EffectivePlan(IEnumerable<BudgetPlan> plans, DateTime today) =>
        plans.Where(p => p.IsActive && p.PlanMonth <= today).OrderByDescending(p => p.PlanMonth).FirstOrDefault();

    /// <summary>
    /// Plan lines in plan order, then unplanned spend largest first. A category in several plan lines is one line. A plan
    /// line with no category is the plan for unsorted spending, so it is measured against that (QA M4: it was dropped,
    /// leaving its amount out of every total built from these lines).
    /// </summary>
    private static List<MoneyMapLine> BuildLines(BudgetPlan? plan, List<Transaction> spend, Dictionary<int, string> names, decimal months)
    {
        var rowsByCategory = spend.ToLookup(t => t.CategoryId);
        var planned = (plan?.Entries ?? [])
            .Where(e => e.LineType == Expense)
            .OrderBy(e => e.SortOrder)
            .GroupBy(e => e.CategoryId)
            .Select(g =>
            {
                var first = g.First();
                var rows = rowsByCategory[g.Key].ToList();
                return new MoneyMapLine(g.Key, g.Key is int id ? NameOf(id, names) : UnsortedPlanLine, first.Bucket, first.Cadence,
                    g.Sum(e => e.MonthlyEquivalent), Average(rows, months), TopPayees(rows), first.Notes);
            })
            .ToList();

        var plannedIds = planned.Select(l => l.CategoryId).ToHashSet();
        var unplanned = rowsByCategory
            .Where(g => !plannedIds.Contains(g.Key))
            .Select(g => new MoneyMapLine(g.Key, g.Key is int id ? NameOf(id, names) : Uncategorized, null, null, 0m,
                Average(g.ToList(), months), TopPayees(g.ToList()), null))
            .Where(l => l.ActualMonthly > 0)
            .OrderByDescending(l => l.ActualMonthly);

        return [.. planned, .. unplanned];
    }

    /// <summary>
    /// Each Annual plan line's bill, from its payments in the last 12 months. Two payments about six (or three) months
    /// apart make a shorter cycle billed at the latest amount, as when switching to a 6-month car policy, unless that
    /// would cost far more than the plan's yearly amount: then they are one yearly bill in parts. Any other payment recurs
    /// a year later.
    /// </summary>
    private static IEnumerable<UpcomingItem> ProjectBills(BudgetPlan plan, IReadOnlyList<Transaction> transactions, Dictionary<int, string> names, DateTime today)
    {
        var yearAgo = BillLookbackStart(today);
        var horizon = today.AddMonths(12);

        foreach (var entry in plan.Entries.Where(e => e.LineType == Expense && e.Cadence == Annual && e.CategoryId is not null))
        {
            var payments = transactions
                .Where(t => t.TransactionType == Expense && t.CategoryId == entry.CategoryId &&
                            t.OccurredAt.Date > yearAgo && t.OccurredAt.Date <= today && -t.Amount >= entry.Amount * BillShareOfAnnual)
                .OrderBy(t => t.OccurredAt)
                .ToList();
            payments = payments.Where(p => !payments.Exists(later => IsNextYearsPayment(p, later))).ToList();
            if (payments.Count == 0)
                continue;

            var bills = GroupIntoBills(payments);
            var last = bills[^1];
            var period = bills.Count >= 2 ? BillingPeriod(bills[^2].Date, last.Date) : 12;
            var isShorterCycle = period < 12 && last.Amount * (12 / period) <= entry.Amount * MaxCycleCostOverAnnual;
            var due = isShorterCycle
                ? Enumerable.Range(1, 12 / period).Select(k => (Date: last.Date.AddMonths(k * period), last.Amount))
                : payments.Select(p => (Date: p.OccurredAt.Date.AddMonths(12), Amount: -p.Amount));

            foreach (var (date, amount) in due.Where(d => d.Date > today && d.Date <= horizon))
                yield return new UpcomingItem(date, NameOf(entry.CategoryId!.Value, names), amount, UpcomingKind.Bill);
        }
    }

    /// <summary>
    /// Whether <paramref name="later"/> is the same yearly bill as <paramref name="earlier"/>, paid a little early, so
    /// both fall in one 12-month lookback. The payee tells them apart; without one on both, a similar amount does.
    /// </summary>
    private static bool IsNextYearsPayment(Transaction earlier, Transaction later)
    {
        if ((later.OccurredAt.Date - earlier.OccurredAt.Date).Days < AlmostAYearDays)
            return false;

        return string.IsNullOrWhiteSpace(earlier.Payee) || string.IsNullOrWhiteSpace(later.Payee)
            ? Math.Abs(later.Amount - earlier.Amount) <= Math.Abs(earlier.Amount) * SimilarAmountShare
            : string.Equals(earlier.Payee.Trim(), later.Payee.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Payments in date order, those within about two weeks of the one before joined into one bill.</summary>
    private static List<(DateTime Date, decimal Amount)> GroupIntoBills(List<Transaction> payments)
    {
        var bills = new List<(DateTime Date, decimal Amount)>();
        for (var i = 0; i < payments.Count; i++)
        {
            var isSameBill = i > 0 && (payments[i].OccurredAt.Date - payments[i - 1].OccurredAt.Date).Days <= SameBillDays;
            if (isSameBill)
                bills[^1] = bills[^1] with { Amount = bills[^1].Amount - payments[i].Amount };
            else
                bills.Add((payments[i].OccurredAt.Date, -payments[i].Amount));
        }
        return bills;
    }

    /// <summary>
    /// For biweekly pay, the months ahead whose third payday is still to come. Pay is the plan's income categories; the
    /// paycheck before the latest is the next-newest one at least half its size, so a refund in between doesn't count.
    /// Each extra paycheck is the lower median of the recent ones, so a one-off bump (a reimbursement, a bonus) is not
    /// projected forward and a budget never counts on more than the usual check.
    /// </summary>
    private static IEnumerable<UpcomingItem> ProjectExtraPaychecks(BudgetPlan plan, IReadOnlyList<Transaction> transactions, DateTime today)
    {
        var incomeCategories = plan.Entries
            .Where(e => e.LineType == Income && e.CategoryId is not null)
            .Select(e => e.CategoryId!.Value)
            .ToHashSet();
        var pay = transactions
            .Where(t => t.TransactionType == Income && t.CategoryId is int id && incomeCategories.Contains(id) && t.OccurredAt.Date <= today)
            .OrderByDescending(t => t.OccurredAt)
            .ThenByDescending(t => t.Id)
            .ToList();
        if (pay.Count < 2)
            return [];

        var latest = pay[0];
        var floor = Floor(latest.Amount);
        var paychecks = pay.Where(t => t.Amount >= floor).Take(RecentPaychecks).ToList();
        if (paychecks.Count < 2 || Math.Abs((latest.OccurredAt.Date - paychecks[1].OccurredAt.Date).Days - BiweeklyDays) > 1)
            return [];

        // ponytail: after a raise the median lags until the new amount is the majority of the last few checks.
        var amounts = paychecks.Select(t => t.Amount).Order().ToList();
        var usual = amounts[(amounts.Count - 1) / 2];

        // Start a few paydays back so a month already under way counts the ones it has had.
        var horizon = today.AddMonths(12);
        var paydays = new List<DateTime>();
        for (var day = latest.OccurredAt.Date.AddDays(-3 * BiweeklyDays); day <= horizon; day = day.AddDays(BiweeklyDays))
            paydays.Add(day);

        return paydays
            .GroupBy(d => (d.Year, d.Month))
            .Where(g => g.Count() >= 3 && g.ElementAt(2) > today)
            .Select(g => new UpcomingItem(g.ElementAt(2), ExtraPaycheckLabel, usual, UpcomingKind.ExtraPaycheck))
            .ToList();
    }

    /// <summary>Calendar months between two payments, snapped to the nearest common billing period.</summary>
    private static int BillingPeriod(DateTime earlier, DateTime later)
    {
        var months = (later.Year - earlier.Year) * 12 + later.Month - earlier.Month;
        return BillingPeriods.MinBy(p => Math.Abs(p - months));
    }

    private static decimal Average(List<Transaction> rows, decimal months) => Round(-rows.Sum(t => t.Amount) / months);

    private static IReadOnlyList<string> TopPayees(List<Transaction> rows) => rows
        .Where(t => !string.IsNullOrWhiteSpace(t.Payee))
        .GroupBy(t => t.Payee!)
        .Select(g => (Payee: g.Key, Spend: -g.Sum(t => t.Amount)))
        .Where(p => p.Spend > 0)
        .OrderByDescending(p => p.Spend)
        .Take(TopPayeeCount)
        .Select(p => p.Payee)
        .ToList();

    private static string NameOf(int categoryId, Dictionary<int, string> names) =>
        names.GetValueOrDefault(categoryId) ?? $"Category {categoryId}";

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
