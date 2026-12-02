using BudgetTracker.Domain.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace BudgetTracker.Server.Utilities.DataProtection;

/// <summary>
/// Where the Data Protection key ring lives. The ring encrypts the stored Plaid and Webull access tokens, so losing a
/// key loses every token encrypted with it (deploy/README.md, "Data Protection keys").
/// </summary>
public static class DataProtectionKeyRing
{
    /// <summary>
    /// The SSM path of the key ring, one SecureString parameter per key. Set on Lambda by deploy/template.yaml
    /// (<c>DataProtection__SsmPath</c>). Unset (local dev, tests), the keys stay in the database.
    /// </summary>
    public const string SsmPathKey = "DataProtection:SsmPath";

    /// <summary>Part of every key's purpose chain: changing it invalidates every stored token.</summary>
    public const string ApplicationName = "BudgetTracker";

    /// <summary>
    /// Persists the key ring to SSM, with the database kept as a read fallback that is copied over and mirrored
    /// (<see cref="MigratingXmlRepository"/>), when <see cref="SsmPathKey"/> is set; otherwise to the database.
    /// </summary>
    public static IDataProtectionBuilder PersistKeyRing(this IDataProtectionBuilder builder, IConfiguration configuration)
    {
        var ssmPath = configuration[SsmPathKey];
        if (string.IsNullOrWhiteSpace(ssmPath))
            return builder.PersistKeysToDbContext<BudgetTrackerDbContext>();

        // The library sets KeyManagementOptions.XmlRepository to its (internal) SSM repository; wrap it afterwards.
        builder.PersistKeysToAWSSystemsManager(ssmPath);
        builder.Services.AddOptions<KeyManagementOptions>()
            .PostConfigure<IServiceProvider>((options, services) =>
                options.XmlRepository = new MigratingXmlRepository(
                    options.XmlRepository ?? throw new InvalidOperationException("The SSM key repository was not configured."),
                    new EntityFrameworkCoreXmlRepository<BudgetTrackerDbContext>(services, services.GetRequiredService<ILoggerFactory>()),
                    services.GetRequiredService<ILogger<MigratingXmlRepository>>()));
        return builder;
    }
}
