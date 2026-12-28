using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Models;

namespace BudgetTracker.Domain.Engines;

/// <inheritdoc />
public class CategoryRuleEngine : ICategoryRuleEngine
{
    private const int MaxPatternLength = 255;

    // Every rule is checked against every payee when rules are listed, previewed, applied and on each bank sync, so an
    // unbounded count would let one account run the API into its timeout. Far above what anyone files by hand.
    private const int MaxRulesPerUser = 500;

    /// <inheritdoc />
    public string NormalizePattern(string? pattern) => pattern?.Trim() ?? string.Empty;

    /// <inheritdoc />
    public string? ValidateRule(CategoryRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Pattern))
            return "Pattern is required";
        if (rule.Pattern.Length > MaxPatternLength)
            return $"Pattern must be {MaxPatternLength} characters or fewer";
        if (!CategoryRuleMatchType.All.Contains(rule.MatchType))
            return "Match type must be Contains or Exact";
        if (rule.CategoryId <= 0)
            return "Category is required";
        return null;
    }

    /// <inheritdoc />
    public bool Matches(CategoryRule rule, string? payee)
    {
        if (string.IsNullOrWhiteSpace(payee) || string.IsNullOrWhiteSpace(rule.Pattern))
            return false;

        return rule.MatchType == CategoryRuleMatchType.Exact
            ? string.Equals(payee.Trim(), rule.Pattern.Trim(), StringComparison.OrdinalIgnoreCase)
            : payee.Contains(rule.Pattern.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public CategoryRule? FindMatch(string? payee, IReadOnlyCollection<CategoryRule> rules) =>
        rules.Where(r => Matches(r, payee))
            .OrderByDescending(r => r.Pattern.Trim().Length)
            .ThenByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefault();

    /// <inheritdoc />
    public IReadOnlyList<string> PayeesWonBy(CategoryRule rule, IReadOnlyCollection<CategoryRule> allRules, IEnumerable<string> payees) =>
        payees.Where(p => ReferenceEquals(FindMatch(p, allRules), rule)).ToList();

    /// <inheritdoc />
    public IReadOnlyDictionary<int, int> CountMatchedByRule(IReadOnlyCollection<CategoryRule> rules, IEnumerable<PayeeCategoryCount> counts) =>
        counts.Select(c => (c.Count, c.CategoryId, Winner: FindMatch(c.Payee, rules)))
            .Where(x => x.Winner is not null && x.CategoryId == x.Winner.CategoryId)
            .GroupBy(x => x.Winner!.Id)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));

    /// <inheritdoc />
    public string? RuleLimitError(int existingCount) =>
        existingCount >= MaxRulesPerUser ? $"You can have up to {MaxRulesPerUser} rules. Delete one to add another." : null;

    /// <inheritdoc />
    public int CountUncategorizedWon(CategoryRule rule, IReadOnlyCollection<CategoryRule> allRules, IEnumerable<PayeeCategoryCount> counts) =>
        counts.Where(c => c.CategoryId is null && ReferenceEquals(FindMatch(c.Payee, allRules), rule)).Sum(c => c.Count);

    /// <inheritdoc />
    public string DuplicateRuleError(string pattern) => $"A rule for \"{pattern}\" already exists";

    /// <inheritdoc />
    public string CategoryInUseByRulesError(IReadOnlyCollection<string> patterns) =>
        $"This category is used by rules: {string.Join(", ", patterns.Select(p => $"\"{p}\""))}. Delete or change those rules first.";
}
