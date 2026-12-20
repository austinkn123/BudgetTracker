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
    /// Deletes the plan. When it was the user's only active plan, the newest other plan becomes active in the same
    /// write.
    /// </summary>
    Task<Result<bool>> DeleteAsync(int id, int userId);

    /// <summary>Makes the plan the user's only active plan in one write; fails with "Budget plan not found".</summary>
    Task<Result<bool>> ActivateAsync(int id, int userId);
}