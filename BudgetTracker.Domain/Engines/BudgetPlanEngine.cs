using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Models;

namespace BudgetTracker.Domain.Engines;

public class BudgetPlanEngine : IBudgetPlanEngine
{
    /// <summary>The largest amount a plan holds, the same as the client's. Well inside the numeric(18,2) columns.</summary>
    private const decimal MaxAmount = 10_000_000m;

    /// <summary>Budget, dashboard and money map loads read every plan with every line, so both are capped.</summary>
    private const int MaxPlansPerUser = 100;

    /// <summary>Categories stop at 200, so this leaves room for a line per category plus uncategorized ones.</summary>
    private const int MaxEntriesPerPlan = 300;

    private static readonly HashSet<string> ValidLineTypes = ["Income", "Expense"];
    private static readonly HashSet<string> ValidBuckets = ["Core", "Buffer"];
    private static readonly HashSet<string> ValidCadences = ["Monthly", "Annual"];

    public string? ValidateBudgetPlan(BudgetPlan budgetPlan)
    {
        if (budgetPlan.UserId <= 0)
            return "A valid user is required";

        if (string.IsNullOrWhiteSpace(budgetPlan.Name))
            return "Plan name is required";

        if (budgetPlan.Name.Length > 100)
            return "Plan name must be 100 characters or fewer";

        if (budgetPlan.PlanMonth == default)
            return "Plan month is required";

        if (budgetPlan.NetIncomeMonthly < 0)
            return "Net income must be zero or greater";

        if (budgetPlan.NetIncomeMonthly > MaxAmount)
            return "Net income must be 10,000,000 or less";

        if (budgetPlan.Entries.Count > MaxEntriesPerPlan)
            return $"A plan can have up to {MaxEntriesPerPlan} lines";

        return ValidateEntries(budgetPlan.Entries);
    }

    public void NormalizeForPersistence(BudgetPlan budgetPlan)
    {
        budgetPlan.Name = budgetPlan.Name?.Trim() ?? string.Empty;
        budgetPlan.PlanMonth = new DateTime(budgetPlan.PlanMonth.Year, budgetPlan.PlanMonth.Month, 1);

        foreach (var entry in budgetPlan.Entries)
        {
            entry.LineType = NormalizeValue(entry.LineType, ValidLineTypes);
            entry.Bucket = NormalizeValue(entry.Bucket, ValidBuckets);
            entry.Cadence = NormalizeValue(entry.Cadence, ValidCadences);
            entry.MonthlyEquivalent = entry.Cadence == "Annual"
                ? Math.Round(entry.Amount / 12m, 2, MidpointRounding.AwayFromZero)
                : entry.Amount;
        }
    }

    /// <inheritdoc />
    public string? ValidateNameIsUnique(string name, IEnumerable<string> existingNames)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(existingNames);

        return existingNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
            ? DuplicateNameError(name)
            : null;
    }

    /// <inheritdoc />
    public string DuplicateNameError(string name) => $"A budget plan named \"{name}\" already exists for this month";

    /// <inheritdoc />
    public string? PlanLimitError(int existingCount) =>
        existingCount >= MaxPlansPerUser ? $"You can have up to {MaxPlansPerUser} budget plans. Delete one to add another." : null;

    private static string? ValidateEntries(IEnumerable<BudgetPlanEntry> entries)
    {
        var entryNumber = 0;
        foreach (var entry in entries)
        {
            entryNumber++;

            if (!ValidLineTypes.Contains(entry.LineType))
                return $"Entry {entryNumber}: line type must be Income or Expense";

            if (!ValidBuckets.Contains(entry.Bucket))
                return $"Entry {entryNumber}: bucket must be Core or Buffer";

            if (!ValidCadences.Contains(entry.Cadence))
                return $"Entry {entryNumber}: cadence must be Monthly or Annual";

            if (entry.Amount < 0)
                return $"Entry {entryNumber}: amount must be zero or greater";

            if (entry.Amount > MaxAmount)
                return $"Entry {entryNumber}: amount must be 10,000,000 or less";

            if (entry.MonthlyEquivalent < 0)
                return $"Entry {entryNumber}: monthly equivalent must be zero or greater";

            if (entry.CategoryId is <= 0)
                return $"Entry {entryNumber}: category ID must be greater than zero when provided";

            if (!string.IsNullOrEmpty(entry.Notes) && entry.Notes.Length > 500)
                return $"Entry {entryNumber}: notes must be 500 characters or fewer";
        }

        return null;
    }

    private static string NormalizeValue(string? value, HashSet<string> validValues)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        var canonical = validValues.FirstOrDefault(v => string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase));
        return canonical ?? trimmed;
    }

    /// <inheritdoc />
    public BudgetPlan? SelectEffectivePlan(IEnumerable<BudgetPlan> plans, DateTime month)
    {
        ArgumentNullException.ThrowIfNull(plans);

        return plans
            .Where(p => p.IsActive && p.PlanMonth <= month)
            .OrderByDescending(p => p.PlanMonth)
            .FirstOrDefault();
    }

    /// <inheritdoc />
    public IReadOnlyList<int> SelectPlansToDeactivate(IEnumerable<BudgetPlan> plans, int activateId, DateTime today)
    {
        ArgumentNullException.ThrowIfNull(plans);

        var list = plans as IReadOnlyCollection<BudgetPlan> ?? plans.ToList();
        if (list.FirstOrDefault(p => p.Id == activateId) is not { } activating)
            return [];

        return list
            .Where(p => p.IsActive && p.Id != activateId &&
                        (HasStarted(activating, today) ? HasStarted(p, today) : p.PlanMonth == activating.PlanMonth))
            .Select(p => p.Id)
            .ToList();
    }

    /// <summary>Whether the plan takes effect this month or earlier.</summary>
    private static bool HasStarted(BudgetPlan plan, DateTime today) => plan.PlanMonth <= today;

    /// <inheritdoc />
    public int? SelectPlanToActivateOnDelete(IEnumerable<BudgetPlan> plans, int deletingId, DateTime today)
    {
        ArgumentNullException.ThrowIfNull(plans);

        var list = plans as IReadOnlyCollection<BudgetPlan> ?? plans.ToList();
        var deleting = list.FirstOrDefault(p => p.Id == deletingId);
        if (deleting is not { IsActive: true })
            return null;

        var others = list.Where(p => p.Id != deletingId).ToList();
        if (others.Any(p => p.IsActive && HasStarted(p, today)))
            return null;

        return others
            .OrderByDescending(p => HasStarted(p, today))
            .ThenByDescending(p => p.PlanMonth)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault() is { IsActive: false } next ? next.Id : null;
    }
}
