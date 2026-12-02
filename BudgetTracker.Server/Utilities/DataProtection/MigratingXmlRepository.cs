using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Amazon.SimpleSystemsManagement.Model;
using BudgetTracker.Server.Utilities.Observability;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace BudgetTracker.Server.Utilities.DataProtection;

/// <summary>
/// Stage 1 of moving the Data Protection key ring from the database to SSM Parameter Store (deploy/README.md, "Data
/// Protection keys"). SSM is the key ring. The database stays a read fallback, and every load copies any element SSM
/// lacks into it, so a token encrypted before the move still decrypts. New keys go to SSM first and are mirrored to
/// the database, so rolling back to a database-only build still reads them. Stage 2 drops this class for SSM alone.
/// </summary>
/// <remarks>
/// A failed read of either store throws rather than returning a partial ring: from a partial view the key manager
/// could mint a new default key, and tokens encrypted with the missing keys would look lost (and invite a relink).
/// </remarks>
public sealed class MigratingXmlRepository(IXmlRepository ssm, IXmlRepository database, ILogger<MigratingXmlRepository> logger)
    : IXmlRepository
{
    /// <inheritdoc />
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var inSsm = ssm.GetAllElements();
        var inDatabase = database.GetAllElements();

        // XmlKeyManager throws on two <key> elements with one id, so each element is returned once, SSM's copy first.
        var seen = inSsm.Select(NameOf).ToHashSet(StringComparer.Ordinal);
        var elements = inSsm.ToList();
        int copied = 0, databaseOnly = 0;
        foreach (var element in inDatabase)
        {
            var name = NameOf(element);
            if (!seen.Add(name))
                continue;

            elements.Add(element);
            if (TryCopyToSsm(element, name))
                copied++;
            else
                databaseOnly++;
        }

        logger.KeyRingLoaded(inSsm.Count, inDatabase.Count, copied, databaseOnly);
        return elements;
    }

    /// <inheritdoc />
    public void StoreElement(XElement element, string friendlyName)
    {
        // SSM first and unguarded: a key only the database holds would be lost when the fallback goes.
        ssm.StoreElement(element, friendlyName);
        try
        {
            database.StoreElement(element, friendlyName);
        }
        catch (Exception ex)
        {
            logger.KeyMirrorFailed(ex, friendlyName);
        }
    }

    private bool TryCopyToSsm(XElement element, string name)
    {
        try
        {
            ssm.StoreElement(element, name);
            return true;
        }
        catch (Exception ex) when (IsAlreadyStored(ex))
        {
            // Another Lambda instance copied it first; SSM refuses the second PutParameter.
            return true;
        }
        catch (Exception ex)
        {
            logger.KeyCopyFailed(ex, name);
            return false;
        }
    }

    private static bool IsAlreadyStored(Exception ex) =>
        ex is ParameterAlreadyExistsException || ex.InnerException is ParameterAlreadyExistsException;

    /// <summary>
    /// The element's identity, which is also its SSM parameter name. A key is <c>key-{id}</c>, the friendly name
    /// XmlKeyManager gives it. Anything else (a revocation) is named by a hash of its content, since its database
    /// friendly name isn't readable through <see cref="IXmlRepository"/>.
    /// </summary>
    internal static string NameOf(XElement element)
    {
        if (element.Name.LocalName == "key" && Guid.TryParse(element.Attribute("id")?.Value, out var keyId))
            return $"key-{keyId:D}";

        var content = Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting));
        return $"{element.Name.LocalName}-{Convert.ToHexStringLower(SHA256.HashData(content))[..16]}";
    }
}
