using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Models;

namespace BudgetTracker.Domain.Engines;

public class CategoryEngine : ICategoryEngine
{
    // Transfer: money moving between the user's own accounts or into savings/investing, never counted as spending.
    private static readonly HashSet<string> ValidCategoryTypes = ["Income", "Expense", "Both", "Transfer"];

    // Keeps one account from filling the database through open sign-up. Far above the ~30 starters plus a user's own.
    private const int MaxCategoriesPerUser = 200;

    public string? ValidateCategory(Category category)
    {
        if (category.UserId <= 0)
            return "A valid user is required";

        if (string.IsNullOrWhiteSpace(category.Name))
            return "Category name is required";

        if (category.Name.Length > 100)
            return "Category name must be 100 characters or fewer";

        if (string.IsNullOrWhiteSpace(category.CategoryType) || !ValidCategoryTypes.Contains(category.CategoryType))
            return "Category type must be Income, Expense, Both, or Transfer";

        return null;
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
    public string DuplicateNameError(string name) => $"A category named \"{name}\" already exists";

    /// <inheritdoc />
    public string? ValidateMappingIsUnique(string? mapping, IEnumerable<Category> otherCategories)
    {
        ArgumentNullException.ThrowIfNull(otherCategories);

        if (string.IsNullOrWhiteSpace(mapping))
            return null;

        var holder = otherCategories.FirstOrDefault(c => c.PlaidCategoryPrimary == mapping.Trim());
        return holder is null
            ? null
            : $"\"{holder.Name}\" already gets those imports automatically. Choose \"No automatic mapping\" there first, or pick another option here.";
    }

    /// <inheritdoc />
    public string? CategoryLimitError(int existingCount) =>
        existingCount >= MaxCategoriesPerUser
            ? $"You can have up to {MaxCategoriesPerUser} categories. Delete one to add another."
            : null;

    /// <inheritdoc />
    public string InUseError() =>
        "This category still has transactions or budget plan lines. Move them to another category, then delete it.";
}
