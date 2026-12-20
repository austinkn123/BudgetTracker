namespace BudgetTracker.Domain.Models.MoneyMap;

/// <summary>
/// Where a normal month's pay goes: the newest active plan beside what was actually spent, per category, plus the
/// lump-sum bills and extra paychecks ahead.
/// </summary>
/// <param name="PlanName">The newest active plan, or null when the user has none.</param>
/// <param name="From">First day of the window the actuals average over: the same day <paramref name="MonthsAveraged"/>
/// months ago, plus one.</param>
/// <param name="To">Last day of the window (today).</param>
/// <param name="Months">Months in the window, which ends today.</param>
/// <param name="PlannedIncomeMonthly">A normal month's pay, per the plan.</param>
/// <param name="ActualIncomeMonthly">Income that actually landed, averaged over the window.</param>
/// <param name="MonthsAveraged">
/// How many months every actual is divided by: <paramref name="Months"/>, or, when the history starts inside the
/// window, the whole months back from today that it covers. Always a whole number, never below 1.
/// </param>
/// <param name="UnsortedNetMonthly">
/// Net spend with no category, averaged like the lines and signed: negative when more came back unsorted (a friend's
/// Zelle payback) than went out. The Uncategorized line only appears while this is above zero.
/// </param>
public record MoneyMap(
    string? PlanName,
    DateTime From,
    DateTime To,
    int Months,
    decimal PlannedIncomeMonthly,
    decimal ActualIncomeMonthly,
    IReadOnlyList<MoneyMapLine> Lines,
    IReadOnlyList<UpcomingItem> Upcoming,
    decimal? MonthsAveraged = null,
    decimal? UnsortedNetMonthly = null);

/// <summary>
/// One plan line or spending category. Unplanned spending has a null <paramref name="Bucket"/>; uncategorized spending
/// also has a null <paramref name="CategoryId"/>.
/// </summary>
/// <param name="Bucket">Core (must-pay) or Buffer (flexible), from the plan.</param>
/// <param name="Cadence">Monthly or Annual, from the plan; Annual lines are lump-sum bills set aside monthly.</param>
/// <param name="PlanMonthly">Monthly equivalent planned; 0 when unplanned.</param>
/// <param name="ActualMonthly">Net spend over the window divided by the months averaged; refunds net against it.</param>
/// <param name="TopPayees">The biggest payees by spend in the window, largest first, at most three.</param>
public record MoneyMapLine(
    int? CategoryId,
    string Name,
    string? Bucket,
    string? Cadence,
    decimal PlanMonthly,
    decimal ActualMonthly,
    IReadOnlyList<string> TopPayees,
    string? Notes);

public enum UpcomingKind
{
    /// <summary>A lump-sum bill projected from when it was last paid.</summary>
    Bill,

    /// <summary>A third paycheck in one calendar month (biweekly pay).</summary>
    ExtraPaycheck
}

/// <summary>Something due or arriving in the next 12 months.</summary>
public record UpcomingItem(DateTime Date, string Label, decimal Amount, UpcomingKind Kind);

/// <summary>
/// What ledger history <c>IMoneyMapEngine.Build</c> reads, so the caller can fetch just that.
/// </summary>
/// <param name="From">First day of the history the averages and bill projections read (inclusive).</param>
/// <param name="PayCategoryIds">The governing plan's income categories; the paycheck projection may look further back in these.</param>
/// <param name="RecentPaychecks">How many qualifying paychecks the projection reads, newest first.</param>
public record MoneyMapHistory(DateTime From, IReadOnlyCollection<int> PayCategoryIds, int RecentPaychecks);
