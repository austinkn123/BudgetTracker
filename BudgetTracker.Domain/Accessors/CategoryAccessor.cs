using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Data;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BudgetTracker.Domain.Accessors;

public class CategoryAccessor(BudgetTrackerDbContext context) : ICategoryAccessor
{
    public async Task<int> CreateAsync(Category category)
    {
        context.Categories.Add(category);
        try
        {
            await SaveTranslatingNameViolationAsync();
        }
        catch
        {
            // A failed insert stays tracked as Added, so every later save on this context would try it again and fail
            // too; a caller that carries on after a name clash (the first-sync starters) must not inherit it.
            context.Entry(category).State = EntityState.Detached;
            throw;
        }
        return category.Id;
    }

    public async Task<bool> DeleteAsync(int id, int userId)
    {
        var category = await context.Categories
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId);

        if (category is null) return false;

        context.Categories.Remove(category);
        try
        {
            return await context.SaveChangesAsync() > 0;
        }
        catch (DbUpdateException ex) when (ex.IsForeignKeyViolationOf(ForeignKeyViolation.OntoCategories))
        {
            var pg = (PostgresException)ex.InnerException!;
            throw new EntityInUseException(pg.ConstraintName!, ex);
        }
    }

    public async Task<Category?> GetByIdForUserAsync(int id, int userId)
    {
        return await context.Categories
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId);
    }

    public async Task<IEnumerable<Category>> GetByUserIdAsync(int userId)
    {
        return await context.Categories
            .AsNoTracking()
            .Where(c => c.UserId == userId)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetOtherNamesAsync(int userId, int excludeCategoryId)
    {
        return await context.Categories
            .AsNoTracking()
            .Where(c => c.UserId == userId && c.Id != excludeCategoryId)
            .Select(c => c.Name)
            .ToListAsync();
    }

    public async Task<bool> UpdateAsync(Category category)
    {
        context.Categories.Update(category);
        return await SaveTranslatingNameViolationAsync() > 0;
    }

    private async Task<int> SaveTranslatingNameViolationAsync()
    {
        try
        {
            return await context.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolationOf(UniqueViolation.CategoryName))
        {
            throw new UniqueNameViolationException(UniqueViolation.CategoryName, ex);
        }
    }
}
