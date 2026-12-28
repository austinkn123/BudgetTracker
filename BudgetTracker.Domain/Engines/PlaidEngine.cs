using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Plaid;

namespace BudgetTracker.Domain.Engines;

/// <summary>
/// Pure business logic for translating Plaid responses into BudgetTracker domain objects.
/// Handles the sign-convention flip (Plaid positive = outflow → BudgetTracker negative amount), the
/// Income/Expense/Transfer classification, and which BudgetTracker account a Plaid-sourced transaction belongs to.
/// </summary>
public class PlaidEngine : IPlaidEngine
{
    private const string Income = "Income";
    private const string Expense = "Expense";
    private const string Transfer = "Transfer";
    private const string Adjustment = "Adjustment";
    private const string PlaidIncomeCategory = "INCOME";
    private const int TransferWindowDays = 5;

    // The Transactions.Payee column width.
    private const int MaxPayeeLength = 255;

    // The Accounts.Name column width.
    private const int MaxAccountNameLength = 100;

    // Plaid files card payments and transfers to unlinked accounts (Zelle rent, a car loan) under these too, so the
    // category only nominates candidates; a matching leg on another linked account is what makes it a transfer.
    private static readonly HashSet<string> TransferCategorySet = ["TRANSFER_IN", "TRANSFER_OUT", "LOAN_PAYMENTS"];

    // Plaid's detailed categories for money the user moves into savings or investing (a Webull deposit, savings at
    // another bank). It is still the user's money, so an uncategorized row of these is not spending or income.
    private static readonly HashSet<string> SavingsOrInvestingDetailed = new(StringComparer.OrdinalIgnoreCase)
    {
        "TRANSFER_OUT_SAVINGS", "TRANSFER_OUT_INVESTMENT_AND_RETIREMENT_FUNDS",
        "TRANSFER_IN_SAVINGS", "TRANSFER_IN_INVESTMENT_AND_RETIREMENT_FUNDS"
    };

    /// <inheritdoc />
    public Transaction MapToBudgetTrackerTransaction(
        PlaidTransactionDto dto, int accountId, int? categoryId = null, string? categoryType = null, string? notes = null)
    {
        // Plaid convention: positive = money out, negative = money in.
        // BudgetTracker convention (BUD-18): negative = outflow, positive = inflow. The sign no longer decides the
        // type: a refund is a positive Expense that nets against spending.
        return new Transaction
        {
            AccountId = accountId,
            // An uncategorized move into savings or investing is an Adjustment, like a Transfer-typed category makes it;
            // if its other leg is on a linked account, pairing still turns it into a Transfer.
            TransactionType = categoryId is null && IsSavingsOrInvesting(dto.PersonalFinanceCategoryDetailed)
                ? Adjustment
                : ClassifyTransactionType(dto.PersonalFinanceCategoryPrimary, categoryType),
            Amount = -dto.Amount,
            OccurredAt = dto.Date,
            Payee = PayeeOf(dto),
            PlaidTransactionId = dto.TransactionId,
            PlaidAccountId = dto.AccountId,
            PlaidCategoryPrimary = dto.PersonalFinanceCategoryPrimary,
            CategoryId = categoryId,
            Notes = notes,
            IsImported = true,
            IsPending = dto.Pending
        };
    }

    /// <inheritdoc />
    public Transaction? PriorRow(PlaidTransactionDto dto, IReadOnlyDictionary<string, Transaction> existingByPlaidId) =>
        existingByPlaidId.GetValueOrDefault(dto.TransactionId)
        ?? (dto.PendingTransactionId is string pendingId ? existingByPlaidId.GetValueOrDefault(pendingId) : null);

    private static bool IsSavingsOrInvesting(string? plaidCategoryDetailed) =>
        plaidCategoryDetailed is not null && SavingsOrInvestingDetailed.Contains(plaidCategoryDetailed);

    private static string PayeeOf(PlaidTransactionDto dto) =>
        Fit(!string.IsNullOrWhiteSpace(dto.MerchantName) ? dto.MerchantName : dto.Name, MaxPayeeLength);

    /// <summary>
    /// Bank text the database accepts: no U+0000 and at most <paramref name="maxLength"/> characters, never ending in half
    /// of a surrogate pair. One row the database refuses fails its whole sync, on every retry.
    /// </summary>
    private static string Fit(string text, int maxLength)
    {
        var clean = text.Replace("\0", string.Empty);
        if (clean.Length <= maxLength)
            return clean;

        return clean[..(char.IsHighSurrogate(clean[maxLength - 1]) ? maxLength - 1 : maxLength)];
    }

    /// <inheritdoc />
    public string ClassifyTransactionType(string? plaidCategoryPrimary, string? categoryType, string? currentType = null) =>
        // Transfer belongs to ReconcileOwnAccountTransfers, which re-pairs every sync and reverts a lost pair by calling this
        // without currentType. A Transfer-type category is the manual half: money that moved to an account that is not
        // linked (Webull, a card paid off-platform) becomes an Adjustment, which no spending or cash-flow figure counts.
        currentType == Transfer ? currentType
        : categoryType == Transfer ? Adjustment
        : categoryType is Income or Expense ? categoryType
        : plaidCategoryPrimary == PlaidIncomeCategory ? Income
        : Expense;

    /// <inheritdoc />
    public IReadOnlyCollection<string> TransferCategories => TransferCategorySet;

    /// <inheritdoc />
    public IReadOnlyList<TransferUpdate> ReconcileOwnAccountTransfers(
        IEnumerable<Transaction> candidates,
        IEnumerable<PlaidAccount> linkedAccounts,
        IEnumerable<Category> userCategories)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(linkedAccounts);
        ArgumentNullException.ThrowIfNull(userCategories);

        // Only legs on cash accounts pair, so transfers net out exactly where the balance chart counts money.
        var cashAccountIds = linkedAccounts
            .Where(a => PlaidAccountTypes.IsCash(a.AccountType))
            .Select(a => a.PlaidAccountId)
            .ToHashSet();
        var categoryTypeById = userCategories.ToDictionary(c => c.Id, c => c.CategoryType);

        // A user's Adjustment (filed under a Transfer-typed category) is left alone; an uncategorized one is a savings or
        // investing move the import marked, and still pairs when its other leg is linked.
        // ponytail: such a row that loses its pair reverts to Expense, since the row doesn't keep Plaid's detailed category.
        var pool = candidates
            .Where(t => !t.IsPending && (t.TransactionType != Adjustment || t.CategoryId is null) &&
                        t.PlaidCategoryPrimary is not null && TransferCategorySet.Contains(t.PlaidCategoryPrimary))
            .ToList();

        var counterpartById = PairLegs(pool.Where(t => t.PlaidAccountId is not null && cashAccountIds.Contains(t.PlaidAccountId)));

        var updates = new List<TransferUpdate>();
        foreach (var row in pool.OrderBy(t => t.Id))
        {
            TransferUpdate? update = counterpartById.TryGetValue(row.Id, out var counterpart)
                ? new(row.Id, Transfer, counterpart.AccountId)
                : row.TransactionType == Transfer
                    ? new(row.Id, ClassifyTransactionType(row.PlaidCategoryPrimary, CategoryTypeOf(row, categoryTypeById)), null)
                    : null;

            if (update is not null && (update.TransactionType != row.TransactionType || update.TransferAccountId != row.TransferAccountId))
                updates.Add(update);
        }

        return updates;
    }

    private static string? CategoryTypeOf(Transaction row, Dictionary<int, string> categoryTypeById) =>
        row.CategoryId is int id ? categoryTypeById.GetValueOrDefault(id) : null;

    /// <summary>
    /// Pair legs of equal amount by date. Outflows and inflows are each walked oldest first (id breaks ties) and every
    /// outflow takes the oldest unused inflow inside its window. With one window width for all legs that is a
    /// maximum matching, unlike closest-first, which can strand legs.
    /// </summary>
    /// <returns>Each paired row's counterpart row, by row id.</returns>
    private static Dictionary<int, Transaction> PairLegs(IEnumerable<Transaction> legs)
    {
        var counterpartById = new Dictionary<int, Transaction>();
        foreach (var sameAmount in legs.GroupBy(t => Math.Abs(t.Amount)))
        {
            var outflows = sameAmount.Where(t => t.Amount < 0).OrderBy(t => t.OccurredAt.Date).ThenBy(t => t.Id).ToList();
            var inflows = sameAmount.Where(t => t.Amount > 0).OrderBy(t => t.OccurredAt.Date).ThenBy(t => t.Id).ToList();
            var used = new bool[inflows.Count];
            var first = 0;

            foreach (var outflow in outflows)
            {
                var day = outflow.OccurredAt.Date;

                // Outflows only get later, so an inflow too early for this one is too early for every one after it.
                while (first < inflows.Count && (used[first] || inflows[first].OccurredAt.Date < day.AddDays(-TransferWindowDays)))
                    first++;

                // ponytail: skipping a same-account inflow keeps the walk simple but can cost a pair in a contrived
                // reversal-plus-transfer case; a full bipartite matching is the upgrade if that ever shows up.
                for (var i = first; i < inflows.Count && inflows[i].OccurredAt.Date <= day.AddDays(TransferWindowDays); i++)
                {
                    if (used[i] || inflows[i].PlaidAccountId == outflow.PlaidAccountId)
                        continue;

                    used[i] = true;
                    counterpartById[outflow.Id] = inflows[i];
                    counterpartById[inflows[i].Id] = outflow;
                    break;
                }
            }
        }

        return counterpartById;
    }

    /// <inheritdoc />
    public string ResolvePayee(PlaidTransactionDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        return PayeeOf(dto);
    }

    /// <inheritdoc />
    public bool IsImportable(PlaidTransactionDto dto) => decimal.Round(dto.Amount, 2, MidpointRounding.AwayFromZero) != 0;

    /// <inheritdoc />
    public int? ResolveCategoryId(
        PlaidTransactionDto dto, IEnumerable<Category> userCategories, IReadOnlyDictionary<string, int>? categoryByPayee = null)
    {
        // ponytail: exact payee match, so "Uber 072515 SF**POOL**" misses "Uber"; normalise payees or add an explicit
        // rules table if misses pile up.
        if (categoryByPayee is not null && categoryByPayee.TryGetValue(PayeeOf(dto), out var picked))
            return picked;

        if (string.IsNullOrWhiteSpace(dto.PersonalFinanceCategoryPrimary))
            return null;

        var match = userCategories.FirstOrDefault(c =>
            !string.IsNullOrWhiteSpace(c.PlaidCategoryPrimary) &&
            string.Equals(c.PlaidCategoryPrimary, dto.PersonalFinanceCategoryPrimary, StringComparison.OrdinalIgnoreCase));

        return match?.Id;
    }

    // Plaid's primaries that say what the money was for. TRANSFER_IN/OUT (Venmo, Zelle, cash) and OTHER are left out.
    private static readonly Dictionary<string, (string Name, string Type)> StarterCategoryByPrimary = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INCOME"] = ("Income", Income),
        ["RENT_AND_UTILITIES"] = ("Housing & utilities", Expense),
        ["LOAN_PAYMENTS"] = ("Loan payments", Expense),
        ["FOOD_AND_DRINK"] = ("Food & dining", Expense),
        ["GENERAL_MERCHANDISE"] = ("Shopping", Expense),
        ["TRANSPORTATION"] = ("Transportation", Expense),
        ["GENERAL_SERVICES"] = ("Services", Expense),
        ["HOME_IMPROVEMENT"] = ("Home", Expense),
        ["MEDICAL"] = ("Medical", Expense),
        ["PERSONAL_CARE"] = ("Personal care", Expense),
        ["ENTERTAINMENT"] = ("Entertainment", Expense),
        ["TRAVEL"] = ("Travel", Expense),
        ["GOVERNMENT_AND_NON_PROFIT"] = ("Taxes & donations", Expense),
        ["BANK_FEES"] = ("Bank fees", Expense),
    };

    /// <inheritdoc />
    public IReadOnlyList<Category> StarterCategories(
        int userId, IEnumerable<string?> plaidCategoryPrimaries, IEnumerable<Category> existingCategories)
    {
        ArgumentNullException.ThrowIfNull(plaidCategoryPrimaries);
        ArgumentNullException.ThrowIfNull(existingCategories);

        var existing = existingCategories.ToList();
        var claimed = existing.Select(c => c.PlaidCategoryPrimary).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = existing.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return plaidCategoryPrimaries
            .Where(p => p is not null && StarterCategoryByPrimary.TryGetValue(p, out var starter) &&
                        !claimed.Contains(p) && !names.Contains(starter.Name))
            .Select(p => p!.ToUpperInvariant())
            .Distinct()
            .Select(p => new Category
            {
                UserId = userId,
                Name = StarterCategoryByPrimary[p].Name,
                CategoryType = StarterCategoryByPrimary[p].Type,
                PlaidCategoryPrimary = p
            })
            .ToList();
    }

    /// <inheritdoc />
    public int? FindBudgetTrackerAccountId(PlaidAccountDto plaidAccount, string institutionName, IEnumerable<Account> userAccounts)
    {
        var displayName = BuildDisplayName(plaidAccount, institutionName);
        return userAccounts.FirstOrDefault(a => string.Equals(a.Name, displayName, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <inheritdoc />
    public int? ResolveBudgetTrackerAccountId(PlaidAccountDto plaidAccount, string institutionName, IEnumerable<Account> userAccounts)
    {
        var accounts = userAccounts.ToList();
        if (FindBudgetTrackerAccountId(plaidAccount, institutionName, accounts) is int own)
            return own;

        var maskSuffix = string.IsNullOrEmpty(plaidAccount.Mask) ? null : $"••{plaidAccount.Mask}";
        return accounts.FirstOrDefault(a =>
            a.Name.Contains(plaidAccount.Name, StringComparison.OrdinalIgnoreCase) &&
            (maskSuffix is null || a.Name.Contains(maskSuffix, StringComparison.OrdinalIgnoreCase)))?.Id;
    }

    /// <inheritdoc />
    public bool IsAlreadyLinked(string institutionId, IReadOnlyList<PlaidAccountDto> incomingAccounts, IEnumerable<PlaidItem> activeItems)
    {
        ArgumentNullException.ThrowIfNull(incomingAccounts);
        ArgumentNullException.ThrowIfNull(activeItems);

        return activeItems.Where(item => item.IsActive).Any(item => item.Accounts.Any(existing => incomingAccounts.Any(incoming =>
            existing.PlaidAccountId == incoming.AccountId ||
            (item.InstitutionId == institutionId && IsSameAccountByMaskAndName(existing, incoming)))));
    }

    /// <summary>A null mask is treated as unknown, never as a match, so generic names alone cannot block a link.</summary>
    private static bool IsSameAccountByMaskAndName(PlaidAccount existing, PlaidAccountDto incoming) =>
        existing.Mask is not null &&
        existing.Mask == incoming.Mask &&
        string.Equals(existing.Name, incoming.Name, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Account BuildBudgetTrackerAccount(PlaidAccountDto plaidAccount, string institutionName, int userId)
    {
        return new Account
        {
            UserId = userId,
            Name = BuildDisplayName(plaidAccount, institutionName),
            AccountType = plaidAccount.Type
        };
    }

    private static string BuildDisplayName(PlaidAccountDto plaidAccount, string institutionName)
    {
        var prefix = string.IsNullOrWhiteSpace(institutionName) ? string.Empty : $"{institutionName} - ";
        var maskSuffix = string.IsNullOrEmpty(plaidAccount.Mask) ? string.Empty : $" (••{plaidAccount.Mask})";
        return Fit($"{prefix}{plaidAccount.Name}", MaxAccountNameLength - maskSuffix.Length) + maskSuffix;
    }

    public Result<IReadOnlyList<PlaidItem>> SelectItemsDueForSync(IEnumerable<PlaidItem> items, DateTime now, int? staleAfterHours)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (staleAfterHours is < 0)
            return Result<IReadOnlyList<PlaidItem>>.Failure("staleAfterHours cannot be negative");

        if (staleAfterHours is not int hours)
            return Result<IReadOnlyList<PlaidItem>>.Success(items.ToList());

        var cutoff = now.AddHours(-hours);
        return Result<IReadOnlyList<PlaidItem>>.Success(
            items.Where(i => i.LastSyncedAt is null || i.LastSyncedAt < cutoff).ToList());
    }

    /// <summary>The link-token failure when the user is at <see cref="PlaidOptions.MaxBanksPerUser"/>; the endpoint answers 409.</summary>
    public const string BankLimitMessage = "You've linked the most banks allowed. Disconnect one in Settings to add another.";

    /// <inheritdoc />
    public Result CheckCanLinkAnotherBank(int activeBankCount, int maxBanksPerUser) =>
        activeBankCount < maxBanksPerUser ? Result.Success() : Result.Failure(BankLimitMessage);
}
