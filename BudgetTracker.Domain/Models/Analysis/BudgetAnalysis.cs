namespace BudgetTracker.Domain.Models.Analysis;

/// <summary>
/// A complete numeric analysis of a user's budget. Deliberately carries no presentation
/// decisions — nothing here is ordered, truncated, labelled, or formatted. Callers select
/// what to display. A null <see cref="CategoryId"/> means "uncategorized".
/// </summary>
public record BudgetAnalysis(
    PlanPerformance? PlanMonth,
    IReadOnlyList<CategorySpend> WindowSpend,
    IReadOnlyList<CategoryMonthSpend> MonthlyTrend);

/// <summary>
/// Performance of the governing plan against actuals for ONE month.
///
/// <paramref name="AnalyzedMonth"/> is the month the figures describe; <c>Plan.PlanMonth</c> is the
/// month that plan took effect. They differ whenever a plan rolls forward past its own month.
/// </summary>
public record PlanPerformance(
    AnalyzedPlan Plan,
    DateTime AnalyzedMonth,
    PeriodPacing Pacing,
    IReadOnlyList<CategoryPerformance> ByCategory,
    IReadOnlyList<BucketPerformance> ByBucket,
    decimal Income,
    decimal Expenses);

/// <summary>The plan in force. <paramref name="PlanMonth"/> is the month it TOOK EFFECT.</summary>
public record AnalyzedPlan(int Id, string Name, DateTime PlanMonth);

/// <summary>
/// How spending is tracking against the plan relative to how much of the month has passed. Bills (Core lines) don't
/// pace: one counts as on plan when it posts, up to what it bills. Only flexible (Buffer) money is expected to go
/// evenly through the month, so rent on the 3rd isn't a fast pace and an unpaid bill isn't a slow one.
/// </summary>
/// <param name="SpentPct">Actual over planned expenses; 0 when nothing is planned.</param>
/// <param name="ExpectedPct">
/// Where <paramref name="SpentPct"/> would be today if spending were on plan: bills posted so far (up to what they
/// bill) plus flexible money spread evenly to today, over planned expenses. Can pass 1 in the month an annual bill
/// posts.
/// </param>
/// <param name="ProjectedEnd">Month-end spending if bills still to come post at their monthly cost and flexible
/// spending keeps its pace.</param>
/// <param name="PacingDelta">
/// How far spending is above (positive) or below (negative) where it would be today, as a share of the flexible
/// money, since that is what a fast pace uses up. Measured against the whole plan when nothing is flexible, and 0
/// when nothing is planned.
/// </param>
/// <param name="PerDiemToStay">What can go on flexible spending each remaining day and stay on plan, once bills still
/// to come are set aside.</param>
public record PeriodPacing(
    int DaysElapsed,
    int DaysInMonth,
    decimal DaysPct,
    decimal SpentPct,
    decimal ExpectedPct,
    decimal ProjectedEnd,
    decimal PacingDelta,
    PacingStatus Status,
    decimal PlannedExpenses,
    decimal ActualExpenses,
    decimal Remaining,
    decimal PerDiemToStay);

public record CategoryPerformance(int? CategoryId, decimal Planned, decimal Actual)
{
    /// <summary>Positive when actual spend has exceeded the planned amount.</summary>
    public decimal OverBy => Actual - Planned;
}

public record BucketPerformance(string Bucket, decimal Planned, decimal Actual);

/// <summary>Net expense (outflows minus refunds) for one category over the requested window.</summary>
public record CategorySpend(int? CategoryId, decimal Amount);

/// <summary>One category's income/expense totals for a single calendar month.</summary>
public record CategoryMonthSpend(int? CategoryId, DateTime Month, decimal Income, decimal Expenses);

public enum PacingStatus
{
    Ahead,
    OnTrack,
    Behind
}
