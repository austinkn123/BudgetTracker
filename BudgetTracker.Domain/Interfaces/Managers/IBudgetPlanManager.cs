using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Models;

namespace BudgetTracker.Domain.Interfaces.Managers;

public interface IBudgetPlanManager
{
    Task<Result<BudgetPlan>> GetByIdAsync(int id, int userId);
    Task<Result<IEnumerable<BudgetPlan>>> GetByUserIdAsync(int userId);
    Task<Result<int>> CreateAsync(BudgetPlan budgetPlan, int userId);
    Task<Result<bool>> UpdateAsync(BudgetPlan budgetPlan, int userId);

    /// <summary>
    /// Deletes the plan. When that leaves no active plan for this month, the newest other plan becomes active in the same
    /// write.
    /// </summary>
    /// <param name="id">The plan to delete.</param>
    /// <param name="userId">The owning user.</param>
    /// <param name="clientToday">The browser's calendar date, or null to use the server's UTC date.</param>
    Task<Result<bool>> DeleteAsync(int id, int userId, DateTime? clientToday = null);

    /// <summary>
    /// Makes the plan active and switches off the ones it replaces, in one write. A plan for a later month takes effect
    /// then: the current plan stays active until it does. Fails with "Budget plan not found".
    /// </summary>
    /// <param name="id">The plan to activate.</param>
    /// <param name="userId">The owning user.</param>
    /// <param name="clientToday">The browser's calendar date, or null to use the server's UTC date.</param>
    Task<Result<bool>> ActivateAsync(int id, int userId, DateTime? clientToday = null);
}