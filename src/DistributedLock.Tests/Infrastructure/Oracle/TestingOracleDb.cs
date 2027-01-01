using Medallion.Threading.Internal;
using Medallion.Threading.Internal.Data;
using Medallion.Threading.Oracle;
using Medallion.Threading.Tests.Data;
using NUnit.Framework;
using Oracle.ManagedDataAccess.Client;
using System.Data;
using System.Data.Common;

namespace Medallion.Threading.Tests.Oracle;

public sealed class TestingOracleDb : TestingPrimaryClientDb
{
    static TestingOracleDb()
    {
        // Cancellation by default uses out-of-band (TCP urgent) data, which can be dropped by container networking
        // and cause canceled commands to hang. Use in-band break instead.
        OracleConfiguration.DisableOOB = true;
    }

    internal static readonly string DefaultConnectionString = OracleCredentials.GetConnectionString(TestContext.CurrentContext.TestDirectory);

    private readonly OracleConnectionStringBuilder _connectionStringBuilder = new(DefaultConnectionString);

    public override DbConnectionStringBuilder ConnectionStringBuilder => this._connectionStringBuilder;
    internal override DatabaseConnection CreateDatabaseConnection() => new OracleDatabaseConnection(this.ConnectionString);

    public override string ApplicationName { get; set; } = string.Empty;

    public override string ConnectionString =>
        (this.ApplicationName.Length > 0 ? $"{OracleDatabaseConnection.ApplicationNameIndicatorPrefix}{this.ApplicationName};" : string.Empty)
            + this.ConnectionStringBuilder.ConnectionString;

    // see https://docs.oracle.com/database/121/ARPLS/d_appinf.htm#ARPLS65237
    public override int MaxApplicationNameLength => 64;

    public override TransactionSupport TransactionSupport => TransactionSupport.ImplicitParticipation;

    public override int CountActiveSessions(string applicationName)
    {
        Invariant.Require(applicationName.Length <= this.MaxApplicationNameLength);

        // Oracle's client seems to allow the connection pool to grow beyond what is strictly required;
        // Clear the pool to get an accurate count. See https://github.com/oracle/dotnet-db-samples/issues/425
        using (var clearConnection = this.CreateConnection())
        {
            this.ClearPool(clearConnection);
        }

        using var connection = new OracleConnection(DefaultConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM v$session WHERE client_info = :applicationName AND status != 'KILLED'";
        command.Parameters.Add("applicationName", applicationName);
        return (int)(decimal)command.ExecuteScalar()!;
    }

    public override DbConnection CreateConnection() => OracleDatabaseConnection.CreateConnection(this.As<TestingDb>().ConnectionString);

#if NET7_0_OR_GREATER
    public override DbDataSource CreateDataSource() =>
        this.ApplicationName.Length > 0 ? new ApplicationNameDataSource(this.ConnectionString) : base.CreateDataSource();

    /// <summary>
    /// Used when we have an application name, since Oracle's built-in <see cref="DbDataSource"/> won't understand
    /// <see cref="OracleDatabaseConnection.ApplicationNameIndicatorPrefix"/>
    /// </summary>
    private sealed class ApplicationNameDataSource(string connectionString) : DbDataSource
    {
        public override string ConnectionString => connectionString;

        protected override DbConnection CreateDbConnection() => OracleDatabaseConnection.CreateConnection(connectionString);
    }
#endif

    public override IsolationLevel GetIsolationLevel(DbConnection connection)
    {
        // After briefly trying the various approaches mentioned on https://stackoverflow.com/questions/10711204/how-to-check-isoloation-level
        // I could not get them to work. Given that the tests using this are checking something relatively minor and SQLServer specific, not
        // supporting this seems fine.
        throw new NotSupportedException();
    }

    public override void PrepareForHighContention(ref int maxConcurrentAcquires)
    {
        // Oracle XE has a default max session limit of 20. When concurrency approaches that, parellel
        // execution slows down greatly because often releases become queued behind competing aquires. When concurrency surpasses
        // that level we risk total deadlock where all active sessions are in use by acquires and as such no release can ever get
        // through. It's possible that we could configure a higher limit but I'm not sure that's necessary.
        maxConcurrentAcquires = Math.Min(maxConcurrentAcquires, 15);
    }

    public override async Task KillSessionsAsync(string applicationName, DateTimeOffset? idleSince = null)
    {
        using var connection = new OracleConnection(DefaultConnectionString);
        await connection.OpenAsync();

        using var getIdleSessionsCommand = connection.CreateCommand();
        var idleTimeSeconds = idleSince.HasValue ? (DateTimeOffset.Now - idleSince.Value).TotalSeconds : default(double?);
        getIdleSessionsCommand.CommandText = $@"
                SELECT sid, serial# 
                FROM v$session 
                WHERE client_info = :applicationName
                    {(idleTimeSeconds.HasValue ? $"AND last_call_et >= {idleTimeSeconds}" : string.Empty)}";
        getIdleSessionsCommand.Parameters.Add("applicationName", applicationName);
        using var reader = await getIdleSessionsCommand.ExecuteReaderAsync();
        var sessionsToKill = new List<(int Sid, int SerialNumber)>();
        while (await reader.ReadAsync())
        {
            sessionsToKill.Add((Sid: (int)reader.GetDecimal(0), SerialNumber: (int)reader.GetDecimal(1)));
        }

        foreach (var (sid, serialNumber) in sessionsToKill)
        {
            using var killCommand = connection.CreateCommand();
            // DISCONNECT ... IMMEDIATE is used instead of KILL SESSION so the test promptly terminates the
            // session running the monitoring query. Both forms are documented under ALTER SYSTEM:
            // https://docs.oracle.com/en/database/oracle/oracle-database/19/sqlrf/ALTER-SYSTEM.html
            killCommand.CommandText = $"ALTER SYSTEM DISCONNECT SESSION '{sid},{serialNumber}' IMMEDIATE";
            try
            {
                await killCommand.ExecuteNonQueryAsync();
            }
            catch (OracleException ex) when (ex.Number == 31)
            {
                // ORA-00031 means the session is already marked for termination, so the
                // cleanup has achieved its purpose.
            }
        }
    }
}
