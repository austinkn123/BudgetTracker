namespace BudgetTracker.Server.Utilities.Observability;

/// <summary>Source-generated log messages for the Data Protection key ring. Event IDs 5000–5999.</summary>
public static partial class DataProtectionLog
{
    /// <summary>
    /// The key ring loaded during the move from the database to SSM. <c>DatabaseOnlyCount</c> 0 means SSM holds every
    /// key the database does, which is what removing the database fallback needs (deploy/README.md).
    /// </summary>
    [LoggerMessage(EventId = 5001, Level = LogLevel.Information, Message = "Data Protection key ring loaded: {SsmCount} elements in SSM, {DatabaseCount} in the database, {CopiedCount} copied to SSM, {DatabaseOnlyCount} still only in the database.")]
    public static partial void KeyRingLoaded(this ILogger logger, int ssmCount, int databaseCount, int copiedCount, int databaseOnlyCount);

    /// <summary>A database key could not be copied to SSM; it stays readable from the database and is retried on the next load.</summary>
    [LoggerMessage(EventId = 5002, Level = LogLevel.Warning, Message = "Copying Data Protection element {ElementName} from the database to SSM failed; it is still read from the database.")]
    public static partial void KeyCopyFailed(this ILogger logger, Exception exception, string elementName);

    /// <summary>A new key is in SSM but not the database, so a rollback to a database-only build could not decrypt with it.</summary>
    [LoggerMessage(EventId = 5003, Level = LogLevel.Warning, Message = "Mirroring new Data Protection element {ElementName} to the database failed; it is stored in SSM only.")]
    public static partial void KeyMirrorFailed(this ILogger logger, Exception exception, string elementName);
}
