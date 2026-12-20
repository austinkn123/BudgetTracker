using BudgetTracker.Domain.Models;

namespace BudgetTracker.Domain.Interfaces.Engines;

public interface IBudgetPlanEngine
{
    string? ValidateBudgetPlan(BudgetPlan budgetPlan);
    void NormalizeForPersistence(BudgetPlan budgetPlan);

    /// <summary>
    /// Checks that <paramref name="name"/> does not match any of the user's other plan names for the same month,
    /// ignoring case, mirroring the unique index on ("UserId", "PlanMonth", lower("Name")).
    /// </summary>
    /// <param name="name">The candidate plan name.</param>
    /// <param name="existingNames">Names of the user's other plans for the same month (excluding the one being updated).</param>
    /// <returns>An error message when the name is taken; otherwise null.</returns>
    string? ValidateNameIsUnique(string name, IEnumerable<string> existingNames);

    /// <summary>The message shown when <paramref name="name"/> is already taken, used when the database catches a race.</summary>
    /// <param name="name">The candidate plan name.</param>
    /// <returns>The same message <see cref="ValidateNameIsUnique"/> returns for a taken name.</returns>
    string DuplicateNameError(string name);

    /// <summary>
    /// Plans roll forward: PlanMonth is the month a plan takes effect, so the plan governing <paramref name="month"/>
    /// is the newest active plan dated on or before it.
    /// </summary>
    /// <param name="plans">The user's plans.</param>
    /// <param name="month">The first day of the month being governed.</param>
    /// <returns>The governing plan, or null when no active plan has taken effect by <paramref name="month"/>.</returns>
    BudgetPlan? SelectEffectivePlan(IEnumerable<BudgetPlan> plans, DateTime month);

    /// <summary>
    /// The plan to activate when <paramref name="deletingId"/> is deleted: when it is the user's only active plan, the
    /// newest other plan (the first the Budget page lists: latest month, then name), so the user keeps an active plan.
    /// </summary>
    /// <param name="plans">The user's plans, including the one being deleted.</param>
    /// <param name="deletingId">The plan being deleted.</param>
    /// <returns>The id of the plan to activate, or null when another plan is still active, the deleted plan is not
    /// active, or no other plan exists.</returns>
    int? SelectPlanToActivateOnDelete(IEnumerable<BudgetPlan> plans, int deletingId);
}
