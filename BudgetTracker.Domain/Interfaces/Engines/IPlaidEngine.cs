using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Plaid;

namespace BudgetTracker.Domain.Interfaces.Engines;

/// <summary>
/// Pure business logic for Plaid integration. No I/O. Owns the Plaid-to-BudgetTracker amount sign inversion
/// and the Plaid-to-BudgetTracker TransactionType mapping.
/// </summary>
public interface IPlaidEngine
{
    /// <summary>
    /// Map a raw Plaid transaction onto a BudgetTracker <see cref="Transaction"/> ready for persistence.
    /// Inverts Plaid's sign convention (Plaid positive = outflow → BudgetTracker negative Expense). An uncategorized move
    /// into savings or investing (by Plaid's detailed category) is an Adjustment, so it is not counted as spending.
    /// </summary>
    /// <param name="dto">Plaid's raw transaction record.</param>
    /// <param name="accountId">BudgetTracker account id the imported transaction is attached to.</param>
    /// <param name="categoryId">Category resolved from Plaid's suggestion, or null to leave it uncategorized.</param>
    /// <param name="categoryType">That category's <see cref="Category.CategoryType"/>; drives <see cref="ClassifyTransactionType"/>.</param>
    /// <param name="notes">The user's note to keep, from the <see cref="PriorRow"/> it replaces; null for none.</param>
    Transaction MapToBudgetTrackerTransaction(
        PlaidTransactionDto dto, int accountId, int? categoryId = null, string? categoryType = null, string? notes = null);

    /// <summary>
    /// The imported row whose user edits (category, note) <paramref name="dto"/> keeps: its own earlier copy, else the
    /// pending row it settles. Plaid removes a pending row when it posts and adds the posted one under a new id, so
    /// without this a note on a pending purchase is lost, and its category too when the posted payee differs.
    /// </summary>
    /// <param name="dto">A row Plaid added or modified.</param>
    /// <param name="existingByPlaidId">
    /// Already-imported rows by Plaid id, covering the batch's ids and its <see cref="PlaidTransactionDto.PendingTransactionId"/>s.
    /// </param>
    Transaction? PriorRow(PlaidTransactionDto dto, IReadOnlyDictionary<string, Transaction> existingByPlaidId);

    /// <summary>
    /// Decide a row's TransactionType. A category typed Income or Expense is the user's override and wins; otherwise only
    /// Plaid's <c>INCOME</c> category is Income and every other row, refunds and money from friends included, is Expense.
    /// A category typed Transfer makes the row an Adjustment, out of every spending figure. A paired Transfer row keeps
    /// that type; pass no <paramref name="currentType"/> to re-derive a former Transfer.
    /// </summary>
    /// <param name="plaidCategoryPrimary">Plaid's personal_finance_category.primary, or null for manual rows.</param>
    /// <param name="categoryType">The row's category type (Income, Expense, Both, Transfer), or null when uncategorized.</param>
    /// <param name="currentType">The row's present type when re-classifying an existing row; null at import.</param>
    /// <returns>Income, Expense, Adjustment, or a preserved Transfer.</returns>
    string ClassifyTransactionType(string? plaidCategoryPrimary, string? categoryType, string? currentType = null);

    /// <summary>Plaid categories whose rows may be one leg of a transfer between two of the user's own accounts.</summary>
    IReadOnlyCollection<string> TransferCategories { get; }

    /// <summary>
    /// Re-pair own-account transfers from scratch. Two legs pair when they are the same money moving between two of the
    /// user's linked checking/savings/credit accounts: exactly opposite amounts, different Plaid accounts, dated within
    /// five days. Posted rows in <see cref="TransferCategories"/> qualify, whether or not they are already a Transfer;
    /// Adjustment rows under a category never do; an uncategorized Adjustment (a savings or investing move) does. The pairing maximises the number of pairs, each row is used at most once, and the result
    /// is deterministic.
    /// </summary>
    /// <param name="candidates">
    /// Every posted row in <see cref="TransferCategories"/> across the user's whole history, and every current Transfer
    /// leg, also one Plaid has since filed under another category: that one never pairs again, so it reverts. Pairing is one oldest-first walk, so a new leg can shift partners arbitrarily far along a run of same-amount
    /// legs; a partial history can leave a Transfer whose partner was taken.
    /// </param>
    /// <param name="linkedAccounts">The user's linked Plaid accounts; only depository and credit accounts can hold a leg.</param>
    /// <param name="userCategories">The user's categories, to re-classify a leg that no longer pairs.</param>
    /// <returns>
    /// Only the rows whose result changed: a newly (or differently) paired leg becomes a Transfer to its counterpart's
    /// <see cref="Transaction.AccountId"/>; a former Transfer that no longer pairs reverts to
    /// <see cref="ClassifyTransactionType"/> with no transfer account.
    /// </returns>
    IReadOnlyList<TransferUpdate> ReconcileOwnAccountTransfers(
        IEnumerable<Transaction> candidates,
        IEnumerable<PlaidAccount> linkedAccounts,
        IEnumerable<Category> userCategories);

    /// <summary>
    /// The payee an imported row gets: Plaid's merchant name, falling back to its raw name, cut to what the payee column
    /// holds so that one long name can't fail the whole sync.
    /// </summary>
    /// <param name="dto">Plaid's raw transaction record.</param>
    /// <returns>The payee.</returns>
    string ResolvePayee(PlaidTransactionDto dto);

    /// <summary>
    /// Whether a Plaid transaction can be kept as a BudgetTracker <see cref="Transaction"/>. A row that comes to $0 in
    /// whole cents carries nothing to budget (and a transaction must never be $0), so the caller treats it like a Plaid
    /// removal.
    /// </summary>
    /// <param name="dto">Plaid's raw transaction record, from <c>added</c> or <c>modified</c>.</param>
    /// <returns>False when the amount rounds to zero cents.</returns>
    bool IsImportable(PlaidTransactionDto dto);

    /// <summary>
    /// Resolve an imported row to one of the user's categories. The user's own latest pick for the row's payee
    /// (<paramref name="categoryByPayee"/>) wins; otherwise Plaid's suggestion (personal_finance_category.primary)
    /// via the mapping stored on <see cref="Category.PlaidCategoryPrimary"/>.
    /// Returns null when neither matches.
    /// </summary>
    int? ResolveCategoryId(
        PlaidTransactionDto dto, IEnumerable<Category> userCategories, IReadOnlyDictionary<string, int>? categoryByPayee = null);

    /// <summary>
    /// Starter categories for a user still setting up, so a bank sync files its rows instead of leaving them
    /// uncategorized: one per Plaid primary in <paramref name="plaidCategoryPrimaries"/> that has a plain-language name,
    /// each claiming that primary. Transfers and OTHER get none, since they say nothing about what the money was for.
    /// A primary an existing category already claims, or whose name is taken, gets none.
    /// </summary>
    /// <param name="userId">The owning user.</param>
    /// <param name="plaidCategoryPrimaries">Plaid primaries seen in the user's transactions; repeats, case and nulls are ignored.</param>
    /// <param name="existingCategories">The user's categories.</param>
    /// <returns>Unsaved categories, one per distinct known primary not yet covered.</returns>
    IReadOnlyList<Category> StarterCategories(
        int userId, IEnumerable<string?> plaidCategoryPrimaries, IEnumerable<Category> existingCategories);

    /// <summary>
    /// Find the <see cref="Account"/> a Plaid account already has, for linking a bank: the one
    /// <see cref="BuildBudgetTrackerAccount"/> would build, ignoring case. Another bank's account never matches, however
    /// alike the names.
    /// </summary>
    /// <returns>The account id, or null when there is none and the caller creates it.</returns>
    int? FindBudgetTrackerAccountId(PlaidAccountDto plaidAccount, string institutionName, IEnumerable<Account> userAccounts);

    /// <summary>
    /// Resolve which <see cref="Account"/> hosts a linked Plaid account's synced transactions: its own
    /// (<see cref="FindBudgetTrackerAccountId"/>), else one whose name contains the Plaid name and mask, which is where a
    /// bank linked before that rule may have been filed.
    /// </summary>
    /// <returns>The account id, or null when nothing matches.</returns>
    int? ResolveBudgetTrackerAccountId(PlaidAccountDto plaidAccount, string institutionName, IEnumerable<Account> userAccounts);

    /// <summary>
    /// Build the default BudgetTracker <see cref="Account"/> for a newly-linked Plaid account (used when none exists).
    /// Its name is cut to what the column holds, keeping the mask.
    /// </summary>
    Account BuildBudgetTrackerAccount(PlaidAccountDto plaidAccount, string institutionName, int userId);

    /// <summary>
    /// Pick the items a sync run should refresh. With no threshold every item is due; otherwise only items
    /// never synced, or last synced strictly more than <paramref name="staleAfterHours"/> hours before <paramref name="now"/>.
    /// </summary>
    /// <param name="items">The user's active Plaid items.</param>
    /// <param name="now">Current time (UTC) supplied by the caller so the rule stays deterministic.</param>
    /// <param name="staleAfterHours">Staleness threshold in hours, or null to select every item.</param>
    /// <returns>The due items in input order, or a failure when the threshold is negative.</returns>
    Result<IReadOnlyList<PlaidItem>> SelectItemsDueForSync(IEnumerable<PlaidItem> items, DateTime now, int? staleAfterHours);

    /// <summary>
    /// Decide whether a just-exchanged Plaid item duplicates one of the user's active connections.
    /// An incoming item is a duplicate when any of its accounts shares a Plaid <c>account_id</c> with an active item,
    /// or when an active item at the same institution has an account with the same mask and name.
    /// A second login at the same institution with different accounts is not a duplicate.
    /// </summary>
    /// <param name="institutionId">Plaid institution id of the incoming item.</param>
    /// <param name="incomingAccounts">Accounts returned for the incoming item.</param>
    /// <param name="activeItems">The user's active items, with their account snapshots. Any item with IsActive false is ignored.</param>
    /// <returns>True when the incoming item is already linked.</returns>
    bool IsAlreadyLinked(string institutionId, IReadOnlyList<PlaidAccountDto> incomingAccounts, IEnumerable<PlaidItem> activeItems);

    /// <summary>Whether the user may start linking another bank, given how many active banks they already have.</summary>
    Result CheckCanLinkAnotherBank(int activeBankCount, int maxBanksPerUser);
}
