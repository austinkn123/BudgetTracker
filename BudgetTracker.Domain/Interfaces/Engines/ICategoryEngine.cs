using BudgetTracker.Domain.Models;

namespace BudgetTracker.Domain.Interfaces.Engines;

public interface ICategoryEngine
{
    string? ValidateCategory(Category category);

    /// <summary>
    /// Checks that <paramref name="name"/> does not match any of the user's other category names, ignoring case,
    /// mirroring the unique index on ("UserId", lower("Name")).
    /// </summary>
    /// <param name="name">The candidate category name.</param>
    /// <param name="existingNames">Names of the user's other categories (excluding the one being updated).</param>
    /// <returns>An error message when the name is taken; otherwise null.</returns>
    string? ValidateNameIsUnique(string name, IEnumerable<string> existingNames);

    /// <summary>The message shown when <paramref name="name"/> is already taken, used when the database catches a race.</summary>
    /// <param name="name">The candidate category name.</param>
    /// <returns>The same message <see cref="ValidateNameIsUnique"/> returns for a taken name.</returns>
    string DuplicateNameError(string name);

    /// <summary>
    /// Checks that no other category of the user's already claims this Plaid value, mirroring the unique index on
    /// ("UserId", "PlaidCategoryPrimary").
    /// </summary>
    /// <param name="mapping">The candidate Plaid value; blank means no mapping.</param>
    /// <param name="otherCategories">The user's other categories (excluding the one being updated).</param>
    /// <returns>An error message naming the category that has it; otherwise null.</returns>
    string? ValidateMappingIsUnique(string? mapping, IEnumerable<Category> otherCategories);

    /// <summary>The message shown when a category cannot be deleted because rows still reference it.</summary>
    /// <returns>The "in use" failure message.</returns>
    string InUseError();

    /// <summary>Why a user with <paramref name="existingCount"/> categories can't add another, or null when they can.</summary>
    string? CategoryLimitError(int existingCount);
}
