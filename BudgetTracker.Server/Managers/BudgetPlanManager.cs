using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Models;

namespace BudgetTracker.Server.Managers;

public class BudgetPlanManager(IBudgetPlanEngine engine, IBudgetPlanAccessor accessor, IDataVersionAccessor dataVersion) : IBudgetPlanManager
{
    public async Task<Result<BudgetPlan>> GetByIdAsync(int id, int userId)
    {
        var budgetPlan = await accessor.GetByIdAsync(id, userId);
        return budgetPlan is not null
            ? Result<BudgetPlan>.Success(budgetPlan)
            : Result<BudgetPlan>.Failure("Budget plan not found");
    }

    public async Task<Result<IEnumerable<BudgetPlan>>> GetByUserIdAsync(int userId)
    {
        var budgetPlans = await accessor.GetByUserIdAsync(userId);
        return Result<IEnumerable<BudgetPlan>>.Success(budgetPlans);
    }

    public async Task<Result<int>> CreateAsync(BudgetPlan budgetPlan, int userId)
    {
        budgetPlan.UserId = userId;
        engine.NormalizeForPersistence(budgetPlan);

        var error = engine.ValidateBudgetPlan(budgetPlan);
        if (error is not null)
            return Result<int>.Failure(error);

        // ponytail: two creates at once can pass this together and land one over the limit; a soft cap is enough.
        if (engine.PlanLimitError((await accessor.GetByUserIdAsync(userId)).Count()) is { } limitError)
            return Result<int>.Failure(limitError);

        var otherNames = await accessor.GetOtherNamesForMonthAsync(userId, budgetPlan.PlanMonth, excludeBudgetPlanId: 0);
        var duplicateError = engine.ValidateNameIsUnique(budgetPlan.Name, otherNames);
        if (duplicateError is not null)
            return Result<int>.Failure(duplicateError);

        var categoryOwnershipError = await ValidateCategoryOwnershipAsync(budgetPlan, userId);
        if (categoryOwnershipError is not null)
            return Result<int>.Failure(categoryOwnershipError);

        int id;
        try
        {
            id = await accessor.CreateAsync(budgetPlan);
        }
        catch (UniqueNameViolationException)
        {
            return Result<int>.Failure(engine.DuplicateNameError(budgetPlan.Name));
        }

        await dataVersion.BumpAsync(userId);
        return Result<int>.Success(id);
    }

    public async Task<Result<bool>> UpdateAsync(BudgetPlan budgetPlan, int userId)
    {
        budgetPlan.UserId = userId;
        engine.NormalizeForPersistence(budgetPlan);

        var error = engine.ValidateBudgetPlan(budgetPlan);
        if (error is not null)
            return Result<bool>.Failure(error);

        var otherNames = await accessor.GetOtherNamesForMonthAsync(userId, budgetPlan.PlanMonth, budgetPlan.Id);
        var duplicateError = engine.ValidateNameIsUnique(budgetPlan.Name, otherNames);
        if (duplicateError is not null)
            return Result<bool>.Failure(duplicateError);

        var categoryOwnershipError = await ValidateCategoryOwnershipAsync(budgetPlan, userId);
        if (categoryOwnershipError is not null)
            return Result<bool>.Failure(categoryOwnershipError);

        bool updated;
        try
        {
            updated = await accessor.UpdateAsync(budgetPlan, userId);
        }
        catch (UniqueNameViolationException)
        {
            return Result<bool>.Failure(engine.DuplicateNameError(budgetPlan.Name));
        }

        if (!updated)
            return Result<bool>.Failure("Budget plan not found");

        await dataVersion.BumpAsync(userId);
        return Result<bool>.Success(true);
    }

    public async Task<Result<bool>> DeleteAsync(int id, int userId, DateTime? clientToday = null)
    {
        var plans = await accessor.GetByUserIdAsync(userId);
        var activateId = engine.SelectPlanToActivateOnDelete(plans, id, LocalToday.Resolve(clientToday, DateTime.UtcNow));

        var deleted = await accessor.DeleteAsync(id, userId, activateId);
        if (!deleted)
            return Result<bool>.Failure("Budget plan not found");

        await dataVersion.BumpAsync(userId);
        return Result<bool>.Success(true);
    }

    public async Task<Result<bool>> ActivateAsync(int id, int userId, DateTime? clientToday = null)
    {
        var plans = await accessor.GetByUserIdAsync(userId);
        var deactivateIds = engine.SelectPlansToDeactivate(plans, id, LocalToday.Resolve(clientToday, DateTime.UtcNow));

        var activated = await accessor.ActivateAsync(id, userId, deactivateIds);
        if (!activated)
            return Result<bool>.Failure("Budget plan not found");

        await dataVersion.BumpAsync(userId);
        return Result<bool>.Success(true);
    }

    private async Task<string?> ValidateCategoryOwnershipAsync(BudgetPlan budgetPlan, int userId)
    {
        var categoryIds = budgetPlan.Entries
            .Where(l => l.CategoryId.HasValue)
            .Select(l => l.CategoryId!.Value)
            .Distinct()
            .ToArray();

        if (categoryIds.Length == 0)
            return null;

        var categoriesBelongToUser = await accessor.CategoriesBelongToUserAsync(categoryIds, userId);
        return categoriesBelongToUser
            ? null
            : "One or more categories do not belong to current user";
    }
}