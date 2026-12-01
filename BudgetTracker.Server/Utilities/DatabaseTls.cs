using Npgsql;

namespace BudgetTracker.Server.Utilities;

/// <summary>
/// Npgsql's <c>SSL Mode=Require</c> encrypts the connection but accepts any server certificate, so anyone on the path
/// to Neon could present their own and read the traffic. <c>VerifyFull</c> also checks the chain against the system
/// trust store and that the certificate names the host.
/// </summary>
public static class DatabaseTls
{
    /// <summary>
    /// Upgrades <c>SSL Mode=Require</c> to <c>VerifyFull</c> and returns any other string unchanged: local Postgres has
    /// no TLS, and the verifying modes are already right.
    /// </summary>
    /// <param name="connectionString">An Npgsql connection string, or null when none is configured.</param>
    /// <returns>The string to connect with.</returns>
    public static string? VerifyServerCertificate(string? connectionString)
    {
        if (string.IsNullOrEmpty(connectionString))
            return connectionString;

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.SslMode != SslMode.Require)
            return connectionString;

        builder.SslMode = SslMode.VerifyFull;
        return builder.ConnectionString;
    }
}
