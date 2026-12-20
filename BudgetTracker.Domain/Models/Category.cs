using System.Text.Json.Serialization;

namespace BudgetTracker.Domain.Models;

public class Category
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string CategoryType { get; set; } = "Expense";

    /// <summary>
    /// Optional Plaid taxonomy value (personal_finance_category.primary) this category claims.
    /// When set, imported transactions carrying that value resolve to this category automatically.
    /// </summary>
    public string? PlaidCategoryPrimary { get; set; }

    // Navigations stay out of JSON: EF fills them from whatever the DbContext tracks (see JsonNavigationTests).
    [JsonIgnore]
    public User User { get; set; } = null!;
    [JsonIgnore]
    public ICollection<Transaction> Transactions { get; set; } = [];
    [JsonIgnore]
    public ICollection<BudgetPlanEntry> BudgetPlanEntries { get; set; } = [];
}
