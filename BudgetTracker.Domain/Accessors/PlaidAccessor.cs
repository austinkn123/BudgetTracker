using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Plaid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace BudgetTracker.Domain.Accessors;

/// <summary>
/// Typed-HttpClient accessor for the Plaid REST API.
/// Sends client_id/secret on every request and returns plain DTOs. No business logic, no persistence.
/// </summary>
public class PlaidAccessor : IPlaidAccessor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// TTL for a cached webhook verification key. Plaid rotates these keys very rarely, so a few hours
    /// is safe; caching removes the per-webhook round-trip so forged (locally-rejected) and
    /// valid-but-unknown requests no longer differ in latency (closes the timing oracle).
    /// </summary>
    private static readonly TimeSpan JwkCacheTtl = TimeSpan.FromHours(6);

    private const string JwkCacheKeyPrefix = "plaid:jwk:";

    private readonly HttpClient _http;
    private readonly PlaidOptions _options;
    private readonly IMemoryCache _cache;

    /// <summary>
    /// Initializes the accessor. <paramref name="http"/> is configured by DI with the Plaid BaseUrl.
    /// </summary>
    public PlaidAccessor(HttpClient http, IOptions<PlaidOptions> options, IMemoryCache cache)
    {
        _http = http;
        _options = options.Value;
        _cache = cache;
    }

    /// <inheritdoc />
    public async Task<PlaidLinkTokenResult> CreateLinkTokenAsync(string clientUserId, string? accessToken = null, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            client_name = "BudgetTracker",
            country_codes = new[] { "US" },
            language = "en",
            user = new { client_user_id = clientUserId },
            // Update mode: access_token names the item to repair, and Plaid requires products to be absent.
            access_token = accessToken,
            products = accessToken is null ? new[] { "transactions" } : null,
            // History depth is fixed when the item is linked and cannot be raised later, so request Plaid's max (730).
            transactions = accessToken is null ? new { days_requested = 730 } : null,
            // Pass null (not "") when unset so JsonOptions.WhenWritingNull omits it entirely —
            // Plaid rejects an empty webhook string, and sandbox without a tunnel must still work.
            webhook = string.IsNullOrWhiteSpace(_options.WebhookUrl) ? null : _options.WebhookUrl,
            // Same idiom: Plaid rejects a redirect_uri that is not allow-listed in the Dashboard.
            redirect_uri = string.IsNullOrWhiteSpace(_options.RedirectUri) ? null : _options.RedirectUri
        };

        var response = await PostAsync("/link/token/create", body, cancellationToken);
        var linkToken = response.GetProperty("link_token").GetString()
            ?? throw new InvalidOperationException("Plaid response missing link_token");
        var expiration = response.GetProperty("expiration").GetDateTime();
        return new PlaidLinkTokenResult(linkToken, expiration);
    }

    /// <inheritdoc />
    public async Task<string> CreateSandboxPublicTokenAsync(string customUserJson, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            // ins_109508 is Plaid's canonical Sandbox institution ("First Platypus Bank").
            institution_id = "ins_109508",
            initial_products = new[] { "transactions" },
            options = new
            {
                // The custom-user handshake: the "password" IS the configuration document.
                override_username = "user_custom",
                override_password = customUserJson,
                webhook = string.IsNullOrWhiteSpace(_options.WebhookUrl) ? null : _options.WebhookUrl
            }
        };

        var response = await PostAsync("/sandbox/public_token/create", body, cancellationToken);
        return response.GetProperty("public_token").GetString()
            ?? throw new InvalidOperationException("Plaid response missing public_token");
    }

    /// <inheritdoc />
    public async Task<PlaidExchangeResult> ExchangePublicTokenAsync(string publicToken, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            public_token = publicToken
        };

        var response = await PostAsync("/item/public_token/exchange", body, cancellationToken);
        var accessToken = response.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Plaid response missing access_token");
        var itemId = response.GetProperty("item_id").GetString()
            ?? throw new InvalidOperationException("Plaid response missing item_id");
        return new PlaidExchangeResult(accessToken, itemId);
    }

    /// <inheritdoc />
    public async Task<PlaidItemMetadata> GetItemMetadataAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            access_token = accessToken
        };

        var itemResponse = await PostAsync("/item/get", body, cancellationToken);
        var item = itemResponse.GetProperty("item");
        var itemId = item.GetProperty("item_id").GetString() ?? string.Empty;
        var institutionId = item.TryGetProperty("institution_id", out var instProp) && instProp.ValueKind != JsonValueKind.Null
            ? instProp.GetString() ?? string.Empty
            : string.Empty;

        DateTime? consentExpiresAt = null;
        if (item.TryGetProperty("consent_expiration_time", out var consentProp) && consentProp.ValueKind != JsonValueKind.Null)
        {
            if (consentProp.TryGetDateTime(out var consent))
                consentExpiresAt = consent;
        }

        var institutionName = "Unknown Institution";
        if (!string.IsNullOrEmpty(institutionId))
        {
            var instBody = new
            {
                client_id = _options.ClientId,
                secret = _options.Secret,
                institution_id = institutionId,
                country_codes = new[] { "US" }
            };
            var instResponse = await PostAsync("/institutions/get_by_id", instBody, cancellationToken);
            institutionName = instResponse.GetProperty("institution").GetProperty("name").GetString() ?? "Unknown Institution";
        }

        return new PlaidItemMetadata(itemId, institutionId, institutionName, consentExpiresAt);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PlaidAccountDto>> GetAccountsAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            access_token = accessToken
        };

        var response = await PostAsync("/accounts/get", body, cancellationToken);
        var accounts = new List<PlaidAccountDto>();
        foreach (var element in response.GetProperty("accounts").EnumerateArray())
        {
            accounts.Add(ReadAccount(element));
        }
        return accounts;
    }

    /// <inheritdoc />
    public async Task<PlaidSyncResult> SyncTransactionsAsync(string accessToken, string? cursor, CancellationToken cancellationToken = default)
    {
        var added = new List<PlaidTransactionDto>();
        var modified = new List<PlaidTransactionDto>();
        var removed = new List<string>();
        var accounts = new Dictionary<string, PlaidAccountDto>();
        var nextCursor = cursor;
        bool hasMore;

        do
        {
            var body = new
            {
                client_id = _options.ClientId,
                secret = _options.Secret,
                access_token = accessToken,
                cursor = nextCursor,
                count = 500
            };

            var response = await PostAsync("/transactions/sync", body, cancellationToken);

            foreach (var element in response.GetProperty("added").EnumerateArray())
                added.Add(ReadTransaction(element));
            foreach (var element in response.GetProperty("modified").EnumerateArray())
                modified.Add(ReadTransaction(element));
            foreach (var element in response.GetProperty("removed").EnumerateArray())
                removed.Add(element.GetProperty("transaction_id").GetString() ?? string.Empty);

            // Every page repeats the item's accounts with Plaid's cached balances; the latest page wins.
            if (response.TryGetProperty("accounts", out var accountsProp) && accountsProp.ValueKind == JsonValueKind.Array)
                foreach (var element in accountsProp.EnumerateArray())
                {
                    var account = ReadAccount(element);
                    accounts[account.AccountId] = account;
                }

            nextCursor = response.GetProperty("next_cursor").GetString() ?? nextCursor;
            hasMore = response.GetProperty("has_more").GetBoolean();
        } while (hasMore);

        return new PlaidSyncResult(added, modified, removed, nextCursor ?? string.Empty, accounts.Values.ToList());
    }

    /// <inheritdoc />
    public async Task RemoveItemAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            access_token = accessToken
        };

        try
        {
            _ = await PostAsync("/item/remove", body, cancellationToken);
        }
        catch (HttpRequestException)
        {
            // Idempotent: Plaid may return 400/ITEM_NOT_FOUND if already revoked. We ignore.
        }
    }

    /// <inheritdoc />
    public async Task UpdateWebhookAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            access_token = accessToken,
            webhook = _options.WebhookUrl
        };

        _ = await PostAsync("/item/webhook/update", body, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<PlaidJwkDto> GetWebhookVerificationKeyAsync(string keyId, CancellationToken cancellationToken = default)
    {
        // Cache hit → no HTTP round-trip. In steady state (one active kid) there is no per-webhook
        // Plaid call, so forged requests (rejected locally) and valid-but-unknown requests no longer
        // differ in latency — the timing oracle collapses.
        var cacheKey = JwkCacheKeyPrefix + keyId;
        if (_cache.TryGetValue<PlaidJwkDto>(cacheKey, out var cached) && cached is not null)
            return cached;

        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            key_id = keyId
        };

        var response = await PostAsync("/webhook_verification_key/get", body, cancellationToken);
        var key = response.GetProperty("key");

        var jwk = new PlaidJwkDto(
            Kty: ReadString(key, "kty"),
            Crv: ReadString(key, "crv"),
            X: ReadString(key, "x"),
            Y: ReadString(key, "y"),
            Kid: ReadString(key, "kid"),
            Use: ReadString(key, "use"),
            Alg: ReadString(key, "alg"));

        _cache.Set(cacheKey, jwk, JwkCacheTtl);
        return jwk;
    }

    /// <inheritdoc />
    public async Task ResetSandboxLoginAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            client_id = _options.ClientId,
            secret = _options.Secret,
            access_token = accessToken
        };

        _ = await PostAsync("/sandbox/item/reset_login", body, cancellationToken);
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private async Task<JsonElement> PostAsync(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(path, body, JsonOptions, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Plaid error body contains error_code/error_message. Surface a sanitized message —
            // never include the request body (which holds client_id/secret/access_token).
            string? errorCode = null;
            string? errorMessage = null;
            try
            {
                using var errDoc = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                if (errDoc.RootElement.TryGetProperty("error_code", out var codeProp))
                    errorCode = codeProp.GetString();
                if (errDoc.RootElement.TryGetProperty("error_message", out var msgProp))
                    errorMessage = msgProp.GetString();
            }
            catch
            {
                // ignore — fall through with generic message
            }

            throw new PlaidApiException(
                errorCode,
                $"Plaid API error (status {(int)response.StatusCode}): {errorCode ?? "unknown"} — {errorMessage ?? "no details"}",
                response.StatusCode);
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return doc.RootElement.Clone();
    }

    private static PlaidAccountDto ReadAccount(JsonElement element)
    {
        var accountId = element.GetProperty("account_id").GetString() ?? string.Empty;
        var name = element.GetProperty("name").GetString() ?? string.Empty;
        var mask = element.TryGetProperty("mask", out var maskProp) && maskProp.ValueKind == JsonValueKind.String
            ? maskProp.GetString()
            : null;
        var type = element.GetProperty("type").GetString() ?? string.Empty;
        var subtype = element.TryGetProperty("subtype", out var subProp) && subProp.ValueKind == JsonValueKind.String
            ? subProp.GetString()
            : null;
        var currentBalance = element.TryGetProperty("balances", out var balancesProp) &&
                             balancesProp.ValueKind == JsonValueKind.Object &&
                             balancesProp.TryGetProperty("current", out var currentProp) &&
                             currentProp.ValueKind == JsonValueKind.Number
            ? currentProp.GetDecimal()
            : (decimal?)null;
        return new PlaidAccountDto(accountId, name, mask, type, subtype, currentBalance);
    }

    private static PlaidTransactionDto ReadTransaction(JsonElement element)
    {
        var transactionId = element.GetProperty("transaction_id").GetString() ?? string.Empty;
        var accountId = element.GetProperty("account_id").GetString() ?? string.Empty;
        var amount = element.GetProperty("amount").GetDecimal();

        // Plaid returns ISO date strings (YYYY-MM-DD); use DateTime.Parse for tolerance.
        var dateString = element.GetProperty("date").GetString() ?? string.Empty;
        var date = DateTime.Parse(dateString, System.Globalization.CultureInfo.InvariantCulture);

        var merchantName = element.TryGetProperty("merchant_name", out var merchantProp) && merchantProp.ValueKind == JsonValueKind.String
            ? merchantProp.GetString()
            : null;
        var name = element.GetProperty("name").GetString() ?? string.Empty;
        var pending = element.TryGetProperty("pending", out var pendingProp) && pendingProp.GetBoolean();
        var pendingTransactionId = element.TryGetProperty("pending_transaction_id", out var pendingIdProp) &&
                                   pendingIdProp.ValueKind == JsonValueKind.String
            ? pendingIdProp.GetString()
            : null;

        string? pfcPrimary = null;
        string? pfcDetailed = null;
        if (element.TryGetProperty("personal_finance_category", out var pfcProp) && pfcProp.ValueKind == JsonValueKind.Object)
        {
            if (pfcProp.TryGetProperty("primary", out var primaryProp) && primaryProp.ValueKind == JsonValueKind.String)
                pfcPrimary = primaryProp.GetString();
            if (pfcProp.TryGetProperty("detailed", out var detailedProp) && detailedProp.ValueKind == JsonValueKind.String)
                pfcDetailed = detailedProp.GetString();
        }

        return new PlaidTransactionDto(
            transactionId, accountId, amount, date, merchantName, name, pending, pfcPrimary, pfcDetailed, pendingTransactionId);
    }
}
