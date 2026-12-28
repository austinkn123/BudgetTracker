using System.Diagnostics;
using System.Text.Json;
using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Plaid;
using Microsoft.Extensions.Options;
using BudgetTracker.Server.Utilities.Observability;

namespace BudgetTracker.Server.Managers;

/// <summary>
/// Orchestrates Plaid Link, token exchange, transaction sync, per-connection disconnect for users with many linked banks,
/// and the development-only sandbox seed / login reset (which reuse the real link path).
/// Owns the Fetch → Compute → Persist sequencing; never decodes or stores raw access_tokens itself
/// (encryption lives in <see cref="IPlaidItemAccessor"/>).
/// </summary>
public class PlaidManager(
    IPlaidAccessor plaidAccessor,
    IPlaidItemAccessor itemAccessor,
    ITransactionAccessor transactionAccessor,
    IAccountAccessor accountAccessor,
    ICategoryAccessor categoryAccessor,
    IPlaidEngine engine,
    IPlaidWebhookEngine webhookEngine,
    IDataVersionAccessor dataVersion,
    IBudgetPlanAccessor budgetPlanAccessor,
    IBudgetPlanEngine budgetPlanEngine,
    ISandboxSeedEngine seedEngine,
    ICategoryRuleAccessor ruleAccessor,
    ICategoryRuleEngine ruleEngine,
    IOptions<PlaidOptions> options,
    ILogger<PlaidManager> logger) : IPlaidManager
{
    /// <summary>Transactions webhook codes that warrant a sync. Others (e.g. RECURRING_*) are ignored.</summary>
    private static readonly HashSet<string> ActionableTransactionCodes =
    [
        "SYNC_UPDATES_AVAILABLE",
        "DEFAULT_UPDATE",
        "HISTORICAL_UPDATE",
        "INITIAL_UPDATE"
    ];

    /// <summary>
    /// ITEM webhook codes meaning the bank login has stopped (or is about to stop) working and needs update-mode Link.
    /// <c>ERROR</c> qualifies only with <see cref="LoginRequiredErrorCode"/>, so it is matched separately.
    /// </summary>
    private static readonly HashSet<string> ReconnectItemCodes =
    [
        "PENDING_DISCONNECT",
        "PENDING_EXPIRATION"
    ];

    private const string LoginRequiredErrorCode = "ITEM_LOGIN_REQUIRED";

    private const string AlreadyLinkedMessage = "This institution is already linked. Disconnect it first if you want to link it again.";
    private const string LinkFailedMessage = "Could not link your bank. Please try again.";
    private const string LinkedButNotSyncedMessage =
        "Your bank is linked, but its transactions didn't load. Select Refresh all in Settings to try again.";
    private const string ReconnectMessage = "A bank connection needs to be reconnected. Disconnect it and link it again.";
    private const string LoginRequiredMessage = "A bank needs you to sign in again. Open Settings and click Reconnect.";
    private const string MissingIdentityMessage = "Authenticated user identity is missing";
    private const string ConnectionNotFoundMessage = "Bank connection not found";

    private readonly PlaidOptions _options = options.Value;

    /// <summary>What a verified webhook asks the manager to do.</summary>
    private enum WebhookAction
    {
        None,
        Sync,
        FlagReconnect,
        ClearReconnect
    }

    /// <inheritdoc />
    public async Task<Result<PlaidLinkTokenResult>> CreateLinkTokenAsync(int userId, string cognitoSub)
    {
        if (string.IsNullOrWhiteSpace(cognitoSub))
            return Result<PlaidLinkTokenResult>.Failure(MissingIdentityMessage);

        // Checked before Plaid is called: a new link is a new monthly charge. Update mode (reconnect) is not limited.
        var limit = engine.CheckCanLinkAnotherBank(
            (await itemAccessor.GetAllActiveByUserIdAsync(userId)).Count, options.Value.MaxBanksPerUser);
        if (!limit.IsSuccess)
            return Result<PlaidLinkTokenResult>.Failure(limit.Error!);

        return await RequestLinkTokenAsync(cognitoSub, accessToken: null);
    }

    /// <inheritdoc />
    public async Task<Result<PlaidLinkTokenResult>> CreateUpdateLinkTokenAsync(int userId, string cognitoSub, int plaidItemId)
    {
        if (string.IsNullOrWhiteSpace(cognitoSub))
            return Result<PlaidLinkTokenResult>.Failure(MissingIdentityMessage);

        var lookup = await itemAccessor.GetActiveAccessTokenAsync(userId, plaidItemId);
        return lookup.Status switch
        {
            AccessTokenStatus.NotFound => Result<PlaidLinkTokenResult>.Failure(ConnectionNotFoundMessage),
            // Update mode needs the token itself; an unreadable one can only be fixed by relinking.
            AccessTokenStatus.Undecryptable => Result<PlaidLinkTokenResult>.Failure(ReconnectMessage),
            _ => await RequestLinkTokenAsync(cognitoSub, lookup.AccessToken)
        };
    }

    /// <inheritdoc />
    public async Task<Result<PlaidSyncSummary>> ExchangePublicTokenAsync(int userId, string publicToken)
    {
        if (string.IsNullOrWhiteSpace(publicToken))
            return Result<PlaidSyncSummary>.Failure("Public token is required");

        return await LinkAsync(userId, publicToken);
    }

    /// <inheritdoc />
    public async Task<Result<PlaidSyncSummary>> SeedSandboxAsync(int userId, int months, CancellationToken cancellationToken = default)
    {
        // Hard guard: this fabricates data and must never be reachable against real credentials.
        if (!IsSandbox)
            return Result<PlaidSyncSummary>.Failure("Sandbox seeding is only available when Plaid is configured for sandbox.");

        if (seedEngine.ValidateMonths(months) is string monthsError)
            return Result<PlaidSyncSummary>.Failure(monthsError);

        var now = DateTime.UtcNow;
        var currentMonth = new DateTime(now.Year, now.Month, 1);

        // Same selection rule as the dashboard: the newest plan that has taken effect.
        var plans = await budgetPlanAccessor.GetByUserIdAsync(userId);
        var plan = budgetPlanEngine.SelectEffectivePlan(plans, currentMonth);

        if (plan is null)
            return Result<PlaidSyncSummary>.Failure("Create an active budget plan first — the seed is derived from it.");

        var categoryNames = (await categoryAccessor.GetByUserIdAsync(userId))
            .ToDictionary(c => c.Id, c => c.Name);

        var lines = seedEngine.BuildLines(plan, categoryNames);

        if (lines.Count == 0)
            return Result<PlaidSyncSummary>.Failure("The active plan has no expense entries to derive transactions from.");

        var through = DateOnly.FromDateTime(now);
        var from = DateOnly.FromDateTime(currentMonth.AddMonths(-(months - 1)));

        var config = seedEngine.BuildConfig(lines, plan.NetIncomeMonthly, from, through);

        string publicToken;
        try
        {
            publicToken = await plaidAccessor.CreateSandboxPublicTokenAsync(config, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.SandboxSeedTokenFailed(ex);
            return Result<PlaidSyncSummary>.Failure("Could not create the sandbox item. Check the Plaid sandbox credentials.");
        }

        // Captured before the exchange so the newly seeded item is never the one replaced. Users may link many
        // banks, so only the most recent one (the previous seed or stock sandbox link) is retired.
        var activeBefore = await itemAccessor.GetAllActiveByUserIdAsync(userId);
        var previousItem = seedEngine.SelectItemToReplace(activeBefore);

        // Every seed shares an institution and override_accounts, so while the previous seed is active the
        // exchange's IsAlreadyLinked check rejects the new one. Take it out of the active set first; its Plaid
        // Item stays alive until the new one is persisted, so a failed exchange can simply restore it.
        AccessTokenLookup? previousToken = null;
        if (previousItem is not null)
        {
            previousToken = await itemAccessor.GetActiveAccessTokenAsync(userId, previousItem.Id);
            await itemAccessor.DeactivateAsync(userId, previousItem.Id);
        }

        // Deliberately reuses the real link path, so seeded data exercises the same mapping,
        // dedupe and persistence code a genuine connection would. It bumps the data version for what it writes.
        if (previousItem is null)
            return await LinkAsync(userId, publicToken);

        try
        {
            var seeded = await LinkAsync(userId, publicToken);

            // A failed initial sync still leaves the new item persisted, so success alone does not decide this.
            if (seeded.IsSuccess || await NewItemWasPersistedAsync(userId, activeBefore))
                await RevokePreviousItemAsync(previousItem.Id, previousToken!, cancellationToken);
            else
                await RestorePreviousItemAsync(userId, previousItem.Id);

            return seeded;
        }
        finally
        {
            // The previous item was taken offline above, so the user's connections changed whatever happens next.
            await dataVersion.BumpAsync(userId);
        }
    }

    /// <inheritdoc />
    public async Task<Result> ResetSandboxLoginAsync(int userId, int plaidItemId, CancellationToken cancellationToken = default)
    {
        // Same hard guard as SeedSandboxAsync: forcing a login failure only makes sense against sandbox items.
        if (!IsSandbox)
            return Result.Failure("Sandbox login reset is only available when Plaid is configured for sandbox.");

        var lookup = await itemAccessor.GetActiveAccessTokenAsync(userId, plaidItemId);
        if (lookup.Status == AccessTokenStatus.NotFound)
            return Result.Failure("Bank connection not found");
        if (lookup.Status == AccessTokenStatus.Undecryptable)
            return Result.Failure("A bank connection needs to be reconnected. Disconnect it and link it again.");

        try
        {
            // The NeedsReconnect flag is not set here: the next sync hits ITEM_LOGIN_REQUIRED and sets it,
            // which exercises the real detection path.
            await plaidAccessor.ResetSandboxLoginAsync(lookup.AccessToken!, cancellationToken);
            return Result.Success();
        }
        catch (Exception ex)
        {
            logger.SandboxResetLoginFailed(ex, plaidItemId);
            return Result.Failure("Could not reset the sandbox login. Check the Plaid sandbox credentials.");
        }
    }

    private bool IsSandbox => string.Equals(_options.Environment, "sandbox", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Exchanges <paramref name="publicToken"/>, persists the new item alongside any existing ones and runs its
    /// initial sync. Shared by Link and sandbox seeding so seeded data takes exactly the real path.
    /// </summary>
    private async Task<Result<PlaidSyncSummary>> LinkAsync(int userId, string publicToken)
    {
        PlaidExchangeResult exchange;
        try
        {
            exchange = await plaidAccessor.ExchangePublicTokenAsync(publicToken);
        }
        catch (Exception)
        {
            return Result<PlaidSyncSummary>.Failure(LinkFailedMessage);
        }

        // From here the exchange has created a billable Item at Plaid. Every way out that doesn't keep it revokes it,
        // since no row would reference it and nothing else would ever remove it.
        var (accessToken, plaidItemId) = (exchange.AccessToken, exchange.ItemId);

        // Fetch — metadata + accounts
        PlaidItemMetadata metadata;
        IReadOnlyList<PlaidAccountDto> plaidAccounts;
        try
        {
            metadata = await plaidAccessor.GetItemMetadataAsync(accessToken);
            plaidAccounts = await plaidAccessor.GetAccountsAsync(accessToken);
        }
        catch (Exception ex)
        {
            logger.NewItemFetchFailed(ex, plaidItemId);
            await RevokeUnkeptItemAsync(accessToken, plaidItemId);
            return Result<PlaidSyncSummary>.Failure(LinkFailedMessage);
        }

        var allAccounts = new List<Account>();
        var accountSnapshots = new List<PlaidAccount>();
        int newPlaidItemId;
        try
        {
            // Fetch + Compute — refuse a re-link of an active institution before any row is written,
            // so the global unique index on PlaidAccountId is never what rejects it.
            var activeItems = await itemAccessor.GetAllActiveByUserIdAsync(userId);
            if (engine.IsAlreadyLinked(metadata.InstitutionId, plaidAccounts, activeItems))
            {
                await RevokeUnkeptItemAsync(accessToken, plaidItemId);
                return Result<PlaidSyncSummary>.Failure(AlreadyLinkedMessage);
            }

            // Compute — ensure a BudgetTracker account exists for each Plaid account
            allAccounts.AddRange(await accountAccessor.GetByUserIdAsync(userId));

            foreach (var plaidAcct in plaidAccounts)
            {
                var existingId = engine.FindBudgetTrackerAccountId(plaidAcct, metadata.InstitutionName, allAccounts);
                if (existingId is null)
                {
                    var newAccount = engine.BuildBudgetTrackerAccount(plaidAcct, metadata.InstitutionName, userId);
                    var newId = await accountAccessor.CreateAsync(newAccount);
                    newAccount.Id = newId;
                    allAccounts.Add(newAccount);
                }

                accountSnapshots.Add(new PlaidAccount
                {
                    PlaidAccountId = plaidAcct.AccountId,
                    Mask = plaidAcct.Mask,
                    Name = plaidAcct.Name,
                    AccountType = plaidAcct.Type,
                    AccountSubtype = plaidAcct.Subtype,
                    CurrentBalance = plaidAcct.CurrentBalance
                });
            }

            // Persist — add the new item (existing connections stay active) + snapshot of Plaid accounts
            newPlaidItemId = await itemAccessor.AddAsync(
                userId,
                accessToken,
                plaidItemId,
                metadata.InstitutionId,
                metadata.InstitutionName,
                metadata.ConsentExpiresAt,
                accountSnapshots);
        }
        catch (Exception ex)
        {
            logger.PersistNewItemFailed(ex, plaidItemId);
            await RevokeUnkeptItemAsync(accessToken, plaidItemId);
            return Result<PlaidSyncSummary>.Failure("Could not save the new bank connection. Please try again.");
        }

        // The new connection is visible now, even if the initial sync below fails.
        await dataVersion.BumpAsync(userId);

        // Initial sync (~30 days delivered automatically by Plaid via /transactions/sync with null cursor)
        // The bank is saved whatever happens here, so a failure has to say that: linking again would only be refused.
        try
        {
            var synced = await RunSyncAsync(userId, newPlaidItemId, accessToken, cursor: null, metadata.InstitutionName, allAccounts, accountSnapshots);
            return synced.IsSuccess ? synced : Result<PlaidSyncSummary>.Failure(LinkedButNotSyncedMessage);
        }
        catch (Exception ex)
        {
            logger.OnDemandSyncFailed(ex, newPlaidItemId);
            return Result<PlaidSyncSummary>.Failure(LinkedButNotSyncedMessage);
        }
    }

    /// <inheritdoc />
    public async Task<Result<PlaidSyncSummary>> SyncAsync(int userId, int? staleAfterHours = null)
    {
        // Fetch
        var items = await itemAccessor.GetAllActiveByUserIdAsync(userId);

        // Compute
        var now = DateTime.UtcNow;
        var due = engine.SelectItemsDueForSync(items, now, staleAfterHours);
        if (!due.IsSuccess)
            return Result<PlaidSyncSummary>.Failure(due.Error!);

        if (due.Value!.Count == 0)
            return Result<PlaidSyncSummary>.Success(new PlaidSyncSummary(0, 0, 0, now));

        // Persist — each item syncs independently so one broken bank never blocks the others.
        int inserted = 0, updated = 0, removed = 0;
        DateTime? syncedAt = null;
        string? firstError = null;

        foreach (var item in due.Value)
        {
            Result<PlaidSyncSummary> result;
            try
            {
                result = await SyncItemAsync(item);
            }
            catch (Exception ex)
            {
                logger.OnDemandSyncFailed(ex, item.Id);
                result = Result<PlaidSyncSummary>.Failure("Could not refresh transactions right now. Please try again.");
            }

            if (!result.IsSuccess)
            {
                firstError ??= result.Error;
                continue;
            }

            inserted += result.Value!.Inserted;
            updated += result.Value.Updated;
            removed += result.Value.Removed;
            syncedAt = result.Value.SyncedAt;
        }

        return syncedAt is DateTime completedAt
            ? Result<PlaidSyncSummary>.Success(new PlaidSyncSummary(inserted, updated, removed, completedAt))
            : Result<PlaidSyncSummary>.Failure(firstError!);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PlaidConnectionView>> GetConnectionsAsync(int userId)
    {
        var items = await itemAccessor.GetAllActiveByUserIdAsync(userId);

        return items
            .Select(item => new PlaidConnectionView(
                item.Id,
                item.InstitutionName,
                // Stored as UTC but read back unspecified; marking it makes the JSON carry a Z, so browsers show local time.
                item.LastSyncedAt is DateTime synced ? DateTime.SpecifyKind(synced, DateTimeKind.Utc) : null,
                item.Accounts.Select(a => new PlaidLinkedAccountView(a.PlaidAccountId, a.Name, a.Mask, a.AccountType, a.CurrentBalance)).ToList(),
                item.NeedsReconnect))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<Result> DisconnectAsync(int userId, int plaidItemId, bool deleteTransactions)
    {
        var lookup = await itemAccessor.GetActiveAccessTokenAsync(userId, plaidItemId);
        switch (lookup.Status)
        {
            case AccessTokenStatus.NotFound:
                return Result.Failure(ConnectionNotFoundMessage);

            case AccessTokenStatus.Undecryptable:
                // Without the token Plaid cannot be told to stop billing; the user still needs to be able to unlink.
                logger.DisconnectTokenUndecryptable(plaidItemId);
                break;

            case AccessTokenStatus.Found:
                try
                {
                    await plaidAccessor.RemoveItemAsync(lookup.AccessToken!);
                }
                catch (Exception ex)
                {
                    // Best-effort: deactivate locally even if Plaid is unreachable.
                    logger.ItemRemoveFailed(ex, plaidItemId);
                }
                break;
        }

        // Credentials first, so a failure deleting rows below never leaves a live connection behind.
        if (await itemAccessor.DisconnectAsync(userId, plaidItemId) is not { } plaidAccountIds)
            return Result.Failure(ConnectionNotFoundMessage);

        try
        {
            if (deleteTransactions && plaidAccountIds.Count > 0)
            {
                await transactionAccessor.DeleteImportedByPlaidAccountIdsAsync(userId, plaidAccountIds);
                // A deleted leg's partner on another bank is left as half a transfer; re-pairing reverts it.
                await PairOwnAccountTransfersAsync(userId, (await categoryAccessor.GetByUserIdAsync(userId)).ToList());
            }
            else if (plaidAccountIds.Count > 0)
            {
                // Kept history is the posted history: with the bank gone a pending row can never settle, so it would
                // stay pending, and count as spending, forever.
                await transactionAccessor.DeletePendingImportedByPlaidAccountIdsAsync(userId, plaidAccountIds);
            }
        }
        finally
        {
            await dataVersion.BumpAsync(userId);
        }

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> MarkReconnectedAsync(int userId, int plaidItemId)
    {
        var items = await itemAccessor.GetAllActiveByUserIdAsync(userId);
        if (items.All(i => i.Id != plaidItemId))
            return Result.Failure(ConnectionNotFoundMessage);

        await itemAccessor.SetNeedsReconnectAsync(plaidItemId, false);
        await dataVersion.BumpAsync(userId);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> HandleWebhookAsync(string plaidVerificationJwt, string rawBody)
    {
        // Verify — extract kid, fetch the matching JWK, verify signature + freshness + body hash.
        // ANY failure is a silent no-op success so the endpoint returns a neutral 200 that leaks nothing.
        var keyId = webhookEngine.ExtractKeyId(plaidVerificationJwt);
        if (keyId is null)
            return Result.Success();

        PlaidJwkDto jwk;
        try
        {
            jwk = await plaidAccessor.GetWebhookVerificationKeyAsync(keyId);
        }
        catch (Exception)
        {
            return Result.Success();
        }

        if (!webhookEngine.VerifyWebhook(plaidVerificationJwt, jwk, rawBody))
            return Result.Success();

        // Parse — act only on actionable TRANSACTIONS and ITEM login events; everything else is a no-op success.
        var (itemId, action) = ParseWebhook(rawBody);
        if (action == WebhookAction.None)
            return Result.Success();

        var item = await itemAccessor.GetByPlaidItemIdAsync(itemId);
        if (item is null)
            return Result.Success();

        if (action != WebhookAction.Sync)
        {
            await itemAccessor.SetNeedsReconnectAsync(item.Id, action == WebhookAction.FlagReconnect);
            await dataVersion.BumpAsync(item.UserId);
            return Result.Success();
        }

        // An undecryptable token will not heal on a Plaid retry, so it is acknowledged rather than failed.
        var lookup = await itemAccessor.GetAccessTokenByPlaidItemIdAsync(item.PlaidItemId);
        if (lookup.Status == AccessTokenStatus.Undecryptable)
            LogUndecryptableSkip(item.Id);
        if (lookup.AccessToken is not { } accessToken)
            return Result.Success();

        var sync = await SyncItemWithTokenAsync(item, accessToken);
        return sync.IsSuccess ? Result.Success() : Result.Failure(sync.Error!);
    }

    /// <inheritdoc />
    public async Task<Result> SweepAllAsync()
    {
        var items = await itemAccessor.GetAllActiveAsync();
        var registerWebhook = !string.IsNullOrWhiteSpace(_options.WebhookUrl);

        foreach (var item in items)
        {
            try
            {
                var lookup = await itemAccessor.GetAccessTokenByPlaidItemIdAsync(item.PlaidItemId);
                if (lookup.Status == AccessTokenStatus.Undecryptable)
                    LogUndecryptableSkip(item.Id);
                if (lookup.AccessToken is not { } accessToken)
                    continue;

                // Register the webhook on pre-existing links (those created before WebhookUrl was set).
                // Best-effort in its OWN try/catch: a transient /item/webhook/update failure must never
                // skip this item's actual sync, which is the sweep's primary job.
                if (registerWebhook)
                {
                    try
                    {
                        await plaidAccessor.UpdateWebhookAsync(accessToken);
                    }
                    catch (Exception ex)
                    {
                        logger.WebhookRegistrationFailed(ex, item.Id);
                    }
                }

                var userAccounts = await accountAccessor.GetByUserIdAsync(item.UserId);
                await RunSyncAsync(item.UserId, item.Id, accessToken, item.SyncCursor, item.InstitutionName, userAccounts, item.Accounts.ToList());
            }
            catch (Exception ex)
            {
                // One bad item must not abort the sweep. Never log the token/body.
                logger.SweepSyncFailed(ex, item.Id);
            }
        }

        return Result.Success();
    }

    /// <summary>
    /// Shared per-item sync: load the decrypted token (by Plaid item_id) and the user's accounts,
    /// then delegate to <see cref="RunSyncAsync"/>. Used by on-demand sync.
    /// </summary>
    private async Task<Result<PlaidSyncSummary>> SyncItemAsync(PlaidItem item)
    {
        var lookup = await itemAccessor.GetAccessTokenByPlaidItemIdAsync(item.PlaidItemId);
        if (lookup.Status == AccessTokenStatus.Undecryptable)
        {
            LogUndecryptableSkip(item.Id);
            return Result<PlaidSyncSummary>.Failure(ReconnectMessage);
        }

        if (lookup.AccessToken is not { } accessToken)
            return Result<PlaidSyncSummary>.Failure("No active bank connection to sync");

        return await SyncItemWithTokenAsync(item, accessToken);
    }

    private async Task<Result<PlaidSyncSummary>> SyncItemWithTokenAsync(PlaidItem item, string accessToken)
    {
        var userAccounts = await accountAccessor.GetByUserIdAsync(item.UserId);
        return await RunSyncAsync(item.UserId, item.Id, accessToken, item.SyncCursor, item.InstitutionName, userAccounts, item.Accounts.ToList());
    }

    private void LogUndecryptableSkip(int plaidItemId) =>
        logger.SyncTokenUndecryptable(plaidItemId);

    /// <summary>
    /// Best-effort <c>/item/remove</c> for an item that was exchanged but will not be kept. The exchange already
    /// created a billable Item at Plaid, so it must be revoked; a failure is logged and never surfaced to the user.
    /// </summary>
    private async Task RevokeUnkeptItemAsync(string accessToken, string plaidItemId)
    {
        try
        {
            await plaidAccessor.RemoveItemAsync(accessToken);
        }
        catch (Exception ex)
        {
            logger.UnkeptItemRemoveFailed(ex, plaidItemId);
        }
    }

    /// <summary>Request a Link token from Plaid; with <paramref name="accessToken"/> it opens Link in update mode.</summary>
    private async Task<bool> NewItemWasPersistedAsync(int userId, IReadOnlyList<PlaidItem> activeBefore)
    {
        var knownIds = activeBefore.Select(i => i.Id).ToHashSet();
        return (await itemAccessor.GetAllActiveByUserIdAsync(userId)).Any(i => !knownIds.Contains(i.Id));
    }

    /// <summary>Best-effort <c>/item/remove</c> for the already-deactivated previous item.</summary>
    private async Task RevokePreviousItemAsync(int plaidItemId, AccessTokenLookup lookup, CancellationToken cancellationToken)
    {
        if (lookup.Status == AccessTokenStatus.Undecryptable)
        {
            logger.SandboxSeedTokenUndecryptable(plaidItemId);
        }

        if (lookup.AccessToken is not { } accessToken)
            return;

        try
        {
            await plaidAccessor.RemoveItemAsync(accessToken, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.SandboxSeedRevokeFailed(ex, plaidItemId);
        }
    }

    /// <summary>
    /// Undoes the pre-exchange deactivation. If that also fails the previous item is merely left inactive: its Plaid
    /// Item was never removed and its rows are intact, so the user can seed or link again.
    /// </summary>
    private async Task RestorePreviousItemAsync(int userId, int plaidItemId)
    {
        try
        {
            await itemAccessor.ReactivateAsync(userId, plaidItemId);
        }
        catch (Exception ex)
        {
            logger.SandboxSeedRestoreFailed(ex, plaidItemId);
        }
    }

    private async Task<Result<PlaidLinkTokenResult>> RequestLinkTokenAsync(string cognitoSub, string? accessToken)
    {
        try
        {
            var token = await plaidAccessor.CreateLinkTokenAsync(cognitoSub, accessToken);
            return Result<PlaidLinkTokenResult>.Success(token);
        }
        catch (Exception ex)
        {
            // PlaidApiException's message is sanitized (error_code/error_message only), so it is safe to log.
            logger.LinkTokenCreateFailed(ex, accessToken is not null);
            // Plain-language error per AC-9 — never echo upstream message (may contain secret/access_token).
            return Result<PlaidLinkTokenResult>.Failure("Unable to start bank link right now. Please try again in a moment.");
        }
    }

    /// <summary>
    /// Parse a webhook body into the Plaid <c>item_id</c> it concerns and the action it warrants: an actionable
    /// <c>TRANSACTIONS</c> event syncs; an <c>ITEM</c> event reporting a broken or expiring login flags the item for
    /// reconnect, and <c>LOGIN_REPAIRED</c> clears the flag. Malformed JSON or any other event yields
    /// <see cref="WebhookAction.None"/>.
    /// </summary>
    private static (string ItemId, WebhookAction Action) ParseWebhook(string rawBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (ReadString(root, "item_id") is not { } itemId)
                return (string.Empty, WebhookAction.None);

            var action = (ReadString(root, "webhook_type"), ReadString(root, "webhook_code")) switch
            {
                ("TRANSACTIONS", { } code) when ActionableTransactionCodes.Contains(code) => WebhookAction.Sync,
                ("ITEM", "ERROR") when root.TryGetProperty("error", out var error) &&
                                       ReadString(error, "error_code") == LoginRequiredErrorCode => WebhookAction.FlagReconnect,
                ("ITEM", { } code) when ReconnectItemCodes.Contains(code) => WebhookAction.FlagReconnect,
                ("ITEM", "LOGIN_REPAIRED") => WebhookAction.ClearReconnect,
                _ => WebhookAction.None
            };
            return (itemId, action);
        }
        catch (JsonException)
        {
            return (string.Empty, WebhookAction.None);
        }
    }

    /// <summary>
    /// The string value of <paramref name="name"/>, or null when <paramref name="element"/> is not an object or the
    /// property is missing or not a string — so an unexpected shape reads as "absent" instead of throwing.
    /// </summary>
    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    /// <summary>
    /// Runs one sync of one item and records the sync metric event (outcome, counts, duration) however it ends.
    /// Every sync goes through here: the post-exchange sync, on-demand Refresh, webhooks and the sweep.
    /// </summary>
    private async Task<Result<PlaidSyncSummary>> RunSyncAsync(
        int userId,
        int plaidItemId,
        string accessToken,
        string? cursor,
        string institutionName,
        IReadOnlyList<Account> accountsLookup,
        IReadOnlyList<PlaidAccount> plaidAccountSnapshots)
    {
        var started = Stopwatch.GetTimestamp();
        long ElapsedMs() => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        try
        {
            var (result, outcome) = await FetchAndSaveAsync(userId, plaidItemId, accessToken, cursor, institutionName, accountsLookup, plaidAccountSnapshots);
            var summary = result.Value;
            logger.SyncFinished(plaidItemId, outcome, summary?.Inserted ?? 0, summary?.Updated ?? 0, summary?.Removed ?? 0, ElapsedMs());
            return result;
        }
        catch (Exception)
        {
            // The caller logs the exception; this only records that the sync did not finish.
            logger.SyncFinished(plaidItemId, PlaidSyncOutcome.Faulted, 0, 0, 0, ElapsedMs());
            throw;
        }
    }

    /// <summary>
    /// Shared sync routine: pull deltas, map via the engine, upsert by Plaid id, delete removed,
    /// then persist the next cursor. Used for both the initial post-exchange sync and the on-demand Refresh.
    /// </summary>
    private async Task<(Result<PlaidSyncSummary> Result, PlaidSyncOutcome Outcome)> FetchAndSaveAsync(
        int userId,
        int plaidItemId,
        string accessToken,
        string? cursor,
        string institutionName,
        IReadOnlyList<Account> accountsLookup,
        IReadOnlyList<PlaidAccount> plaidAccountSnapshots)
    {
        PlaidSyncResult syncResult;
        try
        {
            syncResult = await plaidAccessor.SyncTransactionsAsync(accessToken, cursor);
        }
        catch (PlaidApiException ex) when (ex.ErrorCode == LoginRequiredErrorCode)
        {
            // The bank wants the user to sign in again; the flag makes the client offer update-mode Link (Reconnect).
            await itemAccessor.SetNeedsReconnectAsync(plaidItemId, true);
            await dataVersion.BumpAsync(userId);
            return (Result<PlaidSyncSummary>.Failure(LoginRequiredMessage), PlaidSyncOutcome.LoginRequired);
        }
        catch (Exception)
        {
            return (Result<PlaidSyncSummary>.Failure("Could not refresh transactions right now. Please try again."), PlaidSyncOutcome.FetchFailed);
        }

        // Rows the engine rejects ($0) join Plaid's removals: never inserted when new, deleted when they
        // modify a row already imported. Upserting them would trip CK_Transactions_NonZeroAmount and fail the batch.
        var changesByImportable = syncResult.Added.Concat(syncResult.Modified).ToLookup(engine.IsImportable);
        var changes = changesByImportable[true].ToList();
        var idsToDelete = syncResult.RemovedTransactionIds
            .Concat(changesByImportable[false].Select(t => t.TransactionId))
            .ToList();
        var mapped = new List<Transaction>(changes.Count);

        // Plaid sends a suggested category on every transaction; resolving it here is what lets
        // imported rows reach BudgetAnalysisEngine, which groups purely by CategoryId (BUD-9).
        var userCategories = (await categoryAccessor.GetByUserIdAsync(userId)).ToList();

        // A new user has no categories, so nothing would file and the budget guide would have nothing to suggest. Until
        // they save a budget they are still setting up, so Plaid's later history (which can bring new kinds of spending)
        // gets starters too; after that the categories are theirs and are left alone.
        var starters = engine.StarterCategories(userId, changes.Select(t => t.PersonalFinanceCategoryPrimary), userCategories);
        if (starters.Count > 0 && (userCategories.Count == 0 || !(await budgetPlanAccessor.GetByUserIdAsync(userId)).Any()))
            userCategories = await CreateCategoriesAsync(userId, starters);

        // A category the user picked sticks across syncs (the accessor never overwrites it), so a re-delivered row is
        // classified against that category rather than Plaid's suggestion. A posted row that settles a pending one is
        // new to us, so the pending row it replaces is read too, for its category and note (QA M5).
        IReadOnlyDictionary<string, Transaction> existingByPlaidId = changes.Count == 0
            ? new Dictionary<string, Transaction>()
            : (await transactionAccessor.GetByPlaidTransactionIdsAsync(
                    userId, changes.Select(t => t.TransactionId).Concat(changes.Select(t => t.PendingTransactionId).OfType<string>())))
                .ToDictionary(t => t.PlaidTransactionId!);

        // A row still uncategorized follows how the user last filed its payee, ahead of Plaid's suggestion. Only this
        // batch's payees are looked up.
        IReadOnlyDictionary<string, int> categoryByPayee = changes.Count == 0
            ? new Dictionary<string, int>()
            : await transactionAccessor.GetLatestCategoryByPayeeAsync(
                userId, changes.Select(engine.ResolvePayee).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        // The user's explicit payee rules come first for a row that is still uncategorized (BUD-24).
        IReadOnlyList<CategoryRule> rules = changes.Count == 0 ? [] : await ruleAccessor.GetByUserIdAsync(userId);

        foreach (var plaidTxn in changes)
        {
            var matchingSnapshot = plaidAccountSnapshots.FirstOrDefault(a => a.PlaidAccountId == plaidTxn.AccountId);
            if (matchingSnapshot is null)
                continue;

            var plaidAcctDto = new PlaidAccountDto(
                matchingSnapshot.PlaidAccountId,
                matchingSnapshot.Name,
                matchingSnapshot.Mask,
                matchingSnapshot.AccountType,
                matchingSnapshot.AccountSubtype);

            var resolvedAccountId = engine.ResolveBudgetTrackerAccountId(plaidAcctDto, institutionName, accountsLookup);
            if (resolvedAccountId is null)
                continue; // Defensive — exchange flow ensures one exists; skip orphans rather than crash.

            var prior = engine.PriorRow(plaidTxn, existingByPlaidId);
            var categoryId = prior?.CategoryId
                             ?? ruleEngine.FindMatch(engine.ResolvePayee(plaidTxn), rules)?.CategoryId
                             ?? engine.ResolveCategoryId(plaidTxn, userCategories, categoryByPayee);
            var categoryType = userCategories.FirstOrDefault(c => c.Id == categoryId)?.CategoryType;
            mapped.Add(engine.MapToBudgetTrackerTransaction(plaidTxn, resolvedAccountId.Value, categoryId, categoryType, prior?.Notes));
        }

        var (inserted, updated) = await transactionAccessor.UpsertImportedAsync(userId, mapped);
        var removed = 0;
        DateTime syncedAt;
        try
        {
            if (idsToDelete.Count > 0)
            {
                removed = await transactionAccessor.DeleteByPlaidTransactionIdsAsync(userId, idsToDelete);
            }

            // Plaid's cached balances ride along on /transactions/sync for free (/accounts/balance/get is billed).
            if (syncResult.Accounts is { Count: > 0 } accounts)
                await itemAccessor.UpdateBalancesAsync(plaidItemId, accounts);

            syncedAt = DateTime.UtcNow;
            await itemAccessor.UpdateSyncStateAsync(plaidItemId, syncResult.NextCursor, syncedAt);

            await PairOwnAccountTransfersAsync(userId, userCategories);
        }
        finally
        {
            // The upsert has committed by here, so bump even when a later write throws (the exception still propagates):
            // webhook, sweep and sync-on-open callers never invalidate client caches themselves. Also bumped on a
            // completed sync with no rows, since the sync time and balances shown have changed. BumpAsync never throws.
            await dataVersion.BumpAsync(userId);
        }

        return (Result<PlaidSyncSummary>.Success(new PlaidSyncSummary(inserted, updated, removed, syncedAt)), PlaidSyncOutcome.Completed);
    }

    /// <summary>Saves the starter categories and returns the user's categories after.</summary>
    private async Task<List<Category>> CreateCategoriesAsync(int userId, IReadOnlyList<Category> starters)
    {
        foreach (var starter in starters)
        {
            try
            {
                await categoryAccessor.CreateAsync(starter);
            }
            catch (UniqueNameViolationException)
            {
                // Another bank's sync for this user created it first; the re-read below picks it up.
            }
        }

        return (await categoryAccessor.GetByUserIdAsync(userId)).ToList();
    }

    /// <summary>
    /// Re-pair every money movement between the user's own linked cash accounts from scratch, so a leg that lands in a
    /// later sync (or on another bank) still pairs, older history is back-filled, and a leg whose partner Plaid removed,
    /// or another leg took, reverts. Pairing is one oldest-first walk over the whole history, so it cannot be narrowed to
    /// the days a sync touched without risking an orphaned Transfer leg. Best-effort: the sync itself has already been
    /// saved, and the next sync retries.
    /// </summary>
    private async Task PairOwnAccountTransfersAsync(int userId, IReadOnlyList<Category> userCategories)
    {
        try
        {
            var candidates = await transactionAccessor.GetTransferCandidatesAsync(userId, engine.TransferCategories);
            if (candidates.Count == 0)
                return;

            var linkedAccounts = (await itemAccessor.GetAllActiveByUserIdAsync(userId)).SelectMany(i => i.Accounts).ToList();
            var updates = engine.ReconcileOwnAccountTransfers(candidates, linkedAccounts, userCategories);
            if (updates.Count > 0)
                await transactionAccessor.ApplyTransferUpdatesAsync(updates);
        }
        catch (Exception ex)
        {
            logger.TransferPairingFailed(ex, userId);
        }
    }
}
