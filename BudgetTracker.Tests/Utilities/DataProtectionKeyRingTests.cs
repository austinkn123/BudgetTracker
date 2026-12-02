using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Data;
using BudgetTracker.Server.Utilities.DataProtection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace BudgetTracker.Tests.Utilities;

/// <summary>
/// The real Data Protection stack moving its key ring from the database to SSM. Each <see cref="ServiceProvider"/> is
/// one deploy of the app: the database (EF InMemory) and SSM (an in-memory fake) outlive them, as they do in prod.
/// The hard requirement is that a Plaid token encrypted before the move still decrypts after it.
/// </summary>
public class DataProtectionKeyRingTests
{
    private const string SsmPath = "/budgettracker-dataprotection";
    private const string Token = "access-sandbox-0000";

    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly Dictionary<string, string> _parameters = new(StringComparer.Ordinal);

    // ── Deploys ─────────────────────────────────────────────────────────────

    /// <summary>The app before this change: keys in the DataProtectionKeys table.</summary>
    private ServiceProvider DatabaseOnly() => Build(b => b.PersistKeysToDbContext<BudgetTrackerDbContext>());

    /// <summary>Stage 1: SSM is the key ring, the database a read fallback that new keys are mirrored to.</summary>
    private ServiceProvider Stage1() => Build(b => b.PersistKeyRing(Configuration(SsmPath)));

    /// <summary>Stage 2: SSM alone, as the library ships it.</summary>
    private ServiceProvider SsmOnly() => Build(b => b.PersistKeysToAWSSystemsManager(SsmPath));

    private ServiceProvider Build(Action<IDataProtectionBuilder> persistKeys)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BudgetTrackerDbContext>(o => o.UseInMemoryDatabase(_databaseName, _databaseRoot));
        // Registered first, so the library's TryAddAWSService keeps it instead of building a real client.
        services.AddSingleton(FakeSsm());
        persistKeys(services.AddDataProtection().SetApplicationName(DataProtectionKeyRing.ApplicationName));
        return services.BuildServiceProvider();
    }

    private static IConfiguration Configuration(string? ssmPath) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [DataProtectionKeyRing.SsmPathKey] = ssmPath })
        .Build();

    private static IDataProtector PlaidProtector(IServiceProvider services) =>
        services.GetRequiredService<IDataProtectionProvider>().CreateProtector(PlaidItemAccessor.DataProtectionPurpose);

    private string ProtectBeforeTheMove()
    {
        using var before = DatabaseOnly();
        return PlaidProtector(before).Protect(Token);
    }

    private IEnumerable<string> KeyParameters() => _parameters.Keys.Where(k => k.StartsWith($"{SsmPath}/key-", StringComparison.Ordinal));

    private int DatabaseKeyCount()
    {
        using var services = DatabaseOnly();
        using var scope = services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<BudgetTrackerDbContext>().DataProtectionKeys.Count();
    }

    // ── Tests ───────────────────────────────────────────────────────────────

    [Fact]
    public void Should_DecryptATokenFromBeforeTheMove_When_Stage1IsDeployed()
    {
        var encrypted = ProtectBeforeTheMove();

        using var stage1 = Stage1();

        Assert.Equal(Token, PlaidProtector(stage1).Unprotect(encrypted));
    }

    [Fact]
    public void Should_CopyTheDatabaseKeyToSsm_When_Stage1FirstLoadsTheKeyRing()
    {
        ProtectBeforeTheMove();

        using (var stage1 = Stage1())
            PlaidProtector(stage1).Protect("anything");

        Assert.Single(KeyParameters());
    }

    [Fact]
    public void Should_DecryptATokenFromBeforeTheMoveWithSsmAlone_After_Stage1HasRun()
    {
        // What stage 2 (removing the database fallback) relies on.
        var encrypted = ProtectBeforeTheMove();
        using (var stage1 = Stage1())
            PlaidProtector(stage1).Unprotect(encrypted);

        using var ssmOnly = SsmOnly();

        Assert.Equal(Token, PlaidProtector(ssmOnly).Unprotect(encrypted));
    }

    [Fact]
    public void Should_NotDecryptWithSsmAlone_When_Stage1NeverLoadedTheKeyRing()
    {
        // The control for the test above: SSM starts empty, so the copy is what makes it work.
        var encrypted = ProtectBeforeTheMove();

        using var ssmOnly = SsmOnly();

        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => PlaidProtector(ssmOnly).Unprotect(encrypted));
    }

    [Fact]
    public void Should_DecryptATokenFromStage1_When_RolledBackToTheDatabaseOnlyBuild()
    {
        ProtectBeforeTheMove();
        string encrypted;
        Guid newKeyId;
        using (var stage1 = Stage1())
        {
            // The key that stage 1 mints when the current one nears expiry; it becomes the default key.
            var now = DateTimeOffset.UtcNow;
            newKeyId = stage1.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90)).KeyId;
            encrypted = PlaidProtector(stage1).Protect(Token);
        }

        using var rolledBack = DatabaseOnly();

        Assert.Contains(rolledBack.GetRequiredService<IKeyManager>().GetAllKeys(), k => k.KeyId == newKeyId);
        Assert.Equal(Token, PlaidProtector(rolledBack).Unprotect(encrypted));
        Assert.Equal(2, KeyParameters().Count());
        Assert.Equal(2, DatabaseKeyCount());
    }

    [Fact]
    public void Should_KeepKeysInTheDatabase_When_NoSsmPathIsConfigured()
    {
        // Local dev and tests: no AWS credentials needed.
        using (var local = Build(b => b.PersistKeyRing(Configuration(null))))
            PlaidProtector(local).Protect(Token);

        Assert.Empty(_parameters);
        Assert.Equal(1, DatabaseKeyCount());
    }

    /// <summary>
    /// The two SSM calls the library makes, over <see cref="_parameters"/>: a non-recursive GetParametersByPath, and
    /// a PutParameter that refuses to overwrite, as SSM does without <c>Overwrite</c>.
    /// </summary>
    private IAmazonSimpleSystemsManagement FakeSsm()
    {
        var ssm = new Mock<IAmazonSimpleSystemsManagement>();
        ssm.Setup(s => s.GetParametersByPathAsync(It.IsAny<GetParametersByPathRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetParametersByPathRequest request, CancellationToken _) => new GetParametersByPathResponse
            {
                Parameters = _parameters
                    .Where(p => p.Key.StartsWith(request.Path, StringComparison.Ordinal) && !p.Key[request.Path.Length..].Contains('/'))
                    .Select(p => new Parameter { Name = p.Key, Value = p.Value, Type = ParameterType.SecureString })
                    .ToList(),
            });
        ssm.Setup(s => s.PutParameterAsync(It.IsAny<PutParameterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PutParameterRequest request, CancellationToken _) =>
            {
                if (_parameters.ContainsKey(request.Name) && request.Overwrite != true)
                    throw new ParameterAlreadyExistsException($"{request.Name} exists");
                Assert.Equal(ParameterType.SecureString, request.Type);
                _parameters[request.Name] = request.Value;
                return new PutParameterResponse();
            });
        return ssm.Object;
    }
}
