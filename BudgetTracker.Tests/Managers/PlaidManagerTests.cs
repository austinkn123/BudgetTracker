using System.Net;
using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Interfaces.Engines;
using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Plaid;
using BudgetTracker.Server.Managers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace BudgetTracker.Tests.Managers;

public class PlaidManagerTests
{
    private readonly Mock<IPlaidAccessor> _plaidAccessor = new(MockBehavior.Strict);
    private readonly Mock<IPlaidItemAccessor> _itemAccessor = new(MockBehavior.Strict);
    private readonly Mock<ITransactionAccessor> _txnAccessor = new(MockBehavior.Strict);
    private readonly Mock<IAccountAccessor> _accountAccessor = new(MockBehavior.Strict);
    private readonly Mock<ICategoryAccessor> _categoryAccessor = new(MockBehavior.Strict);
    private readonly Mock<IPlaidWebhookEngine> _webhookEngine = new(MockBehavior.Strict);
    private readonly PlaidEngine _engine = new();
    private readonly PlaidOptions _options = new();
    private readonly Mock<ILogger<PlaidManager>> _logger = TestLoggers.Enabled<PlaidManager>();
    private readonly Mock<IDataVersionAccessor> _dataVersion = new(MockBehavior.Strict);
    private readonly Mock<ICategoryRuleAccessor> _ruleAccessor = new(MockBehavior.Strict);
    private readonly Mock<IBudgetPlanAccessor> _planAccessor = new(MockBehavior.Strict);
    private readonly List<string> _calls = [];

    public PlaidManagerTests()
    {
        // Every user-visible write bumps the user's data version; tests that care about order read _calls.
        _dataVersion.Setup(d => d.BumpAsync(It.IsAny<int>()))
            .Callback<int>(userId => _calls.Add($"bump:{userId}"))
            .ReturnsAsync(true);

        // Sync resolves Plaid's suggested category against the user's categories (BUD-9).
        // Default to "no mappings configured"; tests that care override this.
        _categoryAccessor
            .Setup(a => a.GetByUserIdAsync(It.IsAny<int>()))
            .ReturnsAsync(Array.Empty<Category>());
        // With no categories, a sync that brings rows creates starter categories first; tests that care override this.
        _categoryAccessor.Setup(a => a.CreateAsync(It.IsAny<Category>())).ReturnsAsync(1);

        // Every sync classifies against already-imported rows and then scans for own-account transfers.
        // Default to "nothing imported yet, nothing to pair"; tests that care override these.
        _txnAccessor
            .Setup(a => a.GetByPlaidTransactionIdsAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync([]);
        _txnAccessor
            .Setup(a => a.GetTransferCandidatesAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync([]);
        _txnAccessor
            .Setup(a => a.GetLatestCategoryByPayeeAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(new Dictionary<string, int>());
        _ruleAccessor.Setup(a => a.GetByUserIdAsync(It.IsAny<int>())).ReturnsAsync([]);
        _txnAccessor
            .Setup(a => a.DeletePendingImportedByPlaidAccountIdsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(0);
        // Default to a user who has saved a budget, so their categories are left alone; setup tests override this.
        _planAccessor.Setup(a => a.GetByUserIdAsync(It.IsAny<int>())).ReturnsAsync([new BudgetPlan { Id = 1 }]);
    }

    private PlaidManager BuildSut() => new(
        _plaidAccessor.Object,
        _itemAccessor.Object,
        _txnAccessor.Object,
        _accountAccessor.Object,
        _categoryAccessor.Object,
        _engine,
        _webhookEngine.Object,
        _dataVersion.Object,
        _planAccessor.Object,
        new BudgetPlanEngine(),
        new Mock<ISandboxSeedEngine>(MockBehavior.Strict).Object,
        _ruleAccessor.Object,
        new CategoryRuleEngine(),
        Options.Create(_options),
        _logger.Object);

    private void VerifyWarningLogged(Times times) => _logger.Verify(l => l.Log(
        LogLevel.Warning,
        It.IsAny<EventId>(),
        It.IsAny<It.IsAnyType>(),
        It.IsAny<Exception?>(),
        It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    // ── CreateLinkTokenAsync ────────────────────────────────────────────────

    [Fact]
    public async Task CreateLinkToken_DelegatesToAccessorWithCognitoSub()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(1)).ReturnsAsync([ChaseItem()]);
        var expected = new PlaidLinkTokenResult("link-sandbox-abc", DateTime.UtcNow.AddHours(4));
        _plaidAccessor.Setup(a => a.CreateLinkTokenAsync("cognito-sub-123", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var result = await BuildSut().CreateLinkTokenAsync(userId: 1, cognitoSub: "cognito-sub-123");

        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Value);
        _plaidAccessor.VerifyAll();
    }

    [Fact]
    public async Task CreateLinkToken_AccessorThrows_ReturnsPlainLanguageFailure()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(1)).ReturnsAsync([]);
        _plaidAccessor.Setup(a => a.CreateLinkTokenAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network down"));

        var result = await BuildSut().CreateLinkTokenAsync(userId: 1, cognitoSub: "cognito-sub-123");

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("network down", result.Error!); // sanitize internal details
    }

    [Fact]
    public async Task CreateLinkToken_AccessorThrows_LogsWarningWithTheException()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(1)).ReturnsAsync([]);
        var plaidError = new PlaidApiException("INVALID_FIELD", "Plaid API error (status 400): INVALID_FIELD — bad field", HttpStatusCode.BadRequest);
        _plaidAccessor.Setup(a => a.CreateLinkTokenAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(plaidError);

        await BuildSut().CreateLinkTokenAsync(userId: 1, cognitoSub: "cognito-sub-123");

        _logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            plaidError,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once());
    }

    // ── CreateUpdateLinkTokenAsync ──────────────────────────────────────────

    private const string LoginRequiredMessage = "A bank needs you to sign in again. Open Settings and click Reconnect.";
    private const string ReconnectMessage = "A bank connection needs to be reconnected. Disconnect it and link it again.";

    private static PlaidApiException PlaidError(string errorCode) =>
        new(errorCode, $"Plaid API error (status 400): {errorCode} — details", HttpStatusCode.BadRequest);

    [Fact]
    public async Task CreateUpdateLinkToken_PassesTheItemsAccessTokenToPlaid()
    {
        var expected = new PlaidLinkTokenResult("link-sandbox-update", DateTime.UtcNow.AddHours(4));
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.CreateLinkTokenAsync("cognito-sub-123", "access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var result = await BuildSut().CreateUpdateLinkTokenAsync(userId: 5, cognitoSub: "cognito-sub-123", plaidItemId: 11);

        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Value);
    }

    [Fact]
    public async Task CreateUpdateLinkToken_ItemUnknownInactiveOrOwnedByAnotherUser_ReturnsNotFoundWithoutCallingPlaid()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 99)).ReturnsAsync(AccessTokenLookup.NotFound);

        var result = await BuildSut().CreateUpdateLinkTokenAsync(userId: 5, cognitoSub: "cognito-sub-123", plaidItemId: 99);

        Assert.False(result.IsSuccess);
        Assert.Equal("Bank connection not found", result.Error);
        _plaidAccessor.Verify(a => a.CreateLinkTokenAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateUpdateLinkToken_TokenUndecryptable_ReturnsRelinkMessageWithoutCallingPlaid()
    {
        // Update mode needs the access_token; one the key ring can't read can only be fixed by relinking.
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Undecryptable);

        var result = await BuildSut().CreateUpdateLinkTokenAsync(userId: 5, cognitoSub: "cognito-sub-123", plaidItemId: 11);

        Assert.False(result.IsSuccess);
        Assert.Equal(ReconnectMessage, result.Error);
        _plaidAccessor.Verify(a => a.CreateLinkTokenAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateUpdateLinkToken_PlaidThrows_ReturnsPlainLanguageFailure()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.CreateLinkTokenAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(PlaidError("INVALID_ACCESS_TOKEN"));

        var result = await BuildSut().CreateUpdateLinkTokenAsync(userId: 5, cognitoSub: "cognito-sub-123", plaidItemId: 11);

        Assert.False(result.IsSuccess);
        Assert.Equal("Unable to start bank link right now. Please try again in a moment.", result.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateUpdateLinkToken_MissingCognitoSub_ReturnsFailureWithoutLookup(string? cognitoSub)
    {
        var result = await BuildSut().CreateUpdateLinkTokenAsync(userId: 5, cognitoSub: cognitoSub!, plaidItemId: 11);

        Assert.False(result.IsSuccess);
        Assert.Equal("Authenticated user identity is missing", result.Error);
        _itemAccessor.Verify(a => a.GetActiveAccessTokenAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    // ── ExchangePublicTokenAsync ────────────────────────────────────────────

    [Fact]
    public async Task Exchange_PersistsItemAndImportsInitialTransactions()
    {
        const int userId = 5;
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidExchangeResult("access-token-xyz", "plaid-item-1"));
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-1", "ins_3", "Chase", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaidAccountDto>
            {
                new("plaid-acct-1", "Plaid Checking", "0000", "depository", "checking")
            });

        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([]);
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(Array.Empty<Account>());
        _accountAccessor.Setup(a => a.CreateAsync(It.IsAny<Account>()))
            .ReturnsAsync(77);

        _itemAccessor.Setup(a => a.AddAsync(
                userId,
                "access-token-xyz",
                "plaid-item-1",
                "ins_3",
                "Chase",
                null,
                It.IsAny<IReadOnlyList<PlaidAccount>>()))
            .ReturnsAsync(11);

        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(
                Added: [new("plaid-txn-1", "plaid-acct-1", 4.50m, DateTime.Today.AddDays(-1), "Starbucks", "STARBUCKS", false, "FOOD_AND_DRINK")],
                Modified: [],
                RemovedTransactionIds: [],
                NextCursor: "cursor-after"));

        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .ReturnsAsync((1, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "cursor-after", It.IsAny<DateTime>()))
            .Returns(Task.CompletedTask);

        var result = await BuildSut().ExchangePublicTokenAsync(userId, "public-token");

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.Value!.Inserted);
        Assert.Equal(0, result.Value.Updated);
        _itemAccessor.Verify(a => a.AddAsync(
            userId, "access-token-xyz", "plaid-item-1", "ins_3", "Chase", null,
            It.IsAny<IReadOnlyList<PlaidAccount>>()), Times.Once);
        _txnAccessor.Verify(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()), Times.Once);
    }

    [Fact]
    public async Task Exchange_UserAlreadyHasActiveItems_AddsNewItemWithoutDeactivatingOrRevokingExisting()
    {
        // Multi-bank: linking a second institution must leave the first one untouched.
        // Strict mocks mean any DeactivateAsync / RemoveItemAsync call would throw and fail the test.
        const int userId = 5;
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token-2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidExchangeResult("access-token-2", "plaid-item-2"));
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-2", "ins_4", "Wells Fargo", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaidAccountDto> { new("plaid-acct-wf", "Everyday Checking", "9999", "depository", "checking") });

        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([ChaseItem()]);
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });
        _accountAccessor.Setup(a => a.CreateAsync(It.IsAny<Account>())).ReturnsAsync(78);

        _itemAccessor.Setup(a => a.AddAsync(
                userId, "access-token-2", "plaid-item-2", "ins_4", "Wells Fargo", null,
                It.IsAny<IReadOnlyList<PlaidAccount>>()))
            .ReturnsAsync(12);
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-2", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult([], [], [], "cursor-2"));
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>())).ReturnsAsync((0, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(12, "cursor-2", It.IsAny<DateTime>())).Returns(Task.CompletedTask);

        var result = await BuildSut().ExchangePublicTokenAsync(userId, "public-token-2");

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.AddAsync(
            userId, "access-token-2", "plaid-item-2", "ins_4", "Wells Fargo", null,
            It.IsAny<IReadOnlyList<PlaidAccount>>()), Times.Once);
        _itemAccessor.Verify(a => a.DeactivateAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
        _plaidAccessor.Verify(a => a.RemoveItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>An active Chase item whose only account is "Plaid Checking" ••0000 (account id plaid-acct-1).</summary>
    private static PlaidItem ChaseItem() => new()
    {
        Id = 11,
        UserId = 5,
        PlaidItemId = "plaid-item-1",
        InstitutionId = "ins_3",
        InstitutionName = "Chase",
        IsActive = true,
        Accounts = [new PlaidAccount { PlaidAccountId = "plaid-acct-1", Name = "Plaid Checking", Mask = "0000", AccountType = "depository" }]
    };

    /// <summary>Arranges a Plaid exchange that returns a second Chase item holding the same account.</summary>
    private void ArrangeDuplicateChaseExchange()
    {
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token-dup", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidExchangeResult("access-token-dup", "plaid-item-dup"));
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-dup", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-dup", "ins_3", "Chase", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-dup", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaidAccountDto> { new("plaid-acct-1", "Plaid Checking", "0000", "depository", "checking") });
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([ChaseItem()]);
    }

    [Fact]
    public async Task Should_RejectWithAlreadyLinkedMessageBeforePersisting_When_InstitutionIsAlreadyActive()
    {
        ArrangeDuplicateChaseExchange();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-dup", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token-dup");

        Assert.False(result.IsSuccess);
        Assert.Equal("This institution is already linked. Disconnect it first if you want to link it again.", result.Error);
        // Strict mocks: no account creation or sync can have happened either.
        _itemAccessor.Verify(a => a.AddAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<IReadOnlyList<PlaidAccount>>()), Times.Never);
        _itemAccessor.Verify(a => a.DeactivateAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Should_RevokeTheDuplicatePlaidItem_When_InstitutionIsAlreadyActive()
    {
        // The exchange already created a billable Item at Plaid; /item/remove on the NEW token stops that billing.
        ArrangeDuplicateChaseExchange();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-dup", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token-dup");

        _plaidAccessor.Verify(a => a.RemoveItemAsync("access-token-dup", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Should_StillReturnAlreadyLinkedAndLogWarning_When_RevokingTheDuplicateFails()
    {
        ArrangeDuplicateChaseExchange();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-dup", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token-dup");

        Assert.False(result.IsSuccess);
        Assert.Equal("This institution is already linked. Disconnect it first if you want to link it again.", result.Error);
        VerifyWarningLogged(Times.Once());
    }

    /// <summary>Arranges an exchange that reaches the persist step, where <see cref="IPlaidItemAccessor.AddAsync"/> throws.</summary>
    private void ArrangeExchangeWhosePersistFails()
    {
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidExchangeResult("access-token-xyz", "plaid-item-1"));
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-1", "ins_3", "Chase", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaidAccountDto>());
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([]);
        _accountAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync(Array.Empty<Account>());
        _itemAccessor.Setup(a => a.AddAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DateTime?>(), It.IsAny<IReadOnlyList<PlaidAccount>>()))
            .ThrowsAsync(new InvalidOperationException("unique violation"));
    }

    [Fact]
    public async Task Exchange_PersistFails_ReturnsFailure()
    {
        ArrangeExchangeWhosePersistFails();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        Assert.False(result.IsSuccess);
        Assert.Equal("Could not save the new bank connection. Please try again.", result.Error);
    }

    [Fact]
    public async Task Exchange_PersistFails_RevokesExchangedPlaidItem()
    {
        // The exchange already created a billable Item at Plaid; with no row to reference it, nothing else ever would.
        ArrangeExchangeWhosePersistFails();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        _plaidAccessor.Verify(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()), Times.Once);
        VerifyWarningLogged(Times.Once());
    }

    [Fact]
    public async Task Exchange_PersistFailsAndRevokeFails_StillReturnsSaveFailureAndLogsBoth()
    {
        ArrangeExchangeWhosePersistFails();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        Assert.False(result.IsSuccess);
        Assert.Equal("Could not save the new bank connection. Please try again.", result.Error);
        VerifyWarningLogged(Times.Exactly(2));
    }

    /// <summary>Arranges an exchange that succeeds, so a billable Item exists at Plaid before anything else can fail.</summary>
    private void ArrangeSuccessfulExchange()
    {
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidExchangeResult("access-token-xyz", "plaid-item-1"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Should_RevokeTheExchangedItem_When_ItemGetFailsAfterTheExchange()
    {
        // Nothing would ever reference or remove the Item otherwise, and it can hold a Trial slot.
        ArrangeSuccessfulExchange();
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        Assert.False(result.IsSuccess);
        Assert.Equal("Could not link your bank. Please try again.", result.Error);
        _plaidAccessor.Verify(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()), Times.Once);
        VerifyWarningLogged(Times.Once());
    }

    [Fact]
    public async Task Should_RevokeTheExchangedItem_When_AccountsGetFailsAfterTheExchange()
    {
        ArrangeSuccessfulExchange();
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-1", "ins_3", "Chase", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        Assert.False(result.IsSuccess);
        Assert.Equal("Could not link your bank. Please try again.", result.Error);
        _plaidAccessor.Verify(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Should_StillReturnTheLinkFailure_When_RevokingAfterAFailedFetchFails()
    {
        ArrangeSuccessfulExchange();
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid still down"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        Assert.Equal("Could not link your bank. Please try again.", result.Error);
        VerifyWarningLogged(Times.Exactly(2));
    }

    [Fact]
    public async Task Should_RevokeTheExchangedItem_When_CreatingItsAccountsFails()
    {
        ArrangeSuccessfulExchange();
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-1", "ins_3", "Chase", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaidAccountDto> { new("plaid-acct-1", "Plaid Checking", "0000", "depository", "checking") });
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([]);
        _accountAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync(Array.Empty<Account>());
        _accountAccessor.Setup(a => a.CreateAsync(It.IsAny<Account>())).ThrowsAsync(new InvalidOperationException("db down"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        Assert.Equal("Could not save the new bank connection. Please try again.", result.Error);
        _plaidAccessor.Verify(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Should_NotCallItemRemove_When_TheExchangeItselfFails()
    {
        // No Item was created, so there is nothing to revoke.
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");

        Assert.Equal("Could not link your bank. Please try again.", result.Error);
        _plaidAccessor.Verify(a => a.RemoveItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Exchange_EmptyPublicToken_ReturnsFailure()
    {
        var result = await BuildSut().ExchangePublicTokenAsync(userId: 1, publicToken: "");

        Assert.False(result.IsSuccess);
        Assert.Equal("Public token is required", result.Error);
    }

    [Fact]
    public async Task Exchange_NullPublicToken_ReturnsFailure()
    {
        var result = await BuildSut().ExchangePublicTokenAsync(userId: 1, publicToken: null!);

        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task Exchange_PlaidAccessorThrows_ReturnsFailureWithoutLeakingDetails()
    {
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid API error (status 400): INVALID_PUBLIC_TOKEN — bad token; access_token=secret"));

        var result = await BuildSut().ExchangePublicTokenAsync(userId: 1, publicToken: "public-token");

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("access_token", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    // ── SyncAsync ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Sync_NoActiveConnections_ReturnsZeroSummary()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(1)).ReturnsAsync([]);
        var before = DateTime.UtcNow;

        var result = await BuildSut().SyncAsync(userId: 1);

        // The dashboard calls this on open; having no banks linked is not an error.
        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.Value!.Inserted);
        Assert.Equal(0, result.Value.Updated);
        Assert.Equal(0, result.Value.Removed);
        Assert.InRange(result.Value.SyncedAt, before, DateTime.UtcNow);
    }

    [Fact]
    public async Task Sync_DelegatesToAccessorAndUpsertsWithDedupe()
    {
        const int userId = 5;
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = userId,
            PlaidItemId = "plaid-item-1",
            SyncCursor = "prev-cursor",
            Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1" }]
        };

        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([plaidItem]);
        // SyncAsync now funnels through the shared SyncItemAsync, which loads the token by Plaid item_id.
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });

        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(
                Added: [],
                Modified: [],
                RemovedTransactionIds: ["removed-1"],
                NextCursor: "next-cursor"));

        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .ReturnsAsync((0, 0));
        _txnAccessor.Setup(a => a.DeleteByPlaidTransactionIdsAsync(It.IsAny<int>(), It.Is<IEnumerable<string>>(ids => ids.Contains("removed-1"))))
            .ReturnsAsync(1);
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()))
            .Returns(Task.CompletedTask);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.Value!.Removed);
    }

    [Fact]
    public async Task Sync_AppliesMappedCategoryToImportedTransactions()
    {
        const int userId = 5;
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = userId,
            PlaidItemId = "plaid-item-1",
            SyncCursor = "prev-cursor",
            Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1", Name = "Plaid Checking", Mask = "0000" }]
        };

        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([plaidItem]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });

        // The user has mapped their "Food" category to Plaid's FOOD_AND_DRINK taxonomy value.
        _categoryAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Category>
        {
            new() { Id = 8, UserId = userId, Name = "Food (Groceries + Eating Out)", PlaidCategoryPrimary = "FOOD_AND_DRINK" }
        });

        var incoming = new PlaidTransactionDto(
            TransactionId: "plaid-txn-1",
            AccountId: "plaid-acct-1",
            Amount: 12.75m,
            Date: new DateTime(2026, 4, 7),
            MerchantName: "H-E-B",
            Name: "H-E-B #123",
            Pending: false,
            PersonalFinanceCategoryPrimary: "FOOD_AND_DRINK");

        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(
                Added: [incoming],
                Modified: [],
                RemovedTransactionIds: [],
                NextCursor: "next-cursor"));

        List<Transaction>? captured = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => captured = t.ToList())
            .ReturnsAsync((1, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()))
            .Returns(Task.CompletedTask);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        var mapped = Assert.Single(captured!);
        Assert.Equal(8, mapped.CategoryId);
        Assert.Equal("FOOD_AND_DRINK", mapped.PlaidCategoryPrimary);
    }

    [Fact]
    public async Task Sync_Should_KeepTheNoteAndCategory_When_APendingTransactionPosts()
    {
        // QA M5: Plaid removes the pending row and adds the posted one under a new id, naming the pending one in
        // pending_transaction_id. The note was lost, and the category too when the posted payee differed.
        const int userId = 5;
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = userId,
            PlaidItemId = "plaid-item-1",
            SyncCursor = "prev-cursor",
            Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1", Name = "Plaid Checking", Mask = "0000" }]
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([plaidItem]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });
        _categoryAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Category>
        {
            new() { Id = 8, UserId = userId, Name = "Groceries", CategoryType = "Expense", PlaidCategoryPrimary = "FOOD_AND_DRINK" },
            new() { Id = 9, UserId = userId, Name = "Eating out", CategoryType = "Expense" }
        });

        var pendingRow = new Transaction
        {
            Id = 40, AccountId = 77, PlaidTransactionId = "pend-1", IsPending = true, Amount = -42m, TransactionType = "Expense",
            Payee = "SQ *TACO PLACE", CategoryId = 9, Notes = "Dinner with Sam, he owes me half"
        };
        _txnAccessor
            .Setup(a => a.GetByPlaidTransactionIdsAsync(userId, It.Is<IEnumerable<string>>(ids => ids.Contains("pend-1"))))
            .ReturnsAsync([pendingRow]);

        var posted = new PlaidTransactionDto(
            TransactionId: "post-1",
            AccountId: "plaid-acct-1",
            Amount: 48.40m,                       // the tip landed
            Date: new DateTime(2026, 4, 8),
            MerchantName: "Taco Place",
            Name: "TACO PLACE AUSTIN",
            Pending: false,
            PersonalFinanceCategoryPrimary: "FOOD_AND_DRINK",
            PendingTransactionId: "pend-1");
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(Added: [posted], Modified: [], RemovedTransactionIds: ["pend-1"], NextCursor: "next-cursor"));

        List<Transaction>? upserted = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(userId, It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => upserted = t.ToList())
            .ReturnsAsync((1, 0));
        _txnAccessor.Setup(a => a.DeleteByPlaidTransactionIdsAsync(userId, It.Is<IEnumerable<string>>(ids => ids.Contains("pend-1"))))
            .ReturnsAsync(1);
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>())).Returns(Task.CompletedTask);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        var row = Assert.Single(upserted!);
        Assert.Equal(("post-1", false), (row.PlaidTransactionId, row.IsPending));
        Assert.Equal("Dinner with Sam, he owes me half", row.Notes);
        Assert.Equal(9, row.CategoryId);       // not Groceries, which Plaid's FOOD_AND_DRINK maps to
    }

    [Fact]
    public async Task Sync_UnmappedPlaidCategory_LeavesTransactionUncategorized()
    {
        const int userId = 5;
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = userId,
            PlaidItemId = "plaid-item-1",
            SyncCursor = "prev-cursor",
            Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1", Name = "Plaid Checking", Mask = "0000" }]
        };

        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([plaidItem]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });
        // The user has categories, but none claims FOOD_AND_DRINK. (A user with none gets starter categories instead.)
        _categoryAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Category>
        {
            new() { Id = 3, UserId = userId, Name = "Rent" }
        });

        var incoming = new PlaidTransactionDto(
            TransactionId: "plaid-txn-2",
            AccountId: "plaid-acct-1",
            Amount: 12.75m,
            Date: new DateTime(2026, 4, 7),
            MerchantName: "H-E-B",
            Name: "H-E-B #123",
            Pending: false,
            PersonalFinanceCategoryPrimary: "FOOD_AND_DRINK");

        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(
                Added: [incoming],
                Modified: [],
                RemovedTransactionIds: [],
                NextCursor: "next-cursor"));

        List<Transaction>? captured = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => captured = t.ToList())
            .ReturnsAsync((1, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()))
            .Returns(Task.CompletedTask);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        var mapped = Assert.Single(captured!);
        Assert.Null(mapped.CategoryId);
        // The suggestion is still persisted so it can be surfaced and accepted later.
        Assert.Equal("FOOD_AND_DRINK", mapped.PlaidCategoryPrimary);
    }

    /// <summary>One linked checking account whose next sync delivers <paramref name="incoming"/>; returns the upserted rows.</summary>
    private List<Transaction> SetupOneItemSync(int userId, params PlaidTransactionDto[] incoming)
    {
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = userId,
            PlaidItemId = "plaid-item-1",
            SyncCursor = "prev-cursor",
            Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1", Name = "Plaid Checking", Mask = "0000" }]
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([plaidItem]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(Added: incoming, Modified: [], RemovedTransactionIds: [], NextCursor: "next-cursor"));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>())).Returns(Task.CompletedTask);

        var upserted = new List<Transaction>();
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => upserted.AddRange(t))
            .ReturnsAsync((incoming.Length, 0));
        return upserted;
    }

    private static PlaidTransactionDto FoodPurchase(string id = "plaid-txn-food") => new(
        TransactionId: id,
        AccountId: "plaid-acct-1",
        Amount: 12.75m,
        Date: new DateTime(2026, 4, 7),
        MerchantName: "H-E-B",
        Name: "H-E-B #123",
        Pending: false,
        PersonalFinanceCategoryPrimary: "FOOD_AND_DRINK");

    [Fact]
    public async Task Sync_Should_CreateStarterCategoriesAndFileTheBatch_When_UserHasNoCategories()
    {
        const int userId = 5;
        var upserted = SetupOneItemSync(userId, FoodPurchase());
        var created = new List<Category>();
        _categoryAccessor.Setup(a => a.CreateAsync(It.IsAny<Category>())).Callback<Category>(created.Add).ReturnsAsync(8);
        // None before the starters are created; the new one when the sync re-reads them.
        _categoryAccessor.SetupSequence(a => a.GetByUserIdAsync(userId))
            .ReturnsAsync([])
            .ReturnsAsync([new Category { Id = 8, UserId = userId, Name = "Food & dining", CategoryType = "Expense", PlaidCategoryPrimary = "FOOD_AND_DRINK" }]);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        var starter = Assert.Single(created);
        Assert.Equal("FOOD_AND_DRINK", starter.PlaidCategoryPrimary);
        Assert.Equal(8, Assert.Single(upserted).CategoryId);
    }

    [Fact]
    public async Task Sync_Should_StillSucceed_When_AConcurrentSyncCreatedTheStarterFirst()
    {
        const int userId = 5;
        var upserted = SetupOneItemSync(userId, FoodPurchase());
        _categoryAccessor.Setup(a => a.CreateAsync(It.IsAny<Category>())).ThrowsAsync(new UniqueNameViolationException("IX_Categories_UserId_Name", new Exception()));
        _categoryAccessor.SetupSequence(a => a.GetByUserIdAsync(userId))
            .ReturnsAsync([])
            .ReturnsAsync([new Category { Id = 9, UserId = userId, Name = "Food & dining", CategoryType = "Expense", PlaidCategoryPrimary = "FOOD_AND_DRINK" }]);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        Assert.Equal(9, Assert.Single(upserted).CategoryId);
    }

    [Fact]
    public async Task Sync_Should_NotCreateStarterCategories_When_UserHasCategoriesAndABudget()
    {
        const int userId = 5;
        SetupOneItemSync(userId, FoodPurchase());
        _categoryAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync([new Category { Id = 3, UserId = userId, Name = "Rent" }]);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        _categoryAccessor.Verify(a => a.CreateAsync(It.IsAny<Category>()), Times.Never());
    }

    [Fact]
    public async Task Sync_Should_AddStartersForNewKindsOfSpending_When_UserHasNoBudgetYet()
    {
        // Plaid's history arrives after the first 30 days and can bring spending the first sync had no category for.
        const int userId = 5;
        var upserted = SetupOneItemSync(userId, FoodPurchase());
        _planAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync([]);
        var created = new List<Category>();
        _categoryAccessor.Setup(a => a.CreateAsync(It.IsAny<Category>())).Callback<Category>(created.Add).ReturnsAsync(8);
        var rent = new Category { Id = 3, UserId = userId, Name = "Housing & utilities", PlaidCategoryPrimary = "RENT_AND_UTILITIES" };
        _categoryAccessor.SetupSequence(a => a.GetByUserIdAsync(userId))
            .ReturnsAsync([rent])
            .ReturnsAsync([rent, new Category { Id = 8, UserId = userId, Name = "Food & dining", PlaidCategoryPrimary = "FOOD_AND_DRINK" }]);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        Assert.Equal("FOOD_AND_DRINK", Assert.Single(created).PlaidCategoryPrimary);
        Assert.Equal(8, Assert.Single(upserted).CategoryId);
    }

    [Fact]
    public async Task Sync_ZeroAmountTransactions_AreNotUpsertedAndAreDeleted()
    {
        const int userId = 5;
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = userId,
            PlaidItemId = "plaid-item-1",
            SyncCursor = "prev-cursor",
            Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1", Name = "Plaid Checking", Mask = "0000" }]
        };

        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([plaidItem]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });

        var normal = new PlaidTransactionDto("txn-normal", "plaid-acct-1", 12.75m, new DateTime(2026, 4, 7), "H-E-B", "H-E-B #123", false, null);
        var zeroAdded = normal with { TransactionId = "txn-zero-added", Amount = 0m };
        var zeroModified = normal with { TransactionId = "txn-zero-modified", Amount = 0m };

        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(
                Added: [zeroAdded, normal],
                Modified: [zeroModified],
                RemovedTransactionIds: [],
                NextCursor: "next-cursor"));

        List<Transaction>? upserted = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => upserted = t.ToList())
            .ReturnsAsync((1, 0));
        List<string>? deleted = null;
        // Only the modified row was ever imported; the new $0 id matches nothing, so 1 row is removed.
        _txnAccessor.Setup(a => a.DeleteByPlaidTransactionIdsAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>()))
            .Callback<int, IEnumerable<string>>((_, ids) => deleted = ids.ToList())
            .ReturnsAsync(1);
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()))
            .Returns(Task.CompletedTask);

        var result = await BuildSut().SyncAsync(userId);

        Assert.True(result.IsSuccess);
        Assert.Equal("txn-normal", Assert.Single(upserted!).PlaidTransactionId);
        Assert.Equal(new[] { "txn-zero-added", "txn-zero-modified" }, deleted!.Order());
        Assert.Equal(1, result.Value!.Removed);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()), Times.Once);
    }

    // ── SyncAsync — multiple items + staleness ─────────────────────────────

    private static PlaidItem SyncableItem(int id, DateTime? lastSyncedAt, int userId = 5) => new()
    {
        Id = id,
        UserId = userId,
        PlaidItemId = $"item-{id}",
        SyncCursor = $"c-{id}",
        LastSyncedAt = lastSyncedAt,
        Accounts = []
    };

    private readonly Queue<(int Inserted, int Updated)> _upsertResults = new();

    /// <summary>Arranges a successful per-item sync; its upsert counts are served in call order.</summary>
    private void ArrangeItemSync(PlaidItem item, int inserted, int updated, string[] removedIds)
    {
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync(item.PlaidItemId)).ReturnsAsync(AccessTokenLookup.Found($"token-{item.Id}"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(item.UserId)).ReturnsAsync(new List<Account>());
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync($"token-{item.Id}", item.SyncCursor, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult([], [], removedIds, $"next-{item.Id}"));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(item.Id, $"next-{item.Id}", It.IsAny<DateTime>())).Returns(Task.CompletedTask);
        if (removedIds.Length > 0)
        {
            _txnAccessor.Setup(a => a.DeleteByPlaidTransactionIdsAsync(item.UserId, It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(removedIds))))
                .ReturnsAsync(removedIds.Length);
        }
        _upsertResults.Enqueue((inserted, updated));
        _txnAccessor.Setup(a => a.UpsertImportedAsync(item.UserId, It.IsAny<IEnumerable<Transaction>>()))
            .ReturnsAsync(() => _upsertResults.Dequeue());
    }

    [Fact]
    public async Task Sync_MultipleActiveItems_SyncsEachAndAggregatesCounts()
    {
        var chase = SyncableItem(1, lastSyncedAt: null);
        var wells = SyncableItem(2, lastSyncedAt: null);
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([chase, wells]);
        ArrangeItemSync(chase, inserted: 3, updated: 1, removedIds: ["r-1"]);
        ArrangeItemSync(wells, inserted: 2, updated: 4, removedIds: ["r-2", "r-3"]);

        var result = await BuildSut().SyncAsync(userId: 5);

        Assert.True(result.IsSuccess);
        Assert.Equal(5, result.Value!.Inserted);
        Assert.Equal(5, result.Value.Updated);
        Assert.Equal(3, result.Value.Removed);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(1, "next-1", It.IsAny<DateTime>()), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(2, "next-2", It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task Sync_WithStaleAfterHours_SyncsOnlyStaleItems()
    {
        var fresh = SyncableItem(1, lastSyncedAt: DateTime.UtcNow.AddHours(-1));
        var stale = SyncableItem(2, lastSyncedAt: DateTime.UtcNow.AddHours(-10));
        var neverSynced = SyncableItem(3, lastSyncedAt: null);
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([fresh, stale, neverSynced]);
        ArrangeItemSync(stale, inserted: 1, updated: 0, removedIds: []);
        ArrangeItemSync(neverSynced, inserted: 2, updated: 0, removedIds: []);

        var result = await BuildSut().SyncAsync(userId: 5, staleAfterHours: 6);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Value!.Inserted);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-1", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-2", "c-2", It.IsAny<CancellationToken>()), Times.Once);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-3", "c-3", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sync_WithStaleAfterHours_NoneStale_ReturnsZeroSummaryWithoutCallingPlaid()
    {
        var fresh = SyncableItem(1, lastSyncedAt: DateTime.UtcNow.AddMinutes(-30));
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([fresh]);
        var before = DateTime.UtcNow;

        var result = await BuildSut().SyncAsync(userId: 5, staleAfterHours: 6);

        Assert.True(result.IsSuccess);
        Assert.Equal((0, 0, 0), (result.Value!.Inserted, result.Value.Updated, result.Value.Removed));
        Assert.InRange(result.Value.SyncedAt, before, DateTime.UtcNow);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Sync_NegativeStaleAfterHours_ReturnsFailure()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([SyncableItem(1, null)]);

        var result = await BuildSut().SyncAsync(userId: 5, staleAfterHours: -1);

        Assert.False(result.IsSuccess);
        Assert.Equal("staleAfterHours cannot be negative", result.Error);
    }

    [Fact]
    public async Task Sync_OneItemThrows_OthersStillSyncAndSummaryCoversSuccesses()
    {
        // e.g. a token the current Data Protection key ring can't decrypt must not 500 the dashboard.
        var broken = SyncableItem(1, lastSyncedAt: null);
        var healthy = SyncableItem(2, lastSyncedAt: null);
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([broken, healthy]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-1")).ThrowsAsync(new Exception("token unreadable"));
        ArrangeItemSync(healthy, inserted: 4, updated: 0, removedIds: []);

        var result = await BuildSut().SyncAsync(userId: 5);

        Assert.True(result.IsSuccess);
        Assert.Equal(4, result.Value!.Inserted);
    }

    [Fact]
    public async Task Sync_OneItemUndecryptableOneOk_ReturnsSuccessWithOnlyTheHealthyItemsCounts()
    {
        var broken = SyncableItem(1, lastSyncedAt: null);
        var healthy = SyncableItem(2, lastSyncedAt: null);
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([broken, healthy]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-1")).ReturnsAsync(AccessTokenLookup.Undecryptable);
        ArrangeItemSync(healthy, inserted: 4, updated: 2, removedIds: ["r-1"]);

        var result = await BuildSut().SyncAsync(userId: 5);

        Assert.True(result.IsSuccess);
        Assert.Equal((4, 2, 1), (result.Value!.Inserted, result.Value.Updated, result.Value.Removed));
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-1", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(1, It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
        VerifyWarningLogged(Times.Once());
    }

    [Fact]
    public async Task Should_ReturnReconnectMessage_When_OnlyDueItemIsUndecryptable()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([SyncableItem(1, lastSyncedAt: null)]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-1")).ReturnsAsync(AccessTokenLookup.Undecryptable);

        var result = await BuildSut().SyncAsync(userId: 5);

        Assert.False(result.IsSuccess);
        Assert.Equal("A bank connection needs to be reconnected. Disconnect it and link it again.", result.Error);
    }

    [Fact]
    public async Task Sync_EveryDueItemFails_ReturnsFailure()
    {
        var broken = SyncableItem(1, lastSyncedAt: null);
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([broken]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-1")).ReturnsAsync(AccessTokenLookup.Found("token-1"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync(new List<Account>());
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("token-1", "c-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));

        var result = await BuildSut().SyncAsync(userId: 5);

        Assert.False(result.IsSuccess);
        Assert.Equal("Could not refresh transactions right now. Please try again.", result.Error);
    }

    /// <summary>Arranges item 1's sync so the Plaid call throws <paramref name="error"/>.</summary>
    private void ArrangeItemSyncThrows(Exception error)
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([SyncableItem(1, lastSyncedAt: null)]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-1")).ReturnsAsync(AccessTokenLookup.Found("token-1"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync(new List<Account>());
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("token-1", "c-1", It.IsAny<CancellationToken>())).ThrowsAsync(error);
    }

    [Fact]
    public async Task Should_FlagItemAndReturnLoginRequiredMessage_When_PlaidReportsItemLoginRequired()
    {
        ArrangeItemSyncThrows(PlaidError("ITEM_LOGIN_REQUIRED"));
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(1, true)).Returns(Task.CompletedTask);

        var result = await BuildSut().SyncAsync(userId: 5);

        Assert.False(result.IsSuccess);
        Assert.Equal(LoginRequiredMessage, result.Error);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(1, true), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task Should_ReturnGenericMessageWithoutFlagging_When_PlaidFailsWithAnotherErrorCode()
    {
        ArrangeItemSyncThrows(PlaidError("INSTITUTION_DOWN"));

        var result = await BuildSut().SyncAsync(userId: 5);

        Assert.False(result.IsSuccess);
        Assert.Equal("Could not refresh transactions right now. Please try again.", result.Error);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
    }

    // ── GetConnectionsAsync ─────────────────────────────────────────────────

    [Fact]
    public async Task GetConnections_ReturnsViewWithInstitutionAndAccounts()
    {
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = 5,
            InstitutionName = "Chase",
            LastSyncedAt = new DateTime(2026, 1, 1),
            Accounts = [new PlaidAccount { PlaidAccountId = "plaid-acct-checking", Name = "Checking", Mask = "0000", AccountType = "depository", CurrentBalance = 812.40m }]
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([plaidItem]);

        var result = await BuildSut().GetConnectionsAsync(userId: 5);

        var view = Assert.Single(result);
        Assert.Equal(11, view.PlaidItemId);
        Assert.Equal("Chase", view.InstitutionName);
        Assert.Equal(new DateTime(2026, 1, 1), view.LastSyncedAt);
        Assert.Equal(DateTimeKind.Utc, view.LastSyncedAt!.Value.Kind);
        Assert.Single(view.Accounts);
        Assert.Equal("plaid-acct-checking", view.Accounts[0].PlaidAccountId);
        Assert.Equal("0000", view.Accounts[0].Mask);
        Assert.Equal(812.40m, view.Accounts[0].CurrentBalance);
    }

    [Fact]
    public async Task GetConnections_MultipleAccounts_EachRetainsOwnPlaidAccountIdAndMask()
    {
        // BUD-5: the connection projection is the source of the maskByPlaidAccountId map
        // on the ledger. Each linked account must keep its own PlaidAccountId↔Mask pairing
        // (and ordering) so imported rows resolve the correct "•••• {mask}" caption.
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = 5,
            InstitutionName = "Chase",
            LastSyncedAt = new DateTime(2026, 1, 1),
            Accounts =
            [
                new PlaidAccount { PlaidAccountId = "plaid-acct-checking", Name = "Checking", Mask = "0000", AccountType = "depository" },
                new PlaidAccount { PlaidAccountId = "plaid-acct-savings", Name = "Savings", Mask = "1111", AccountType = "depository" },
                new PlaidAccount { PlaidAccountId = "plaid-acct-credit", Name = "Sapphire", Mask = "2222", AccountType = "credit" }
            ]
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([plaidItem]);

        var result = await BuildSut().GetConnectionsAsync(userId: 5);

        var view = Assert.Single(result);
        Assert.Equal(3, view.Accounts.Count);

        var byId = view.Accounts.ToDictionary(a => a.PlaidAccountId, a => a);
        Assert.Equal("0000", byId["plaid-acct-checking"].Mask);
        Assert.Equal("1111", byId["plaid-acct-savings"].Mask);
        Assert.Equal("2222", byId["plaid-acct-credit"].Mask);
        Assert.Equal("Sapphire", byId["plaid-acct-credit"].Name);
        Assert.Equal("credit", byId["plaid-acct-credit"].AccountType);
    }

    [Fact]
    public async Task GetConnections_NullMask_StillSurfacesPlaidAccountId()
    {
        // BUD-5 edge case: some Plaid accounts have no mask. The PlaidAccountId must still
        // come through (so the row is keyed correctly); only the mask caption is omitted.
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = 5,
            InstitutionName = "Chase",
            Accounts = [new PlaidAccount { PlaidAccountId = "plaid-acct-no-mask", Name = "Brokerage", Mask = null, AccountType = "investment" }]
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([plaidItem]);

        var result = await BuildSut().GetConnectionsAsync(userId: 5);

        var view = Assert.Single(result);
        Assert.Single(view.Accounts);
        Assert.Equal("plaid-acct-no-mask", view.Accounts[0].PlaidAccountId);
        Assert.Null(view.Accounts[0].Mask);
    }

    [Fact]
    public async Task GetConnections_NoAccounts_ReturnsEmptyAccountsList()
    {
        // BUD-5 edge case: a connection with zero linked accounts must yield an empty
        // (non-null) list so the client's mask map builds without throwing.
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = 5,
            InstitutionName = "Chase",
            Accounts = []
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([plaidItem]);

        var result = await BuildSut().GetConnectionsAsync(userId: 5);

        var view = Assert.Single(result);
        Assert.NotNull(view.Accounts);
        Assert.Empty(view.Accounts);
    }

    [Fact]
    public async Task GetConnections_NoActive_ReturnsEmptyList()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([]);

        var result = await BuildSut().GetConnectionsAsync(userId: 5);

        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetConnections_MultipleActiveItems_ReturnsOneViewPerItem()
    {
        var chase = new PlaidItem
        {
            Id = 11,
            UserId = 5,
            InstitutionName = "Chase",
            Accounts = [new PlaidAccount { PlaidAccountId = "chase-chk", Name = "Checking", Mask = "0000", AccountType = "depository" }]
        };
        var wells = new PlaidItem
        {
            Id = 12,
            UserId = 5,
            InstitutionName = "Wells Fargo",
            LastSyncedAt = new DateTime(2026, 9, 1),
            Accounts = [new PlaidAccount { PlaidAccountId = "wf-sav", Name = "Savings", Mask = "9999", AccountType = "depository" }]
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([chase, wells]);

        var result = await BuildSut().GetConnectionsAsync(userId: 5);

        Assert.Equal(2, result.Count);
        Assert.Equal([11, 12], result.Select(v => v.PlaidItemId));
        Assert.Equal("Wells Fargo", result[1].InstitutionName);
        Assert.Equal("wf-sav", Assert.Single(result[1].Accounts).PlaidAccountId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetConnections_MapsNeedsReconnect(bool needsReconnect)
    {
        var plaidItem = new PlaidItem { Id = 11, UserId = 5, InstitutionName = "Chase", NeedsReconnect = needsReconnect, Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([plaidItem]);

        var result = await BuildSut().GetConnectionsAsync(userId: 5);

        Assert.Equal(needsReconnect, Assert.Single(result).NeedsReconnect);
    }

    // ── DisconnectAsync (by id) ─────────────────────────────────────────────

    private static readonly IReadOnlyList<string> ChaseAccountIds = ["chk", "card"];

    [Fact]
    public async Task Disconnect_KeepingTransactions_DeletesNoneOfThem()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync(ChaseAccountIds);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.True(result.IsSuccess);
        _txnAccessor.Verify(a => a.DeleteImportedByPlaidAccountIdsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
    }

    [Fact]
    public async Task Disconnect_KeepingTransactions_DropsOnlyItsPendingRows_WhichCouldNeverSettle()
    {
        // QA L4: kept pending rows stayed pending forever and counted in spending.
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).Callback(() => _calls.Add("disconnect")).ReturnsAsync(ChaseAccountIds);
        _txnAccessor
            .Setup(a => a.DeletePendingImportedByPlaidAccountIdsAsync(5, It.Is<IReadOnlyCollection<string>>(ids => ids.Order().SequenceEqual(new[] { "card", "chk" }))))
            .Callback(() => _calls.Add("drop-pending"))
            .ReturnsAsync(2);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.True(result.IsSuccess);
        Assert.Equal(["disconnect", "drop-pending", "bump:5"], _calls);
    }

    [Fact]
    public async Task Disconnect_DeletingTransactions_RevokesThenDisconnectsThenDeletesThatBanksRowsThenRepairsThenBumps()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("revoke")).Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).Callback(() => _calls.Add("disconnect")).ReturnsAsync(ChaseAccountIds);
        _txnAccessor.Setup(a => a.DeleteImportedByPlaidAccountIdsAsync(5, It.Is<IReadOnlyCollection<string>>(ids => ids.Order().SequenceEqual(new[] { "card", "chk" }))))
            .Callback(() => _calls.Add("delete")).ReturnsAsync(7);
        _categoryAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync([]);
        _txnAccessor.Setup(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>()))
            .Callback(() => _calls.Add("re-pair")).ReturnsAsync([]);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: true);

        Assert.True(result.IsSuccess);
        // Credentials go first, so a failure deleting rows never leaves a live connection behind.
        Assert.Equal(["revoke", "disconnect", "delete", "re-pair", "bump:5"], _calls);
    }

    [Fact]
    public async Task Disconnect_DeletingTransactions_ItemNotFound_DeletesNothing()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Undecryptable);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync((IReadOnlyList<string>?)null);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: true);

        Assert.False(result.IsSuccess);
        _txnAccessor.Verify(a => a.DeleteImportedByPlaidAccountIdsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
    }

    [Fact]
    public async Task Disconnect_NeverUsesTheReversibleDeactivate()
    {
        // DeactivateAsync keeps the stored token so the sandbox seed can restore it; a user disconnect must wipe it.
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync(ChaseAccountIds);

        await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        _itemAccessor.Verify(a => a.DeactivateAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }


    [Fact]
    public async Task Disconnect_RevokesPlaidItemAndDisconnectsOnlyThatItem()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync(ChaseAccountIds);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.True(result.IsSuccess);
        // /item/remove is what stops Plaid's per-Item billing.
        _plaidAccessor.Verify(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()), Times.Once);
        _itemAccessor.Verify(a => a.DisconnectAsync(5, 11), Times.Once);
        _itemAccessor.Verify(a => a.DisconnectAsync(It.IsAny<int>(), It.Is<int>(id => id != 11)), Times.Never);
    }

    [Fact]
    public async Task Disconnect_ItemUnknownInactiveOrOwnedByAnotherUser_ReturnsFailureWithoutSideEffects()
    {
        // The accessor scopes the lookup by (userId, plaidItemId), so another user's item, an unknown id,
        // and an already-inactive item all come back as null.
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 99)).ReturnsAsync(AccessTokenLookup.NotFound);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 99, deleteTransactions: false);

        Assert.False(result.IsSuccess);
        Assert.Equal("Bank connection not found", result.Error);
        _plaidAccessor.Verify(a => a.RemoveItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _itemAccessor.Verify(a => a.DisconnectAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Disconnect_PlaidRevokeFails_StillDeactivatesLocally()
    {
        // Plaid may be down or the item already revoked. We still soft-delete locally to free the user.
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync(ChaseAccountIds);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.DisconnectAsync(5, 11), Times.Once);
    }

    [Fact]
    public async Task Should_SkipPlaidRemoveDeactivateAndSucceed_When_TokenIsUndecryptable()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Undecryptable);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync(ChaseAccountIds);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.DisconnectAsync(5, 11), Times.Once);
        _plaidAccessor.Verify(a => a.RemoveItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Should_LogWarning_When_DisconnectingAnItemWithAnUndecryptableToken()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Undecryptable);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync(ChaseAccountIds);

        await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        VerifyWarningLogged(Times.Once());
    }

    [Fact]
    public async Task Should_ReturnNotFound_When_TokenIsUndecryptableAndItemWasDeactivatedConcurrently()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Undecryptable);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync((IReadOnlyList<string>?)null);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.False(result.IsSuccess);
        Assert.Equal("Bank connection not found", result.Error);
    }

    [Fact]
    public async Task Disconnect_ItemDeactivatedConcurrently_ReturnsFailure()
    {
        // Token read succeeded but the row was deactivated between the read and the write.
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync((IReadOnlyList<string>?)null);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.False(result.IsSuccess);
        Assert.Equal("Bank connection not found", result.Error);
    }

    // ── MarkReconnectedAsync ────────────────────────────────────────────────

    [Fact]
    public async Task MarkReconnected_OwnedActiveItem_ClearsFlag()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([ChaseItem()]);
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(11, false)).Returns(Task.CompletedTask);

        var result = await BuildSut().MarkReconnectedAsync(userId: 5, plaidItemId: 11);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(11, false), Times.Once);
    }

    [Theory]
    [InlineData(5, 99)] // unknown or inactive id: absent from the user's active items
    [InlineData(6, 11)] // item 11 belongs to user 5
    public async Task MarkReconnected_ItemUnknownInactiveOrOwnedByAnotherUser_ReturnsNotFoundWithoutWriting(int userId, int plaidItemId)
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([ChaseItem()]);
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(6)).ReturnsAsync([]);

        var result = await BuildSut().MarkReconnectedAsync(userId, plaidItemId);

        Assert.False(result.IsSuccess);
        Assert.Equal("Bank connection not found", result.Error);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
    }

    // ── HandleWebhookAsync ──────────────────────────────────────

    private const string ValidJwt = "header.payload.signature";
    private static readonly PlaidJwkDto TestJwk = new("EC", "P-256", "x", "y", "kid-1", "sig", "ES256");

    /// <summary>Arranges a fully-verified webhook: kid extracted, JWK fetched, signature valid.</summary>
    private void ArrangeVerifiedWebhook(string rawBody)
    {
        _webhookEngine.Setup(e => e.ExtractKeyId(ValidJwt)).Returns("kid-1");
        _plaidAccessor.Setup(a => a.GetWebhookVerificationKeyAsync("kid-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestJwk);
        _webhookEngine.Setup(e => e.VerifyWebhook(ValidJwt, TestJwk, rawBody)).Returns(true);
    }

    /// <summary>Sets up all accessor calls a verified sync of <paramref name="plaidItemId"/> will make.</summary>
    private void ArrangeSyncForItem(string plaidItemId, PlaidItem item)
    {
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync(plaidItemId)).ReturnsAsync(item);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync(plaidItemId)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(item.UserId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = item.UserId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", item.SyncCursor, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult(
                Added: [new("plaid-txn-1", "plaid-acct-1", 4.50m, DateTime.Today, "Starbucks", "STARBUCKS", false, "FOOD_AND_DRINK")],
                Modified: [],
                RemovedTransactionIds: [],
                NextCursor: "next-cursor"));
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>())).ReturnsAsync((1, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(item.Id, "next-cursor", It.IsAny<DateTime>()))
            .Returns(Task.CompletedTask);
    }

    private static PlaidItem ItemFor(string plaidItemId) => new()
    {
        Id = 11,
        UserId = 5,
        PlaidItemId = plaidItemId,
        SyncCursor = "prev-cursor",
        Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1" }]
    };

    [Fact]
    public async Task Webhook_ValidTransactionsSyncUpdatesAvailable_LooksUpItemAndSyncs()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);
        ArrangeSyncForItem("plaid-item-1", ItemFor("plaid-item-1"));

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.GetByPlaidItemIdAsync("plaid-item-1"), Times.Once);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task Webhook_InvalidVerification_NoSyncReturnsSilentSuccess()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        _webhookEngine.Setup(e => e.ExtractKeyId(ValidJwt)).Returns("kid-1");
        _plaidAccessor.Setup(a => a.GetWebhookVerificationKeyAsync("kid-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestJwk);
        _webhookEngine.Setup(e => e.VerifyWebhook(ValidJwt, TestJwk, body)).Returns(false);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        // Silent reject: neutral success, but NO item lookup and NO sync.
        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.GetByPlaidItemIdAsync(It.IsAny<string>()), Times.Never);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_UnparseableKid_ReturnsSilentSuccessWithoutFetchingKey()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        _webhookEngine.Setup(e => e.ExtractKeyId(ValidJwt)).Returns((string?)null);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.GetWebhookVerificationKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _itemAccessor.Verify(a => a.GetByPlaidItemIdAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_NonTransactionsType_IgnoredNoSync()
    {
        var body = """{"webhook_type":"ITEM","webhook_code":"ERROR","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.GetByPlaidItemIdAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_UnknownTransactionsCode_IgnoredNoSync()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"RECURRING_TRANSACTIONS_UPDATE","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.GetByPlaidItemIdAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_ItemTokenUndecryptable_ReturnsSilentSuccessAndLogsWithoutSync()
    {
        // Plaid retries non-2xx webhooks, and a lost key ring will not heal on retry: acknowledge and wait for re-link.
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(ItemFor("plaid-item-1"));
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Undecryptable);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        VerifyWarningLogged(Times.Once());
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_UnknownItemId_NoOpSuccess()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"DEFAULT_UPDATE","item_id":"ghost-item"}""";
        ArrangeVerifiedWebhook(body);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("ghost-item")).ReturnsAsync((PlaidItem?)null);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Webhook — ITEM login events ─────────────────────────────────────────

    [Theory]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"ERROR","item_id":"plaid-item-1","error":{"error_code":"ITEM_LOGIN_REQUIRED"}}""")]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"PENDING_DISCONNECT","item_id":"plaid-item-1"}""")]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"PENDING_EXPIRATION","item_id":"plaid-item-1","consent_expiration_time":"2026-11-01T00:00:00Z"}""")]
    public async Task Webhook_ItemLoginBrokenOrExpiring_FlagsItemWithoutSyncing(string body)
    {
        ArrangeVerifiedWebhook(body);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(ItemFor("plaid-item-1"));
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(11, true)).Returns(Task.CompletedTask);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(11, true), Times.Once);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_ItemLoginRepaired_ClearsFlag()
    {
        var body = """{"webhook_type":"ITEM","webhook_code":"LOGIN_REPAIRED","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(ItemFor("plaid-item-1"));
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(11, false)).Returns(Task.CompletedTask);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(11, false), Times.Once);
    }

    [Fact]
    public async Task Webhook_PendingExpirationFlag_SurvivesASubsequentSuccessfulSync()
    {
        // Regression: PENDING_EXPIRATION arrives once, while the login still works, so the next sync succeeds.
        // That success must not clear the warning; only LOGIN_REPAIRED or MarkReconnected may.
        var body = """{"webhook_type":"ITEM","webhook_code":"PENDING_EXPIRATION","item_id":"plaid-item-1"}""";
        var item = ItemFor("plaid-item-1");
        ArrangeVerifiedWebhook(body);
        ArrangeSyncForItem("plaid-item-1", item);
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(11, true)).Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([item]);
        var sut = BuildSut();

        await sut.HandleWebhookAsync(ValidJwt, body);
        var sync = await sut.SyncAsync(userId: 5);

        Assert.True(sync.IsSuccess);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(11, true), Times.Once);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(It.IsAny<int>(), false), Times.Never);
    }

    [Fact]
    public async Task Webhook_TransactionsSyncHitsItemLoginRequired_FlagsItem()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(ItemFor("plaid-item-1"));
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync(new List<Account>());
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ThrowsAsync(PlaidError("ITEM_LOGIN_REQUIRED"));
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(11, true)).Returns(Task.CompletedTask);

        await BuildSut().HandleWebhookAsync(ValidJwt, body);

        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(11, true), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Theory]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"ERROR","item_id":"plaid-item-1","error":{"error_code":"INSTITUTION_DOWN"}}""")]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"ERROR","item_id":"plaid-item-1","error":null}""")]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"WEBHOOK_UPDATE_ACKNOWLEDGED","item_id":"plaid-item-1"}""")]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"NEW_ACCOUNTS_AVAILABLE","item_id":"plaid-item-1"}""")]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"LOGIN_REPAIRED"}""")]
    [InlineData("""{"webhook_type":7,"webhook_code":"LOGIN_REPAIRED","item_id":"plaid-item-1"}""")]
    [InlineData("""[]""")]
    [InlineData("""not json""")]
    public async Task Webhook_OtherItemCodeOrMalformedBody_IgnoredWithoutLookup(string body)
    {
        ArrangeVerifiedWebhook(body);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.GetByPlaidItemIdAsync(It.IsAny<string>()), Times.Never);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_ItemEventForUnknownItem_NoOpSuccess()
    {
        var body = """{"webhook_type":"ITEM","webhook_code":"PENDING_DISCONNECT","item_id":"ghost-item"}""";
        ArrangeVerifiedWebhook(body);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("ghost-item")).ReturnsAsync((PlaidItem?)null);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Webhook_ItemEventWithInvalidVerification_IgnoredWithoutFlagging()
    {
        var body = """{"webhook_type":"ITEM","webhook_code":"PENDING_DISCONNECT","item_id":"plaid-item-1"}""";
        _webhookEngine.Setup(e => e.ExtractKeyId(ValidJwt)).Returns("kid-1");
        _plaidAccessor.Setup(a => a.GetWebhookVerificationKeyAsync("kid-1", It.IsAny<CancellationToken>())).ReturnsAsync(TestJwk);
        _webhookEngine.Setup(e => e.VerifyWebhook(ValidJwt, TestJwk, body)).Returns(false);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
    }

    // ── SweepAllAsync ───────────────────────────────────────────────────────

    private void ArrangeSweepSyncForItem(PlaidItem item)
    {
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync(item.PlaidItemId)).ReturnsAsync(AccessTokenLookup.Found($"token-{item.Id}"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(item.UserId)).ReturnsAsync(new List<Account>());
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync($"token-{item.Id}", item.SyncCursor, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult([], [], [], "next"));
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>())).ReturnsAsync((0, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(item.Id, "next", It.IsAny<DateTime>())).Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Sweep_SyncsEveryActiveItem()
    {
        var itemA = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-a", SyncCursor = "c-a", Accounts = [] };
        var itemB = new PlaidItem { Id = 2, UserId = 20, PlaidItemId = "item-b", SyncCursor = "c-b", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([itemA, itemB]);
        ArrangeSweepSyncForItem(itemA);
        ArrangeSweepSyncForItem(itemB);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-1", "c-a", It.IsAny<CancellationToken>()), Times.Once);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-2", "c-b", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_OneItemThrows_OthersStillSync()
    {
        var bad = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-bad", SyncCursor = "c-bad", Accounts = [] };
        var good = new PlaidItem { Id = 2, UserId = 20, PlaidItemId = "item-good", SyncCursor = "c-good", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([bad, good]);

        // Bad item blows up during token fetch.
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-bad")).ThrowsAsync(new Exception("boom"));
        ArrangeSweepSyncForItem(good);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-2", "c-good", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_ItemLoginRequired_FlagsItemAndContinuesWithOthers()
    {
        // The sweep's per-item catch-all would swallow a strict-mock MockException, so the flag write is verified explicitly.
        var locked = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-locked", SyncCursor = "c-locked", Accounts = [] };
        var good = new PlaidItem { Id = 2, UserId = 20, PlaidItemId = "item-good", SyncCursor = "c-good", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([locked, good]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-locked")).ReturnsAsync(AccessTokenLookup.Found("token-1"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(10)).ReturnsAsync(new List<Account>());
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("token-1", "c-locked", It.IsAny<CancellationToken>()))
            .ThrowsAsync(PlaidError("ITEM_LOGIN_REQUIRED"));
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(1, true)).Returns(Task.CompletedTask);
        ArrangeSweepSyncForItem(good);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.SetNeedsReconnectAsync(1, true), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(1, It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(2, "next", It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task Should_SkipUndecryptableItemWithWarningAndSyncOthers_When_Sweeping()
    {
        _options.WebhookUrl = "https://tunnel.example/api/plaid/webhook";
        var broken = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-broken", SyncCursor = "c-broken", Accounts = [] };
        var good = new PlaidItem { Id = 2, UserId = 20, PlaidItemId = "item-good", SyncCursor = "c-good", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([broken, good]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("item-broken")).ReturnsAsync(AccessTokenLookup.Undecryptable);
        ArrangeSweepSyncForItem(good);
        _plaidAccessor.Setup(a => a.UpdateWebhookAsync("token-2", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-2", "c-good", It.IsAny<CancellationToken>()), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(1, It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
        VerifyWarningLogged(Times.Once());
    }

    [Fact]
    public async Task Sweep_WebhookConfigured_RegistersWebhookOnActiveItems()
    {
        _options.WebhookUrl = "https://tunnel.example/api/plaid/webhook";
        var item = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-a", SyncCursor = "c-a", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([item]);
        ArrangeSweepSyncForItem(item);
        _plaidAccessor.Setup(a => a.UpdateWebhookAsync("token-1", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.UpdateWebhookAsync("token-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_WebhookNotConfigured_DoesNotRegisterWebhook()
    {
        // Default _options.WebhookUrl is empty — no UpdateWebhookAsync call should occur.
        var item = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-a", SyncCursor = "c-a", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([item]);
        ArrangeSweepSyncForItem(item);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.UpdateWebhookAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Webhook — additional coverage (johnny review) ───────────────────────

    [Fact]
    public async Task Webhook_JwkFetchThrows_ReturnsSilentSuccessNoSync()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        _webhookEngine.Setup(e => e.ExtractKeyId(ValidJwt)).Returns("kid-1");
        _plaidAccessor.Setup(a => a.GetWebhookVerificationKeyAsync("kid-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid key endpoint down"));

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        // A transient JWK-fetch failure must not throw and must not verify/sync — neutral success.
        Assert.True(result.IsSuccess);
        _webhookEngine.Verify(e => e.VerifyWebhook(It.IsAny<string>(), It.IsAny<PlaidJwkDto>(), It.IsAny<string>()), Times.Never);
        _itemAccessor.Verify(a => a.GetByPlaidItemIdAsync(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("SYNC_UPDATES_AVAILABLE")]
    [InlineData("DEFAULT_UPDATE")]
    [InlineData("HISTORICAL_UPDATE")]
    [InlineData("INITIAL_UPDATE")]
    public async Task Webhook_EachActionableCode_TriggersSync(string webhookCode)
    {
        var body = $$"""{"webhook_type":"TRANSACTIONS","webhook_code":"{{webhookCode}}","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);
        ArrangeSyncForItem("plaid-item-1", ItemFor("plaid-item-1"));

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task Webhook_VerifiedButDownstreamSyncThrows_ReturnsFailureWithoutThrowing()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(ItemFor("plaid-item-1"));
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _accountAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync(new List<Account>());
        // The Plaid sync call fails — the handler surfaces a failure Result but never throws.
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid sync down"));

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Webhook_RealEngine_ValidSignedJwt_FlowsThroughToSync()
    {
        // Integration: REAL PlaidWebhookEngine (not the mock). Proves the Manager passes the raw body
        // verbatim to the engine and that a genuinely-valid ES256 token drives a sync end-to-end.
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        var jwt = SignValidJwt(key, body, keyId: "real-kid");
        var jwk = JwkFor(key, "real-kid");

        _plaidAccessor.Setup(a => a.GetWebhookVerificationKeyAsync("real-kid", It.IsAny<CancellationToken>()))
            .ReturnsAsync(jwk);
        ArrangeSyncForItem("plaid-item-1", ItemFor("plaid-item-1"));

        var sut = BuildSutWithRealWebhookEngine();
        var result = await sut.HandleWebhookAsync(jwt, body);

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()), Times.Once);
    }

    // ── Sweep — additional coverage (johnny review) ─────────────────────────

    [Fact]
    public async Task Sweep_NoActiveItems_SucceedsWithNoDownstreamCalls()
    {
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([]);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _itemAccessor.Verify(a => a.GetAccessTokenByPlaidItemIdAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Sweep_AdvancesCursorForEachItem()
    {
        var itemA = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-a", SyncCursor = "c-a", Accounts = [] };
        var itemB = new PlaidItem { Id = 2, UserId = 20, PlaidItemId = "item-b", SyncCursor = "c-b", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([itemA, itemB]);
        ArrangeSweepSyncForItem(itemA);
        ArrangeSweepSyncForItem(itemB);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(1, "next", It.IsAny<DateTime>()), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(2, "next", It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_UpdateWebhookThrows_ItemStillSyncsAndOthersUnaffected()
    {
        // Pins fix #2: webhook registration is best-effort in its own try/catch, so a failed
        // /item/webhook/update never skips that item's sync — and a second good item still syncs.
        _options.WebhookUrl = "https://tunnel.example/api/plaid/webhook";
        var flaky = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-flaky", SyncCursor = "c-flaky", Accounts = [] };
        var good = new PlaidItem { Id = 2, UserId = 20, PlaidItemId = "item-good", SyncCursor = "c-good", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([flaky, good]);
        ArrangeSweepSyncForItem(flaky);
        ArrangeSweepSyncForItem(good);

        // Registration fails only for the flaky item; succeeds for the good one.
        _plaidAccessor.Setup(a => a.UpdateWebhookAsync("token-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("webhook update failed"));
        _plaidAccessor.Setup(a => a.UpdateWebhookAsync("token-2", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var result = await BuildSut().SweepAllAsync();

        Assert.True(result.IsSuccess);
        // The flaky item still synced despite its registration throwing.
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-1", "c-flaky", It.IsAny<CancellationToken>()), Times.Once);
        _itemAccessor.Verify(a => a.UpdateSyncStateAsync(1, "next", It.IsAny<DateTime>()), Times.Once);
        // The good item is unaffected.
        _plaidAccessor.Verify(a => a.SyncTransactionsAsync("token-2", "c-good", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Cash flow: classification, transfer pairing, balances ───────────────

    private PlaidItem StubSyncWith(PlaidSyncResult syncResult, IReadOnlyList<Category>? categories = null)
    {
        const int userId = 5;
        var plaidItem = new PlaidItem
        {
            Id = 11,
            UserId = userId,
            PlaidItemId = "plaid-item-1",
            SyncCursor = "prev-cursor",
            Accounts = [new PlaidAccount { Id = 1, PlaidAccountId = "plaid-acct-1", Name = "Plaid Checking", Mask = "0000" }]
        };
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([plaidItem]);
        _itemAccessor.Setup(a => a.GetAccessTokenByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, syncResult.NextCursor, It.IsAny<DateTime>())).Returns(Task.CompletedTask);
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(new List<Account>
        {
            new() { Id = 77, UserId = userId, Name = "Chase - Plaid Checking (••0000)", AccountType = "depository" }
        });
        if (categories is not null)
            _categoryAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(categories);
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", "prev-cursor", It.IsAny<CancellationToken>()))
            .ReturnsAsync(syncResult);
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>())).ReturnsAsync((0, 0));
        return plaidItem;
    }

    private static PlaidTransactionDto ZelleIn() =>
        new("plaid-txn-1", "plaid-acct-1", -300m, new DateTime(2026, 10, 1), null, "ZELLE FROM SAM", false, "TRANSFER_IN");

    [Fact]
    public async Task Sync_UpsertedRow_IsClassifiedAgainstTheCategoryTheUserPicked()
    {
        // The user filed this Zelle under their Income-typed "Side gig" category; a re-sync must not flip it back to Expense.
        StubSyncWith(
            new PlaidSyncResult([], [ZelleIn()], [], "next-cursor"),
            [new Category { Id = 9, UserId = 5, Name = "Side gig", CategoryType = "Income" }]);
        _txnAccessor.Setup(a => a.GetByPlaidTransactionIdsAsync(5, It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync([new Transaction { Id = 40, PlaidTransactionId = "plaid-txn-1", CategoryId = 9, TransactionType = "Income" }]);
        List<Transaction>? captured = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => captured = t.ToList())
            .ReturnsAsync((0, 1));

        await BuildSut().SyncAsync(5);

        var mapped = Assert.Single(captured!);
        Assert.Equal(9, mapped.CategoryId);
        Assert.Equal("Income", mapped.TransactionType);
    }

    [Fact]
    public async Task Sync_NewRow_TakesTheCategoryTheUserLastPickedForItsPayee()
    {
        StubSyncWith(
            new PlaidSyncResult([ZelleIn()], [], [], "next-cursor"),
            [new Category { Id = 9, UserId = 5, Name = "Side gig", CategoryType = "Income" }]);
        _txnAccessor.Setup(a => a.GetLatestCategoryByPayeeAsync(5, It.Is<IReadOnlyCollection<string>>(p => p.SequenceEqual(new[] { "ZELLE FROM SAM" }))))
            .ReturnsAsync(new Dictionary<string, int> { ["ZELLE FROM SAM"] = 9 });
        List<Transaction>? captured = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => captured = t.ToList())
            .ReturnsAsync((1, 0));

        await BuildSut().SyncAsync(5);

        var mapped = Assert.Single(captured!);
        Assert.Equal(9, mapped.CategoryId);
        Assert.Equal("Income", mapped.TransactionType);
    }

    [Fact]
    public async Task Sync_NewRow_TakesAMatchingRuleAheadOfTheLearnedPayeePick()
    {
        StubSyncWith(
            new PlaidSyncResult([ZelleIn()], [], [], "next-cursor"),
            [
                new Category { Id = 9, UserId = 5, Name = "Side gig", CategoryType = "Income" },
                new Category { Id = 12, UserId = 5, Name = "Gifts", CategoryType = "Income" },
            ]);
        _txnAccessor.Setup(a => a.GetLatestCategoryByPayeeAsync(5, It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(new Dictionary<string, int> { ["ZELLE FROM SAM"] = 9 });
        _ruleAccessor.Setup(a => a.GetByUserIdAsync(5))
            .ReturnsAsync([new CategoryRule { Id = 1, UserId = 5, Pattern = "zelle from", MatchType = CategoryRuleMatchType.Contains, CategoryId = 12 }]);
        List<Transaction>? captured = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => captured = t.ToList())
            .ReturnsAsync((1, 0));

        await BuildSut().SyncAsync(5);

        var mapped = Assert.Single(captured!);
        Assert.Equal(12, mapped.CategoryId);
        Assert.Equal("Income", mapped.TransactionType);
    }

    [Fact]
    public async Task Sync_UpsertedRow_KeepsItsCategory_When_ARuleMatches()
    {
        // A category already on the row (picked by hand or filed earlier) is never overwritten by a rule (BUD-24 AC-4).
        StubSyncWith(
            new PlaidSyncResult([], [ZelleIn()], [], "next-cursor"),
            [
                new Category { Id = 9, UserId = 5, Name = "Side gig", CategoryType = "Income" },
                new Category { Id = 12, UserId = 5, Name = "Gifts", CategoryType = "Income" },
            ]);
        _txnAccessor.Setup(a => a.GetByPlaidTransactionIdsAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync([new Transaction { Id = 40, PlaidTransactionId = "plaid-txn-1", CategoryId = 9, TransactionType = "Income" }]);
        _ruleAccessor.Setup(a => a.GetByUserIdAsync(5))
            .ReturnsAsync([new CategoryRule { Id = 1, UserId = 5, Pattern = "zelle", MatchType = CategoryRuleMatchType.Contains, CategoryId = 12 }]);
        List<Transaction>? captured = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => captured = t.ToList())
            .ReturnsAsync((0, 1));

        await BuildSut().SyncAsync(5);

        Assert.Equal(9, Assert.Single(captured!).CategoryId);
    }

    [Fact]
    public async Task Sync_NewRow_IsClassifiedByItsResolvedCategoryType()
    {
        StubSyncWith(
            new PlaidSyncResult([ZelleIn()], [], [], "next-cursor"),
            [new Category { Id = 9, UserId = 5, Name = "Side gig", CategoryType = "Income", PlaidCategoryPrimary = "TRANSFER_IN" }]);
        List<Transaction>? captured = null;
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback<int, IEnumerable<Transaction>>((_, t) => captured = t.ToList())
            .ReturnsAsync((1, 0));

        await BuildSut().SyncAsync(5);

        Assert.Equal("Income", Assert.Single(captured!).TransactionType);
    }

    [Fact]
    public async Task Sync_PairsOwnAccountTransfersBetweenLinkedCashAccounts()
    {
        var item = StubSyncWith(new PlaidSyncResult([], [], [], "next-cursor"));
        item.Accounts.Add(new PlaidAccount { PlaidAccountId = "chk", AccountType = "depository" });
        item.Accounts.Add(new PlaidAccount { PlaidAccountId = "sav", AccountType = "depository" });
        _txnAccessor.Setup(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(
            [
                new Transaction { Id = 1, AccountId = 77, PlaidAccountId = "chk", Amount = -500m, OccurredAt = new DateTime(2026, 10, 1), PlaidCategoryPrimary = "TRANSFER_OUT", TransactionType = "Expense" },
                new Transaction { Id = 2, AccountId = 78, PlaidAccountId = "sav", Amount = 500m, OccurredAt = new DateTime(2026, 10, 2), PlaidCategoryPrimary = "TRANSFER_IN", TransactionType = "Expense" }
            ]);
        IReadOnlyList<TransferUpdate>? written = null;
        _txnAccessor.Setup(a => a.ApplyTransferUpdatesAsync(It.IsAny<IReadOnlyList<TransferUpdate>>()))
            .Callback<IReadOnlyList<TransferUpdate>>(updates => written = updates)
            .Returns(Task.CompletedTask);

        var result = await BuildSut().SyncAsync(5);

        Assert.True(result.IsSuccess);
        Assert.Equal([new TransferUpdate(1, "Transfer", 78), new TransferUpdate(2, "Transfer", 77)], written!.OrderBy(u => u.TransactionId));
    }

    [Fact]
    public async Task Sync_ALegThatStealsAnInflow_RevertsTheOutflowItsOldPartnerLeftBehind_EvenWeeksAfterTheBatch()
    {
        // Stored and settled: Sep 15 out pairs Sep 13 in, Sep 22 out pairs Sep 19 in. The sync lands a Sep 10 outflow,
        // which takes Sep 13; Sep 15 moves on to Sep 19, so Sep 22 is left without a partner and must revert.
        var newLeg = new PlaidTransactionDto("new-out", "plaid-acct-1", 100m, new DateTime(2026, 9, 10), null, "TO SAVINGS", false, "TRANSFER_OUT");
        var item = StubSyncWith(new PlaidSyncResult([newLeg], [], [], "next-cursor"));
        item.Accounts.First().AccountType = "depository";
        item.Accounts.Add(new PlaidAccount { PlaidAccountId = "sav", AccountType = "depository" });
        Transaction Leg(int id, decimal amount, int day, string type, int? transferAccountId) => new()
        {
            Id = id,
            AccountId = amount < 0 ? 77 : 78,
            PlaidAccountId = amount < 0 ? "plaid-acct-1" : "sav",
            Amount = amount,
            OccurredAt = new DateTime(2026, 9, day),
            PlaidCategoryPrimary = amount < 0 ? "TRANSFER_OUT" : "TRANSFER_IN",
            TransactionType = type,
            TransferAccountId = transferAccountId
        };
        var store = new List<Transaction>
        {
            Leg(1, 100m, 13, "Transfer", 77),
            Leg(2, -100m, 15, "Transfer", 78),
            Leg(3, 100m, 19, "Transfer", 77),
            Leg(4, -100m, 22, "Transfer", 78),
            Leg(5, -100m, 10, "Expense", null) // the upserted batch row
        };
        _txnAccessor.Setup(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync(store);
        IReadOnlyList<TransferUpdate>? written = null;
        _txnAccessor.Setup(a => a.ApplyTransferUpdatesAsync(It.IsAny<IReadOnlyList<TransferUpdate>>()))
            .Callback<IReadOnlyList<TransferUpdate>>(updates => written = updates)
            .Returns(Task.CompletedTask);

        await BuildSut().SyncAsync(5);

        Assert.Equal(
            [new TransferUpdate(4, "Expense", null), new TransferUpdate(5, "Transfer", 78)],
            written!.OrderBy(u => u.TransactionId));
    }

    [Fact]
    public async Task Sync_TransferLegWhosePartnerPlaidRemoved_RevertsUsingItsCategory()
    {
        StubSyncWith(
            new PlaidSyncResult([], [], ["partner-leg"], "next-cursor"),
            [new Category { Id = 9, UserId = 5, Name = "Side gig", CategoryType = "Income" }]);
        _txnAccessor.Setup(a => a.DeleteByPlaidTransactionIdsAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>())).ReturnsAsync(1);
        _txnAccessor.Setup(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(
            [
                new Transaction { Id = 2, AccountId = 78, PlaidAccountId = "sav", Amount = 500m, OccurredAt = new DateTime(2026, 10, 2), PlaidCategoryPrimary = "TRANSFER_IN", TransactionType = "Transfer", TransferAccountId = 77, CategoryId = 9 }
            ]);
        IReadOnlyList<TransferUpdate>? written = null;
        _txnAccessor.Setup(a => a.ApplyTransferUpdatesAsync(It.IsAny<IReadOnlyList<TransferUpdate>>()))
            .Callback<IReadOnlyList<TransferUpdate>>(updates => written = updates)
            .Returns(Task.CompletedTask);

        await BuildSut().SyncAsync(5);

        Assert.Equal([new TransferUpdate(2, "Income", null)], written);
    }

    [Fact]
    public async Task Sync_TransferPairingFailure_StillReportsTheSync()
    {
        // Pairing re-runs on every sync, so a failure here is logged and retried next time, not surfaced.
        StubSyncWith(new PlaidSyncResult([], [], [], "next-cursor"));
        _txnAccessor.Setup(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>()))
            .ThrowsAsync(new InvalidOperationException("db blip"));

        var result = await BuildSut().SyncAsync(5);

        Assert.True(result.IsSuccess);
        VerifyWarningLogged(Times.Once());
    }

    [Fact]
    public async Task Sync_NothingTouched_SkipsPayeeLookups_ButStillRePairsSoAFailedPairingRetries()
    {
        StubSyncWith(new PlaidSyncResult([], [], [], "next-cursor"));

        var result = await BuildSut().SyncAsync(5);

        Assert.True(result.IsSuccess);
        _txnAccessor.Verify(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>()), Times.Once);
        _txnAccessor.Verify(a => a.GetLatestCategoryByPayeeAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
    }

    [Fact]
    public async Task Sync_PersistsTheCachedBalancesSyncReturns()
    {
        IReadOnlyList<PlaidAccountDto> accounts = [new("plaid-acct-1", "Plaid Checking", "0000", "depository", "checking", 1234.56m)];
        StubSyncWith(new PlaidSyncResult([], [], [], "next-cursor", accounts));
        _itemAccessor.Setup(a => a.UpdateBalancesAsync(11, accounts)).Returns(Task.CompletedTask);

        await BuildSut().SyncAsync(5);

        _itemAccessor.Verify(a => a.UpdateBalancesAsync(11, accounts), Times.Once);
    }

    [Fact]
    public async Task Exchange_StoresTheLinkTimeBalanceOnTheAccountSnapshot()
    {
        const int userId = 5;
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidExchangeResult("access-token-xyz", "plaid-item-1"));
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-1", "ins_3", "Chase", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaidAccountDto> { new("plaid-acct-1", "Plaid Checking", "0000", "depository", "checking", 812.40m) });
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(userId)).ReturnsAsync([]);
        _accountAccessor.Setup(a => a.GetByUserIdAsync(userId)).ReturnsAsync(Array.Empty<Account>());
        _accountAccessor.Setup(a => a.CreateAsync(It.IsAny<Account>())).ReturnsAsync(77);
        IReadOnlyList<PlaidAccount>? snapshots = null;
        _itemAccessor.Setup(a => a.AddAsync(userId, "access-token-xyz", "plaid-item-1", "ins_3", "Chase", null, It.IsAny<IReadOnlyList<PlaidAccount>>()))
            .Callback<int, string, string, string, string, DateTime?, IReadOnlyList<PlaidAccount>>((_, _, _, _, _, _, a) => snapshots = a)
            .ReturnsAsync(11);
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult([], [], [], "cursor-after"));
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>())).ReturnsAsync((0, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "cursor-after", It.IsAny<DateTime>())).Returns(Task.CompletedTask);

        await BuildSut().ExchangePublicTokenAsync(userId, "public-token");

        Assert.Equal(812.40m, Assert.Single(snapshots!).CurrentBalance);
    }

    // ── Data version (live refresh) ─────────────────────────────────────────

    private void VerifyNeverBumped() => _dataVersion.Verify(d => d.BumpAsync(It.IsAny<int>()), Times.Never);

    [Fact]
    public async Task Sync_EvenWithNoChanges_BumpsAfterTransferPairing()
    {
        StubSyncWith(new PlaidSyncResult([], [], [], "next-cursor"));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()))
            .Callback(() => _calls.Add("sync-state"))
            .Returns(Task.CompletedTask);
        _txnAccessor.Setup(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>()))
            .Callback(() => _calls.Add("pair"))
            .ReturnsAsync([]);

        var result = await BuildSut().SyncAsync(5);

        Assert.True(result.IsSuccess);
        Assert.Equal(["sync-state", "pair", "bump:5"], _calls);
    }

    [Fact]
    public async Task Sync_TransferPairingFails_StillBumps()
    {
        StubSyncWith(new PlaidSyncResult([], [], [], "next-cursor"));
        _txnAccessor.Setup(a => a.GetTransferCandidatesAsync(5, It.IsAny<IReadOnlyCollection<string>>()))
            .ThrowsAsync(new InvalidOperationException("db blip"));

        await BuildSut().SyncAsync(5);

        _dataVersion.Verify(d => d.BumpAsync(5), Times.Once);
    }

    [Fact]
    public async Task Sync_PlaidFailsWithAnotherErrorCode_DoesNotBump()
    {
        ArrangeItemSyncThrows(PlaidError("INSTITUTION_DOWN"));

        await BuildSut().SyncAsync(userId: 5);

        VerifyNeverBumped();
    }

    [Fact]
    public async Task Sync_NothingDue_DoesNotBump()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([]);

        await BuildSut().SyncAsync(5);

        VerifyNeverBumped();
    }

    [Fact]
    public async Task Sync_ItemLoginRequired_BumpsAfterFlaggingTheItem()
    {
        ArrangeItemSyncThrows(PlaidError("ITEM_LOGIN_REQUIRED"));
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(1, true)).Callback(() => _calls.Add("flag")).Returns(Task.CompletedTask);

        await BuildSut().SyncAsync(userId: 5);

        Assert.Equal(["flag", "bump:5"], _calls);
    }

    /// <summary>
    /// Arranges a sync for user 5 that imports a row, removes another and carries balances, recording each write in
    /// <see cref="_calls"/>; the write named by <paramref name="failingStep"/> throws after recording itself.
    /// </summary>
    private void ArrangeRecordedSyncWithRows(string? failingStep = null)
    {
        IReadOnlyList<PlaidAccountDto> balances = [new("plaid-acct-1", "Plaid Checking", "0000", "depository", "checking", 10m)];
        StubSyncWith(new PlaidSyncResult([ZelleIn()], [], ["removed-1"], "next-cursor", balances));

        Exception? FailAt(string step)
        {
            _calls.Add(step);
            return step == failingStep ? new InvalidOperationException($"{step} failed") : null;
        }

        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.Is<IEnumerable<Transaction>>(t => t.Any())))
            .Returns(() => FailAt("upsert") is { } ex ? Task.FromException<(int, int)>(ex) : Task.FromResult((1, 0)));
        _txnAccessor.Setup(a => a.DeleteByPlaidTransactionIdsAsync(It.IsAny<int>(), It.Is<IEnumerable<string>>(ids => ids.Contains("removed-1"))))
            .Returns(() => FailAt("delete") is { } ex ? Task.FromException<int>(ex) : Task.FromResult(1));
        _itemAccessor.Setup(a => a.UpdateBalancesAsync(11, balances))
            .Returns(() => FailAt("balances") is { } ex ? Task.FromException(ex) : Task.CompletedTask);
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "next-cursor", It.IsAny<DateTime>()))
            .Returns(() => FailAt("sync-state") is { } ex ? Task.FromException(ex) : Task.CompletedTask);
    }

    [Fact]
    public async Task Sync_WithRows_UpsertsThenDeletesThenSavesSyncStateThenBumps()
    {
        ArrangeRecordedSyncWithRows();

        var result = await BuildSut().SyncAsync(5);

        Assert.True(result.IsSuccess);
        Assert.Equal(["upsert", "delete", "balances", "sync-state", "bump:5"], _calls);
    }

    [Theory]
    [InlineData("delete", new[] { "upsert", "delete", "bump:5" })]
    [InlineData("balances", new[] { "upsert", "delete", "balances", "bump:5" })]
    [InlineData("sync-state", new[] { "upsert", "delete", "balances", "sync-state", "bump:5" })]
    public async Task Sync_WriteAfterTheUpsertThrows_StillBumpsOnce_AndTheFailureStillSurfaces(string failingStep, string[] expected)
    {
        ArrangeRecordedSyncWithRows(failingStep);

        var result = await BuildSut().SyncAsync(5);

        // The upsert committed, so clients must still be told; the exception still reaches SyncAsync's per-item catch.
        Assert.Equal(expected, _calls);
        Assert.False(result.IsSuccess);
        VerifyWarningLogged(Times.Once());
    }

    [Fact]
    public async Task Sync_UpsertThrows_DoesNotBump()
    {
        ArrangeRecordedSyncWithRows("upsert");

        var result = await BuildSut().SyncAsync(5);

        Assert.False(result.IsSuccess);
        Assert.Equal(["upsert"], _calls);
        VerifyNeverBumped();
    }

    // ── Sync metrics (event 2017) ───────────────────────────────────────────

    private const int SyncFinishedEvent = 2017;

    [Fact]
    public async Task Sync_Completed_LogsOneMetricEventWithCountsAndDuration()
    {
        ArrangeRecordedSyncWithRows();
        var logged = TestLoggers.Capture(_logger);

        await BuildSut().SyncAsync(5);

        var metric = Assert.Single(logged, e => e.EventId == SyncFinishedEvent);
        Assert.Equal(LogLevel.Information, metric.Level);
        Assert.Contains("PlaidItemId=11", metric.Fields);
        Assert.Contains("Outcome=Completed", metric.Fields);
        Assert.Contains("Inserted=1", metric.Fields);
        Assert.Contains("Updated=0", metric.Fields);
        Assert.Contains("Removed=1", metric.Fields);
        Assert.Matches(@"DurationMs=\d+", metric.Fields);
    }

    [Fact]
    public async Task Sync_MetricEvent_CarriesCountsOnly_NeverTransactionData()
    {
        ArrangeRecordedSyncWithRows();
        var logged = TestLoggers.Capture(_logger);

        await BuildSut().SyncAsync(5);

        // Exactly these fields: no payee, amount, account name or token can ride along.
        var names = Assert.Single(logged, e => e.EventId == SyncFinishedEvent).Fields
            .Split('\n').Select(line => line[..line.IndexOf('=')]).Order();
        Assert.Equal(
            new[] { "DurationMs", "Inserted", "Outcome", "PlaidItemId", "Removed", "Updated", "{OriginalFormat}" }.Order(),
            names);
    }

    [Theory]
    [InlineData("ITEM_LOGIN_REQUIRED", "LoginRequired")]
    [InlineData("INSTITUTION_DOWN", "FetchFailed")]
    public async Task Sync_PlaidFetchFails_LogsTheMetricEventWithThatOutcome(string errorCode, string outcome)
    {
        ArrangeItemSyncThrows(PlaidError(errorCode));
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(1, true)).Returns(Task.CompletedTask);
        var logged = TestLoggers.Capture(_logger);

        await BuildSut().SyncAsync(userId: 5);

        var metric = Assert.Single(logged, e => e.EventId == SyncFinishedEvent);
        Assert.Contains($"Outcome={outcome}", metric.Fields);
        Assert.Contains("PlaidItemId=1", metric.Fields);
        Assert.Contains("Inserted=0", metric.Fields);
    }

    [Fact]
    public async Task Sync_WriteAfterTheUpsertThrows_LogsTheMetricEventAsFaulted_AndTheFailureStillSurfaces()
    {
        ArrangeRecordedSyncWithRows("delete");
        var logged = TestLoggers.Capture(_logger);

        var result = await BuildSut().SyncAsync(5);

        Assert.False(result.IsSuccess);
        Assert.Contains("Outcome=Faulted", Assert.Single(logged, e => e.EventId == SyncFinishedEvent).Fields);
    }

    [Fact]
    public async Task Sync_NothingDue_LogsNoMetricEvent()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([]);
        var logged = TestLoggers.Capture(_logger);

        await BuildSut().SyncAsync(5);

        Assert.DoesNotContain(logged, e => e.EventId == SyncFinishedEvent);
    }

    /// <summary>Arranges an exchange for user 5 that persists item 11; the follow-up sync is left to the caller.</summary>
    private void ArrangeExchangeThatPersists()
    {
        _plaidAccessor.Setup(a => a.ExchangePublicTokenAsync("public-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidExchangeResult("access-token-xyz", "plaid-item-1"));
        _plaidAccessor.Setup(a => a.GetItemMetadataAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidItemMetadata("plaid-item-1", "ins_3", "Chase", null));
        _plaidAccessor.Setup(a => a.GetAccountsAsync("access-token-xyz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaidAccountDto>());
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([]);
        _accountAccessor.Setup(a => a.GetByUserIdAsync(5)).ReturnsAsync(Array.Empty<Account>());
        _itemAccessor.Setup(a => a.AddAsync(5, "access-token-xyz", "plaid-item-1", "ins_3", "Chase", null, It.IsAny<IReadOnlyList<PlaidAccount>>()))
            .Callback(() => _calls.Add("add"))
            .ReturnsAsync(11);
    }

    [Fact]
    public async Task Exchange_Persisted_BumpsRightAfterTheItemIsAdded_AndAgainAfterTheSync()
    {
        ArrangeExchangeThatPersists();
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", null, It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("plaid-sync"))
            .ReturnsAsync(new PlaidSyncResult([], [], [], "cursor-after"));
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>())).ReturnsAsync((0, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(11, "cursor-after", It.IsAny<DateTime>())).Returns(Task.CompletedTask);

        var result = await BuildSut().ExchangePublicTokenAsync(5, "public-token");

        Assert.True(result.IsSuccess);
        Assert.Equal(["add", "bump:5", "plaid-sync", "bump:5"], _calls);
    }

    [Fact]
    public async Task Exchange_FollowUpSyncFails_StillBumpsForTheNewConnection()
    {
        ArrangeExchangeThatPersists();
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Plaid down"));

        var result = await BuildSut().ExchangePublicTokenAsync(5, "public-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(LinkedButNotSyncedMessage, result.Error);
        Assert.Equal(["add", "bump:5"], _calls);
    }

    private const string LinkedButNotSyncedMessage =
        "Your bank is linked, but its transactions didn't load. Select Refresh all in Settings to try again.";

    [Fact]
    public async Task Exchange_FollowUpSyncThrows_SaysTheBankIsLinkedInsteadOfFailingTheRequest()
    {
        // The bank is saved by now, so a 500 would send the person to link it again and be told it's already linked.
        ArrangeExchangeThatPersists();
        _plaidAccessor.Setup(a => a.SyncTransactionsAsync("access-token-xyz", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaidSyncResult([], [], [], "cursor-after"));
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var result = await BuildSut().ExchangePublicTokenAsync(5, "public-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(LinkedButNotSyncedMessage, result.Error);
    }

    [Fact]
    public async Task Exchange_AlreadyLinked_DoesNotBump()
    {
        ArrangeDuplicateChaseExchange();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-dup", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token-dup");

        VerifyNeverBumped();
    }

    [Fact]
    public async Task Exchange_PersistFailsOrTokenMissing_DoesNotBump()
    {
        ArrangeExchangeWhosePersistFails();
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await BuildSut().ExchangePublicTokenAsync(userId: 5, "public-token");
        await BuildSut().ExchangePublicTokenAsync(userId: 5, "");

        VerifyNeverBumped();
    }

    [Fact]
    public async Task Disconnect_Disconnected_BumpsAfterTheWrite()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Found("access-token-xyz"));
        _plaidAccessor.Setup(a => a.RemoveItemAsync("access-token-xyz", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).Callback(() => _calls.Add("disconnect")).ReturnsAsync(ChaseAccountIds);

        var result = await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        Assert.True(result.IsSuccess);
        Assert.Equal(["disconnect", "bump:5"], _calls);
    }

    [Fact]
    public async Task Disconnect_NotFoundOrDeactivatedConcurrently_DoesNotBump()
    {
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 99)).ReturnsAsync(AccessTokenLookup.NotFound);
        _itemAccessor.Setup(a => a.GetActiveAccessTokenAsync(5, 11)).ReturnsAsync(AccessTokenLookup.Undecryptable);
        _itemAccessor.Setup(a => a.DisconnectAsync(5, 11)).ReturnsAsync((IReadOnlyList<string>?)null);

        await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 99, deleteTransactions: false);
        await BuildSut().DisconnectAsync(userId: 5, plaidItemId: 11, deleteTransactions: false);

        VerifyNeverBumped();
    }

    [Fact]
    public async Task MarkReconnected_OwnedItem_BumpsAfterClearingTheFlag()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([ChaseItem()]);
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(11, false)).Callback(() => _calls.Add("clear")).Returns(Task.CompletedTask);

        await BuildSut().MarkReconnectedAsync(userId: 5, plaidItemId: 11);

        Assert.Equal(["clear", "bump:5"], _calls);
    }

    [Fact]
    public async Task MarkReconnected_NotFound_DoesNotBump()
    {
        _itemAccessor.Setup(a => a.GetAllActiveByUserIdAsync(5)).ReturnsAsync([]);

        await BuildSut().MarkReconnectedAsync(userId: 5, plaidItemId: 11);

        VerifyNeverBumped();
    }

    [Theory]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"PENDING_EXPIRATION","item_id":"plaid-item-1"}""", true)]
    [InlineData("""{"webhook_type":"ITEM","webhook_code":"LOGIN_REPAIRED","item_id":"plaid-item-1"}""", false)]
    public async Task Webhook_ItemEvent_BumpsTheItemOwnersVersionAfterTheFlagWrite(string body, bool flag)
    {
        ArrangeVerifiedWebhook(body);
        var item = ItemFor("plaid-item-1");
        item.UserId = 42;
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("plaid-item-1")).ReturnsAsync(item);
        _itemAccessor.Setup(a => a.SetNeedsReconnectAsync(11, flag)).Callback(() => _calls.Add("flag")).Returns(Task.CompletedTask);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        Assert.Equal(["flag", "bump:42"], _calls);
    }

    [Fact]
    public async Task Webhook_TransactionsSync_BumpsTheItemOwnersVersion()
    {
        var body = """{"webhook_type":"TRANSACTIONS","webhook_code":"SYNC_UPDATES_AVAILABLE","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(body);
        var item = ItemFor("plaid-item-1");
        item.UserId = 42;
        ArrangeSyncForItem("plaid-item-1", item);
        _txnAccessor.Setup(a => a.UpsertImportedAsync(It.IsAny<int>(), It.IsAny<IEnumerable<Transaction>>()))
            .Callback(() => _calls.Add("upsert"))
            .ReturnsAsync((1, 0));
        _itemAccessor.Setup(a => a.UpdateSyncStateAsync(item.Id, "next-cursor", It.IsAny<DateTime>()))
            .Callback(() => _calls.Add("sync-state"))
            .Returns(Task.CompletedTask);

        var result = await BuildSut().HandleWebhookAsync(ValidJwt, body);

        Assert.True(result.IsSuccess);
        Assert.Equal(["upsert", "sync-state", "bump:42"], _calls);
    }

    [Fact]
    public async Task Webhook_UnverifiedNoOpOrUnknownItem_DoesNotBump()
    {
        const string unverified = """{"webhook_type":"ITEM","webhook_code":"PENDING_EXPIRATION","item_id":"plaid-item-x"}""";
        _webhookEngine.Setup(e => e.ExtractKeyId(ValidJwt)).Returns("kid-1");
        _plaidAccessor.Setup(a => a.GetWebhookVerificationKeyAsync("kid-1", It.IsAny<CancellationToken>())).ReturnsAsync(TestJwk);
        _webhookEngine.Setup(e => e.VerifyWebhook(ValidJwt, TestJwk, unverified)).Returns(false);
        await BuildSut().HandleWebhookAsync(ValidJwt, unverified);

        const string noOp = """{"webhook_type":"TRANSACTIONS","webhook_code":"RECURRING_TRANSACTIONS_UPDATE","item_id":"plaid-item-1"}""";
        ArrangeVerifiedWebhook(noOp);
        await BuildSut().HandleWebhookAsync(ValidJwt, noOp);

        const string unknownItem = """{"webhook_type":"ITEM","webhook_code":"PENDING_DISCONNECT","item_id":"plaid-item-gone"}""";
        ArrangeVerifiedWebhook(unknownItem);
        _itemAccessor.Setup(a => a.GetByPlaidItemIdAsync("plaid-item-gone")).ReturnsAsync((PlaidItem?)null);
        await BuildSut().HandleWebhookAsync(ValidJwt, unknownItem);

        VerifyNeverBumped();
    }

    [Fact]
    public async Task Sweep_BumpsEachSyncedItemsOwner()
    {
        var itemA = new PlaidItem { Id = 1, UserId = 10, PlaidItemId = "item-a", SyncCursor = "c-a", Accounts = [] };
        var itemB = new PlaidItem { Id = 2, UserId = 20, PlaidItemId = "item-b", SyncCursor = "c-b", Accounts = [] };
        _itemAccessor.Setup(a => a.GetAllActiveAsync()).ReturnsAsync([itemA, itemB]);
        ArrangeSweepSyncForItem(itemA);
        ArrangeSweepSyncForItem(itemB);
        foreach (var item in new[] { itemA, itemB })
        {
            _itemAccessor.Setup(a => a.UpdateSyncStateAsync(item.Id, "next", It.IsAny<DateTime>()))
                .Callback(() => _calls.Add($"sync-state:{item.Id}"))
                .Returns(Task.CompletedTask);
        }

        await BuildSut().SweepAllAsync();

        Assert.Equal(["sync-state:1", "bump:10", "sync-state:2", "bump:20"], _calls);
    }

    // ── Real-engine harness helpers ─────────────────────────────────────────

    private PlaidManager BuildSutWithRealWebhookEngine() => new(
        _plaidAccessor.Object,
        _itemAccessor.Object,
        _txnAccessor.Object,
        _accountAccessor.Object,
        _categoryAccessor.Object,
        _engine,
        new PlaidWebhookEngine(),
        _dataVersion.Object,
        new Mock<IBudgetPlanAccessor>(MockBehavior.Strict).Object,
        new BudgetPlanEngine(),
        new Mock<ISandboxSeedEngine>(MockBehavior.Strict).Object,
        _ruleAccessor.Object,
        new CategoryRuleEngine(),
        Options.Create(_options),
        NullLogger<PlaidManager>.Instance);

    private static string SignValidJwt(System.Security.Cryptography.ECDsa key, string body, string keyId)
    {
        var headerJson = $$"""{"alg":"ES256","kid":"{{keyId}}","typ":"JWT"}""";
        var iat = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var bodyHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        var payloadJson = $$"""{"iat":{{iat}},"request_body_sha256":"{{bodyHash}}"}""";

        var signingInput = $"{B64Url(System.Text.Encoding.UTF8.GetBytes(headerJson))}.{B64Url(System.Text.Encoding.UTF8.GetBytes(payloadJson))}";
        var signature = key.SignData(System.Text.Encoding.ASCII.GetBytes(signingInput),
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{signingInput}.{B64Url(signature)}";
    }

    private static PlaidJwkDto JwkFor(System.Security.Cryptography.ECDsa key, string keyId)
    {
        var p = key.ExportParameters(includePrivateParameters: false);
        return new PlaidJwkDto("EC", "P-256", B64Url(p.Q.X!), B64Url(p.Q.Y!), keyId, "sig", "ES256");
    }

    private static string B64Url(byte[] bytes) => Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(bytes);
}
