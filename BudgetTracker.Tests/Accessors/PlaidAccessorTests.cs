using System.Net;
using System.Text;
using System.Text.Json;
using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Plaid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace BudgetTracker.Tests.Accessors;

/// <summary>
/// Tests for <see cref="PlaidAccessor"/>: request-body shape, typed Plaid errors, and webhook-key caching. Uses a
/// counting fake <see cref="HttpMessageHandler"/> as the testable seam (avoids standing up any server/HTTP infra).
/// The caching tests prove the JWK cache removes the per-request Plaid round-trip that produced the
/// webhook-verification timing oracle.
/// </summary>
public class PlaidAccessorTests
{
    private const string JwkJson = """
        {"key":{"kty":"EC","crv":"P-256","x":"abc","y":"def","kid":"kid-1","use":"sig","alg":"ES256"},"request_id":"r1"}
        """;

    private const string LinkTokenJson = """
        {"link_token":"link-sandbox-abc","expiration":"2026-10-10T12:00:00Z","request_id":"r1"}
        """;

    /// <summary>Fake handler that returns a canned response, counts sends, and records the last request body.</summary>
    private sealed class CountingHandler(HttpStatusCode status = HttpStatusCode.OK, string json = JwkJson) : HttpMessageHandler
    {
        public int SendCount { get; private set; }
        public JsonElement LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendCount++;
            LastBody = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static PlaidAccessor BuildAccessor(CountingHandler handler, IMemoryCache cache, string redirectUri = "")
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://sandbox.plaid.com") };
        var options = Options.Create(new PlaidOptions { ClientId = "cid", Secret = "secret", RedirectUri = redirectUri });
        return new PlaidAccessor(http, options, cache);
    }

    // ── CreateLinkTokenAsync ────────────────────────────────────────────────

    [Fact]
    public async Task CreateLinkToken_NewLink_SendsProductsAndNoAccessToken()
    {
        var handler = new CountingHandler(json: LinkTokenJson);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var token = await BuildAccessor(handler, cache).CreateLinkTokenAsync("sub-1");

        Assert.Equal("link-sandbox-abc", token.LinkToken);
        Assert.True(handler.LastBody.TryGetProperty("products", out _));
        Assert.False(handler.LastBody.TryGetProperty("access_token", out _));
    }

    [Fact]
    public async Task CreateLinkToken_UpdateMode_SendsAccessTokenAndOmitsProducts()
    {
        // Plaid update mode: access_token identifies the item to repair, and products must be absent.
        var handler = new CountingHandler(json: LinkTokenJson);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await BuildAccessor(handler, cache).CreateLinkTokenAsync("sub-1", accessToken: "access-token-xyz");

        Assert.Equal("access-token-xyz", handler.LastBody.GetProperty("access_token").GetString());
        Assert.False(handler.LastBody.TryGetProperty("products", out _));
        Assert.Equal("sub-1", handler.LastBody.GetProperty("user").GetProperty("client_user_id").GetString());
    }

    [Fact]
    public async Task CreateLinkToken_NewLink_RequestsMaxTransactionHistory()
    {
        // Plaid fixes the history window at link time (default 90 days), so a new link must ask for the max.
        var handler = new CountingHandler(json: LinkTokenJson);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await BuildAccessor(handler, cache).CreateLinkTokenAsync("sub-1");

        Assert.Equal(730, handler.LastBody.GetProperty("transactions").GetProperty("days_requested").GetInt32());
    }

    [Fact]
    public async Task CreateLinkToken_UpdateMode_OmitsTransactions()
    {
        var handler = new CountingHandler(json: LinkTokenJson);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await BuildAccessor(handler, cache).CreateLinkTokenAsync("sub-1", accessToken: "access-token-xyz");

        Assert.False(handler.LastBody.TryGetProperty("transactions", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("access-token-xyz")]
    public async Task CreateLinkToken_RedirectUriConfigured_SendsRedirectUriInBothModes(string? accessToken)
    {
        var handler = new CountingHandler(json: LinkTokenJson);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var accessor = BuildAccessor(handler, cache, redirectUri: "https://app.example/plaid-oauth");

        await accessor.CreateLinkTokenAsync("sub-1", accessToken);

        Assert.Equal("https://app.example/plaid-oauth", handler.LastBody.GetProperty("redirect_uri").GetString());
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("", "access-token-xyz")]
    [InlineData("   ", "access-token-xyz")]
    public async Task CreateLinkToken_RedirectUriNotConfigured_OmitsRedirectUriInBothModes(string redirectUri, string? accessToken)
    {
        // Plaid rejects a redirect_uri that is not allow-listed, so an unset one must not be sent at all.
        var handler = new CountingHandler(json: LinkTokenJson);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await BuildAccessor(handler, cache, redirectUri).CreateLinkTokenAsync("sub-1", accessToken);

        Assert.False(handler.LastBody.TryGetProperty("redirect_uri", out _));
    }

    // ── Error handling ──────────────────────────────────────────────────────

    [Fact]
    public async Task NonSuccessResponse_ThrowsPlaidApiExceptionWithErrorCodeAndSanitizedMessage()
    {
        var handler = new CountingHandler(HttpStatusCode.BadRequest, """
            {"error_type":"ITEM_ERROR","error_code":"ITEM_LOGIN_REQUIRED","error_message":"the login details of this item have changed"}
            """);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var ex = await Assert.ThrowsAsync<PlaidApiException>(
            () => BuildAccessor(handler, cache).SyncTransactionsAsync("access-token-xyz", cursor: null));

        Assert.Equal("ITEM_LOGIN_REQUIRED", ex.ErrorCode);
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.DoesNotContain("secret", ex.Message);
        Assert.DoesNotContain("access-token-xyz", ex.Message);
    }

    [Fact]
    public async Task NonSuccessResponse_UnparseableBody_ThrowsPlaidApiExceptionWithNullErrorCode()
    {
        var handler = new CountingHandler(HttpStatusCode.InternalServerError, "<html>bad gateway</html>");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var ex = await Assert.ThrowsAsync<PlaidApiException>(() => BuildAccessor(handler, cache).CreateLinkTokenAsync("sub-1"));

        Assert.Null(ex.ErrorCode);
    }

    [Fact]
    public async Task ResetSandboxLogin_PostsAccessToken()
    {
        var handler = new CountingHandler(json: """{"reset_login":true,"request_id":"r1"}""");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await BuildAccessor(handler, cache).ResetSandboxLoginAsync("access-token-xyz");

        Assert.Equal(1, handler.SendCount);
        Assert.Equal("access-token-xyz", handler.LastBody.GetProperty("access_token").GetString());
    }

    // ── GetWebhookVerificationKeyAsync ──────────────────────────────────────

    [Fact]
    public async Task GetWebhookVerificationKey_SecondCallSameKid_DoesNotReHitNetwork()
    {
        var handler = new CountingHandler();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var accessor = BuildAccessor(handler, cache);

        var first = await accessor.GetWebhookVerificationKeyAsync("kid-1");
        var second = await accessor.GetWebhookVerificationKeyAsync("kid-1");

        // Exactly one network send for two lookups of the same kid — the second is served from cache.
        Assert.Equal(1, handler.SendCount);
        Assert.Equal("kid-1", first.Kid);
        Assert.Equal(first, second); // same cached DTO
    }

    [Fact]
    public async Task GetWebhookVerificationKey_DifferentKid_FetchesAgain()
    {
        var handler = new CountingHandler();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var accessor = BuildAccessor(handler, cache);

        await accessor.GetWebhookVerificationKeyAsync("kid-1");
        await accessor.GetWebhookVerificationKeyAsync("kid-2");

        // Distinct kids are cached independently, so each triggers its own fetch.
        Assert.Equal(2, handler.SendCount);
    }

    [Fact]
    public async Task GetWebhookVerificationKey_FirstCall_ReturnsMappedJwk()
    {
        var handler = new CountingHandler();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var accessor = BuildAccessor(handler, cache);

        var jwk = await accessor.GetWebhookVerificationKeyAsync("kid-1");

        Assert.Equal("EC", jwk.Kty);
        Assert.Equal("P-256", jwk.Crv);
        Assert.Equal("abc", jwk.X);
        Assert.Equal("def", jwk.Y);
        Assert.Equal("ES256", jwk.Alg);
    }

    // ── Cached balances (free: /accounts/get and /transactions/sync both carry balances.current) ─

    private const string AccountsJson = """
        {"accounts":[
          {"account_id":"chk","name":"Checking","mask":"0000","type":"depository","subtype":"checking","balances":{"current":1234.56,"available":1200}},
          {"account_id":"card","name":"Card","mask":null,"type":"credit","subtype":"credit card","balances":{"current":null}},
          {"account_id":"old","name":"Old","type":"depository"}
        ],"request_id":"r1"}
        """;

    [Fact]
    public async Task GetAccounts_ReadsCurrentBalance_NullWhenAbsent()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var accounts = await BuildAccessor(new CountingHandler(json: AccountsJson), cache).GetAccountsAsync("access-token-xyz");

        Assert.Equal([1234.56m, null, null], accounts.Select(a => a.CurrentBalance));
    }

    [Fact]
    public async Task SyncTransactions_ReturnsTheAccountsWithBalances()
    {
        const string syncJson = """
            {"added":[],"modified":[],"removed":[],"next_cursor":"c1","has_more":false,
             "accounts":[{"account_id":"chk","name":"Checking","type":"depository","balances":{"current":50.5}}],"request_id":"r1"}
            """;
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var result = await BuildAccessor(new CountingHandler(json: syncJson), cache).SyncTransactionsAsync("access-token-xyz", cursor: null);

        var account = Assert.Single(result.Accounts!);
        Assert.Equal(("chk", 50.5m), (account.AccountId, account.CurrentBalance));
    }

    [Fact]
    public async Task SyncTransactions_ReadsWhichPendingTransactionAPostedOneSettles()
    {
        const string syncJson = """
            {"added":[
               {"transaction_id":"post-1","account_id":"chk","amount":48.4,"date":"2026-04-08","name":"TACO PLACE",
                "pending":false,"pending_transaction_id":"pend-1"},
               {"transaction_id":"pend-2","account_id":"chk","amount":12,"date":"2026-04-08","name":"H-E-B",
                "pending":true,"pending_transaction_id":null}],
             "modified":[],"removed":[{"transaction_id":"pend-1"}],"next_cursor":"c1","has_more":false,"request_id":"r1"}
            """;
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var result = await BuildAccessor(new CountingHandler(json: syncJson), cache).SyncTransactionsAsync("access-token-xyz", cursor: null);

        Assert.Equal(["pend-1", null], result.Added.Select(t => t.PendingTransactionId));
    }
}
