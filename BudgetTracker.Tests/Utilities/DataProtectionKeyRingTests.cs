using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Data;
using BudgetTracker.Server.Utilities.DataProtection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace BudgetTracker.Tests.Utilities;

/// <summary>
/// The real Data Protection stack with its key ring in SSM. Each <see cref="ServiceProvider"/> is one deploy (or cold
/// start) of the app: the database (EF InMemory) and SSM (an in-memory fake) outlive them, as they do in prod. The hard
/// requirement is that a token encrypted by an earlier instance still decrypts.
/// </summary>
public class DataProtectionKeyRingTests
{
    private const string SsmPath = "/budgettracker-dataprotection";
    private const string Token = "access-sandbox-0000";

    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly Dictionary<string, string> _parameters = new(StringComparer.Ordinal);
    private bool _ssmIsDown;

    // ── Deploys ─────────────────────────────────────────────────────────────

    /// <summary>Local dev, and the app before the keys moved: keys in the DataProtectionKeys table.</summary>
    private ServiceProvider DatabaseOnly() => Build(b => b.PersistKeyRing(Configuration(null)));

    /// <summary>The app on Lambda: keys in SSM alone.</summary>
    private ServiceProvider OnLambda() => Build(b => b.PersistKeyRing(Configuration(SsmPath)));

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

    private int DatabaseKeyCount()
    {
        using var services = DatabaseOnly();
        using var scope = services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<BudgetTrackerDbContext>().DataProtectionKeys.Count();
    }

    // ── Tests ───────────────────────────────────────────────────────────────

    [Fact]
    public void Should_DecryptAnEarlierInstancesToken_When_TheKeysAreInSsm()
    {
        string encrypted;
        using (var first = OnLambda())
            encrypted = PlaidProtector(first).Protect(Token);

        using var coldStart = OnLambda();

        Assert.Equal(Token, PlaidProtector(coldStart).Unprotect(encrypted));
        Assert.StartsWith($"{SsmPath}/key-", Assert.Single(_parameters).Key);
        Assert.Equal(0, DatabaseKeyCount());
    }

    [Fact]
    public void Should_DecryptATokenFromBeforeTheMove_When_ItsKeyWasCopiedToSsm()
    {
        string encrypted;
        using (var before = DatabaseOnly())
        {
            encrypted = PlaidProtector(before).Protect(Token);
            // What stage 1 of the move did (deploy/README.md, "Data Protection keys").
            using var scope = before.CreateScope();
            var key = Assert.Single(scope.ServiceProvider.GetRequiredService<BudgetTrackerDbContext>().DataProtectionKeys);
            _parameters[$"{SsmPath}/{key.FriendlyName}"] = key.Xml!;
        }

        using var onLambda = OnLambda();

        Assert.Equal(Token, PlaidProtector(onLambda).Unprotect(encrypted));
    }

    [Fact]
    public void Should_FailWithoutMintingAKey_When_SsmCannotBeRead()
    {
        // Treating a failed read as an empty ring would mint a new key and make every stored token look lost.
        string encrypted;
        using (var first = OnLambda())
            encrypted = PlaidProtector(first).Protect(Token);
        _ssmIsDown = true;

        using (var coldStart = OnLambda())
        {
            Assert.ThrowsAny<Exception>(() => PlaidProtector(coldStart).Protect(Token));
            Assert.ThrowsAny<Exception>(() => PlaidProtector(coldStart).Unprotect(encrypted));
        }

        Assert.Single(_parameters);
    }

    [Fact]
    public void Should_KeepKeysInTheDatabase_When_NoSsmPathIsConfigured()
    {
        // Local dev and tests: no AWS credentials needed.
        using (var local = DatabaseOnly())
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
            .ReturnsAsync((GetParametersByPathRequest request, CancellationToken _) => _ssmIsDown
                ? throw new AmazonSimpleSystemsManagementException("SSM is down")
                : new GetParametersByPathResponse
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
