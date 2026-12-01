using BudgetTracker.Server.Utilities;
using Npgsql;

namespace BudgetTracker.Tests.Utilities;

public class DatabaseTlsTests
{
    private const string Neon = "Host=ep-example.us-east-2.aws.neon.tech;Database=bt;Username=app;Password=secret";

    private static SslMode ModeOf(string? connectionString) => new NpgsqlConnectionStringBuilder(connectionString).SslMode;

    [Fact]
    public void Should_VerifyTheCertificate_When_TheStringOnlyRequiresTls()
    {
        // Npgsql's Require encrypts but trusts any certificate, so a man in the middle could read the traffic.
        var hardened = DatabaseTls.VerifyServerCertificate(Neon + ";SSL Mode=Require");

        Assert.Equal(SslMode.VerifyFull, ModeOf(hardened));
    }

    [Fact]
    public void Should_KeepEveryOtherSetting_When_ItUpgradesTheMode()
    {
        var hardened = new NpgsqlConnectionStringBuilder(DatabaseTls.VerifyServerCertificate(Neon + ";SSL Mode=Require"));

        Assert.Equal(
            ("ep-example.us-east-2.aws.neon.tech", "bt", "app", "secret"),
            (hardened.Host, hardened.Database, hardened.Username, hardened.Password));
    }

    [Theory]
    [InlineData(";SSL Mode=VerifyFull", SslMode.VerifyFull)]
    [InlineData(";SSL Mode=VerifyCA", SslMode.VerifyCA)]
    [InlineData(";SSL Mode=Disable", SslMode.Disable)]
    [InlineData("", SslMode.Prefer)]
    public void Should_LeaveTheModeAlone_When_ItIsNotPlainRequire(string sslSetting, SslMode expected)
    {
        // Local Postgres has no TLS (Disable/Prefer), and a verifying mode is already right.
        Assert.Equal(expected, ModeOf(DatabaseTls.VerifyServerCertificate(Neon + sslSetting)));
    }

    [Fact]
    public void Should_ReturnTheSameString_When_NothingChanges()
    {
        const string local = "Host=localhost;Database=budgettracker;Username=postgres;Password=postgres";

        Assert.Same(local, DatabaseTls.VerifyServerCertificate(local));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Should_PassMissingStringsThrough(string? connectionString) =>
        Assert.Equal(connectionString, DatabaseTls.VerifyServerCertificate(connectionString));
}
