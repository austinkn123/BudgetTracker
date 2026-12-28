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

    /// <summary>Why a user with <paramref name="existingCount"/> plans can't add another, or null when they can.</summary>
    string? PlanLimitError(int existingCount);

    /// <summary>
    /// Plans roll forward: PlanMonth is the month a plan takes effect, so the plan governing <paramref name="month"/>
    /// is the newest active plan dated on or before it.
    /// </summary>
    /// <param name="plans">The user's plans.</param>
    /// <param name="month">The first day of the month being governed.</param>
    /// <returns>The governing plan, or null when no active plan has taken effect by <paramref name="month"/>.</returns>
    BudgetPlan? SelectEffectivePlan(IEnumerable<BudgetPlan> plans, DateTime month);

    /// <summary>
    /// The active plans that activating <paramref name="activateId"/> switches off: the ones it replaces. A plan for this
    /// month or earlier takes over now, so it replaces every other plan that has started; plans that start later still do.
    /// A plan that starts later replaces only one starting the same month, so the current plan governs until then.
    /// </summary>
    /// <param name="plans">The user's plans, including the one being activated.</param>
    /// <param name="activateId">The plan being activated.</param>
    /// <param name="today">The user's calendar date.</param>
    /// <returns>The ids to deactivate; empty when nothing changes or the plan is unknown.</returns>
    IReadOnlyList<int> SelectPlansToDeactivate(IEnumerable<BudgetPlan> plans, int activateId, DateTime today);

    /// <summary>
    /// The plan to activate when the active plan <paramref name="deletingId"/> is deleted and no other active plan has
    /// started: the newest other plan that has (latest month, then name, as the Budget page lists them), else the newest
    /// that starts later, so the user keeps an active plan.
    /// </summary>
    /// <param name="plans">The user's plans, including the one being deleted.</param>
    /// <param name="deletingId">The plan being deleted.</param>
    /// <param name="today">The user's calendar date.</param>
    /// <returns>The id of the plan to activate, or null when another started plan is active, the deleted plan is not
    /// active, or the pick is already active or does not exist.</returns>
    int? SelectPlanToActivateOnDelete(IEnumerable<BudgetPlan> plans, int deletingId, DateTime today);
}
