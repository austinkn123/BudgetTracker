using System.Xml.Linq;
using Amazon.SimpleSystemsManagement.Model;
using BudgetTracker.Server.Utilities.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Logging;

namespace BudgetTracker.Tests.Utilities;

/// <summary>
/// Stage 1 of moving the Data Protection key ring from the database to SSM: SSM is the key ring, the database is a
/// read fallback that gets copied over, and new keys are mirrored back so a rollback still reads them.
/// </summary>
public class MigratingXmlRepositoryTests
{
    private readonly FakeRepository _ssm = new();
    private readonly FakeRepository _database = new();
    private readonly Moq.Mock<ILogger<MigratingXmlRepository>> _logger = TestLoggers.Enabled<MigratingXmlRepository>();

    private MigratingXmlRepository CreateRepository() => new(_ssm, _database, _logger.Object);

    private static XElement Key(Guid id, string value = "master-key") =>
        new("key", new XAttribute("id", id), new XAttribute("version", 1), new XElement("value", value));

    // ── Reading ─────────────────────────────────────────────────────────────

    [Fact]
    public void Should_CopyADatabaseKeyToSsmUnderItsKeyName_When_SsmDoesNotHaveIt()
    {
        var id = Guid.NewGuid();
        _database.Seed(Key(id), $"key-{id:D}");

        CreateRepository().GetAllElements();

        var copied = Assert.Single(_ssm.Stored);
        Assert.Equal($"key-{id:D}", copied.FriendlyName);
        Assert.True(XNode.DeepEquals(Key(id), copied.Element));
    }

    [Fact]
    public void Should_ReturnTheDatabaseKey_When_OnlyTheDatabaseHasIt()
    {
        var id = Guid.NewGuid();
        _database.Seed(Key(id), $"key-{id:D}");

        var elements = CreateRepository().GetAllElements();

        Assert.Equal(id.ToString(), Assert.Single(elements).Attribute("id")!.Value);
    }

    [Fact]
    public void Should_ReturnEachKeyOnce_When_BothStoresHoldIt()
    {
        // XmlKeyManager throws on two <key> elements with the same id, and the stores format the XML differently.
        var id = Guid.NewGuid();
        _ssm.Seed(XElement.Parse(Key(id).ToString()), $"key-{id:D}");
        _database.Seed(XElement.Parse(Key(id).ToString(SaveOptions.DisableFormatting)), $"key-{id:D}");

        var elements = CreateRepository().GetAllElements();

        Assert.Single(elements);
        Assert.Single(_ssm.Stored);
    }

    [Fact]
    public void Should_MatchKeysByIdNotByText_When_TheIdIsWrittenInADifferentCase()
    {
        var id = Guid.NewGuid();
        _ssm.Seed(new XElement("key", new XAttribute("id", id.ToString().ToUpperInvariant())), $"key-{id:D}");
        _database.Seed(Key(id), $"key-{id:D}");

        Assert.Single(CreateRepository().GetAllElements());
    }

    [Fact]
    public void Should_KeepSsmOnlyKeys_When_TheDatabaseDoesNotHaveThem()
    {
        var oldKey = Guid.NewGuid();
        var newKey = Guid.NewGuid();
        _database.Seed(Key(oldKey), $"key-{oldKey:D}");
        _ssm.Seed(Key(oldKey), $"key-{oldKey:D}");
        _ssm.Seed(Key(newKey), $"key-{newKey:D}");

        var ids = CreateRepository().GetAllElements().Select(e => Guid.Parse(e.Attribute("id")!.Value));

        Assert.Equal(new[] { oldKey, newKey }.Order(), ids.Order());
    }

    [Fact]
    public void Should_CopyARevocationOnce_When_ItIsReadAgain()
    {
        var revocation = new XElement("revocation", new XAttribute("version", 1),
            new XElement("revocationDate", "2026-11-01T00:00:00Z"), new XElement("key", new XAttribute("id", "*")));
        _database.Seed(revocation, "revocation-20261101T000000Z");
        var repository = CreateRepository();

        repository.GetAllElements();
        var elements = repository.GetAllElements();

        var copied = Assert.Single(_ssm.Stored);
        Assert.StartsWith("revocation-", copied.FriendlyName);
        Assert.Single(elements);
    }

    [Fact]
    public void Should_StillReturnTheDatabaseKey_When_CopyingItToSsmFails()
    {
        var id = Guid.NewGuid();
        _database.Seed(Key(id), $"key-{id:D}");
        _ssm.StoreFailure = new InvalidOperationException("AccessDenied");
        var logs = TestLoggers.Capture(_logger);

        var elements = CreateRepository().GetAllElements();

        Assert.Single(elements);
        Assert.Contains(logs, l => l.Level == LogLevel.Warning && l.Fields.Contains($"ElementName=key-{id:D}"));
        Assert.Contains(logs, l => l.Fields.Contains("DatabaseOnlyCount=1"));
    }

    [Fact]
    public void Should_CountTheKeyAsCopied_When_AnotherInstanceCopiedItFirst()
    {
        // Two Lambda instances can copy at once; SSM refuses the second PutParameter, and the library wraps it.
        var id = Guid.NewGuid();
        _database.Seed(Key(id), $"key-{id:D}");
        _ssm.StoreFailure = new AggregateException(new ParameterAlreadyExistsException("exists"));
        var logs = TestLoggers.Capture(_logger);

        CreateRepository().GetAllElements();

        Assert.DoesNotContain(logs, l => l.Level == LogLevel.Warning);
        Assert.Contains(logs, l => l.Fields.Contains("CopiedCount=1") && l.Fields.Contains("DatabaseOnlyCount=0"));
    }

    [Fact]
    public void Should_LogWhereTheKeysAre_When_TheKeyRingLoads()
    {
        var inBoth = Guid.NewGuid();
        var databaseOnly = Guid.NewGuid();
        _ssm.Seed(Key(inBoth), $"key-{inBoth:D}");
        _database.Seed(Key(inBoth), $"key-{inBoth:D}");
        _database.Seed(Key(databaseOnly), $"key-{databaseOnly:D}");
        var logs = TestLoggers.Capture(_logger);

        CreateRepository().GetAllElements();

        var loaded = Assert.Single(logs, l => l.EventId == 5001);
        Assert.Equal(LogLevel.Information, loaded.Level);
        Assert.Contains("SsmCount=1", loaded.Fields);
        Assert.Contains("DatabaseCount=2", loaded.Fields);
        Assert.Contains("CopiedCount=1", loaded.Fields);
        Assert.Contains("DatabaseOnlyCount=0", loaded.Fields);
    }

    [Fact]
    public void Should_Throw_When_SsmCannotBeRead()
    {
        // Loading from the database alone could make the key manager mint a key from a partial view of the ring.
        _ssm.ReadFailure = new InvalidOperationException("AccessDenied");

        Assert.Throws<InvalidOperationException>(() => CreateRepository().GetAllElements());
    }

    [Fact]
    public void Should_Throw_When_TheDatabaseCannotBeRead()
    {
        _database.ReadFailure = new InvalidOperationException("database down");

        Assert.Throws<InvalidOperationException>(() => CreateRepository().GetAllElements());
    }

    // ── Storing new keys ────────────────────────────────────────────────────

    [Fact]
    public void Should_StoreANewKeyInSsmAndMirrorItToTheDatabase()
    {
        var id = Guid.NewGuid();

        CreateRepository().StoreElement(Key(id), $"key-{id:D}");

        Assert.Equal($"key-{id:D}", Assert.Single(_ssm.Stored).FriendlyName);
        Assert.Equal($"key-{id:D}", Assert.Single(_database.Stored).FriendlyName);
    }

    [Fact]
    public void Should_KeepTheNewKeyInSsm_When_MirroringToTheDatabaseFails()
    {
        var id = Guid.NewGuid();
        _database.StoreFailure = new InvalidOperationException("database down");
        var logs = TestLoggers.Capture(_logger);

        CreateRepository().StoreElement(Key(id), $"key-{id:D}");

        Assert.Single(_ssm.Stored);
        Assert.Contains(logs, l => l.EventId == 5003 && l.Level == LogLevel.Warning);
    }

    [Fact]
    public void Should_ThrowAndSkipTheDatabase_When_SsmRefusesTheNewKey()
    {
        // A key that only the database holds would be lost when the fallback is removed, so it must not be created.
        var id = Guid.NewGuid();
        _ssm.StoreFailure = new InvalidOperationException("AccessDenied");

        Assert.Throws<InvalidOperationException>(() => CreateRepository().StoreElement(Key(id), $"key-{id:D}"));
        Assert.Empty(_database.Stored);
    }

    /// <summary>An in-memory key store that can be made to fail on read or write.</summary>
    private sealed class FakeRepository : IXmlRepository
    {
        public List<(XElement Element, string FriendlyName)> Stored { get; } = [];

        public Exception? ReadFailure { get; set; }

        public Exception? StoreFailure { get; set; }

        public void Seed(XElement element, string friendlyName) => Stored.Add((element, friendlyName));

        public IReadOnlyCollection<XElement> GetAllElements() =>
            ReadFailure is null ? Stored.Select(s => new XElement(s.Element)).ToList() : throw ReadFailure;

        public void StoreElement(XElement element, string friendlyName)
        {
            if (StoreFailure is not null)
                throw StoreFailure;
            Stored.Add((new XElement(element), friendlyName));
        }
    }
}
