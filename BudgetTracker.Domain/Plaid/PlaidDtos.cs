namespace BudgetTracker.Domain.Plaid;

/// <summary>Result of <c>/link/token/create</c>.</summary>
public record PlaidLinkTokenResult(string LinkToken, DateTime Expiration);

/// <summary>Result of <c>/item/public_token/exchange</c>.</summary>
public record PlaidExchangeResult(string AccessToken, string ItemId);

/// <summary>Subset of fields we persist about a Plaid account returned by <c>/accounts/get</c> or <c>/transactions/sync</c>.</summary>
public record PlaidAccountDto(
    string AccountId,
    string Name,
    string? Mask,
    string Type,
    string? Subtype,
    /// <summary>Plaid's cached <c>balances.current</c> (free; <c>/accounts/balance/get</c> is the billed real-time one).</summary>
    decimal? CurrentBalance = null);

/// <summary>Plaid item metadata returned by <c>/item/get</c>.</summary>
public record PlaidItemMetadata(
    string ItemId,
    string InstitutionId,
    string InstitutionName,
    DateTime? ConsentExpiresAt);

/// <summary>One Plaid transaction as returned by <c>/transactions/sync</c> (raw — sign-as-Plaid-reports-it).</summary>
public record PlaidTransactionDto(
    string TransactionId,
    string AccountId,
    decimal Amount,
    DateTime Date,
    string? MerchantName,
    string Name,
    bool Pending,
    string? PersonalFinanceCategoryPrimary,
    /// <summary>Plaid's <c>personal_finance_category.detailed</c>, e.g. <c>TRANSFER_OUT_SAVINGS</c>; null when absent.</summary>
    string? PersonalFinanceCategoryDetailed = null,
    /// <summary>
    /// On a posted transaction, the id of the pending one it settles (Plaid removes that one and adds this one under a
    /// new id); null otherwise.
    /// </summary>
    string? PendingTransactionId = null);

/// <summary>Aggregated payload from a full /transactions/sync paginated walk.</summary>
public record PlaidSyncResult(
    IReadOnlyList<PlaidTransactionDto> Added,
    IReadOnlyList<PlaidTransactionDto> Modified,
    IReadOnlyList<string> RemovedTransactionIds,
    string NextCursor,
    /// <summary>The item's accounts with their cached balances, as <c>/transactions/sync</c> returns them.</summary>
    IReadOnlyList<PlaidAccountDto>? Accounts = null);

/// <summary>
/// Raw JSON Web Key returned by <c>/webhook_verification_key/get</c>, used to verify the ES256
/// signature on Plaid's <c>Plaid-Verification</c> JWT. Carries the JWK fields verbatim — no
/// interpretation happens in the accessor.
/// </summary>
public record PlaidJwkDto(
    string? Kty,
    string? Crv,
    string? X,
    string? Y,
    string? Kid,
    string? Use,
    string? Alg);
