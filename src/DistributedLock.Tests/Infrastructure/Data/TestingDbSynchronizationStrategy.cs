using System.Data.Common;

namespace Medallion.Threading.Tests.Data;

/// <summary>
/// Determines how an ADO.NET-based synchronization primitive should function
/// </summary>
public abstract class TestingDbSynchronizationStrategy : TestingSynchronizationStrategy
{
    protected TestingDbSynchronizationStrategy(TestingDb db)
    {
        this.Db = db;
    }

    public TestingDb Db { get; }

    public abstract TestingDbConnectionOptions GetConnectionOptions();

    public override void PrepareForHighContention(ref int maxConcurrentAcquires) =>
        this.Db.PrepareForHighContention(ref maxConcurrentAcquires);
}

public abstract class TestingDbSynchronizationStrategy<TDb> : TestingDbSynchronizationStrategy
    where TDb : TestingDb, new()
{
    protected TestingDbSynchronizationStrategy() : base(new TDb()) { }

    public new TDb Db => (TDb)base.Db;

    /// <summary>
    /// Clears the connection pool for the current <see cref="TestingDb.ConnectionString"/>. Should only be called when
    /// <see cref="TestingDb.SetUniqueApplicationName(string)"/> has been used so that other tests aren't affected.
    /// </summary>
    public virtual void ClearPool()
    {
        using var connection = this.Db.CreateConnection();
        this.Db.ClearPool(connection);
    }

    public override void Dispose()
    {
        // if we have a uniquely-named connection, clear it's pool to avoid "leaking" connections into pools we'll never
        // use again
        if (!Equals(this.Db.ApplicationName, new TDb().ApplicationName))
        {
            this.ClearPool();
        }

        base.Dispose();
    }
}

public abstract class TestingConnectionStringSynchronizationStrategy<TDb> : TestingDbSynchronizationStrategy<TDb>
    // since we're just going to be generating from connection strings, we only care about
    // the primary ADO client for the database
    where TDb : TestingPrimaryClientDb, new()
{
    protected abstract bool? UseMultiplexingNotTransaction { get; }
    public TimeSpan? KeepaliveCadence { get; set; }

#if NET7_0_OR_GREATER
    /// <summary>
    /// If non-null, locks will be created using the <see cref="DbDataSource"/> rather than the connection string
    /// </summary>
    protected virtual DbDataSource? GetDataSource() => null;
#endif

    public sealed override TestingDbConnectionOptions GetConnectionOptions() =>
        new()
        { 
            ConnectionString = this.Db.ConnectionString, 
            ConnectionStringUseMultiplexing = this.UseMultiplexingNotTransaction == true,
            ConnectionStringUseTransaction = this.UseMultiplexingNotTransaction == false,
            ConnectionStringKeepaliveCadence = this.KeepaliveCadence,
#if NET7_0_OR_GREATER
            DataSource = this.GetDataSource(),
#endif
        };

    public sealed override IDisposable? PrepareForHandleLost() => 
        new HandleLostScope(this.Db.SetUniqueApplicationName(nameof(this.PrepareForHandleLost)), this.Db);

    private class HandleLostScope : IDisposable
    {
        private string? _applicationName;
        private readonly TDb _db;

        public HandleLostScope(string applicationName, TDb testingDb)
        {
            this._applicationName = applicationName;
            this._db = testingDb;
        }

        public void Dispose()
        {
            var applicationName = Interlocked.Exchange(ref this._applicationName, null);
            if (applicationName != null)
            {
                this._db.KillSessionsAsync(applicationName).Wait();
            }
        }
    }
}

public abstract class TestingConnectionMultiplexingSynchronizationStrategy<TDb> : TestingConnectionStringSynchronizationStrategy<TDb>
    where TDb : TestingPrimaryClientDb, new()
{
    protected sealed override bool? UseMultiplexingNotTransaction => true;
}

public sealed class TestingConnectionStringMultiplexingSynchronizationStrategy<TDb> : TestingConnectionMultiplexingSynchronizationStrategy<TDb>
    where TDb : TestingPrimaryClientDb, new()
{
}

/// <summary>
/// Like <see cref="TestingConnectionStringMultiplexingSynchronizationStrategy{TDb}"/>, but connects via DbDataSource. On .NET Framework, 
/// where DbDataSource is not available, this falls back to using the connection string.
/// </summary>
public sealed class TestingDataSourceMultiplexingSynchronizationStrategy<TDb> : TestingConnectionMultiplexingSynchronizationStrategy<TDb>
    where TDb : TestingPrimaryClientDb, new()
{
#if NET7_0_OR_GREATER
    /// <summary>
    /// Multiplexing pools are keyed by <see cref="DbDataSource"/> reference, so we must share instances in order for 
    /// locks with the same connection string to be able to share connections
    /// </summary>
    private DbDataSource? _dataSource;

    protected override DbDataSource GetDataSource()
    {
        var connectionString = this.Db.ConnectionString;
        if (this._dataSource?.ConnectionString != connectionString)
        {
            this.ClearDataSource();
            this._dataSource = this.Db.CreateDataSource();
        }

        return this._dataSource;
    }

    public override void ClearPool()
    {
        // a data source can have its own pool which isn't reachable via the provider's ClearPool() method; disposing clears it
        this.ClearDataSource();
        base.ClearPool();
    }

    public override void Dispose()
    {
        this.ClearDataSource();
        base.Dispose();
    }

    private void ClearDataSource()
    {
        this._dataSource?.Dispose();
        this._dataSource = null;
    }
#endif
}

public sealed class TestingOwnedConnectionSynchronizationStrategy<TDb> : TestingConnectionStringSynchronizationStrategy<TDb>
    where TDb : TestingPrimaryClientDb, new()
{
    protected override bool? UseMultiplexingNotTransaction => null;
}

public sealed class TestingOwnedTransactionSynchronizationStrategy<TDb> : TestingConnectionStringSynchronizationStrategy<TDb>
    where TDb : TestingPrimaryClientDb, new()
{
    protected override bool? UseMultiplexingNotTransaction => false;
}

public abstract class TestingExternalConnectionOrTransactionSynchronizationStrategy<TDb> : TestingDbSynchronizationStrategy<TDb>
    where TDb : TestingDb, new()
{
    /// <summary>
    /// Starts a new "ambient" connection or transaction that future locks will be created with
    /// </summary>
    public abstract void StartAmbient();

    protected abstract void EndAmbient();

    /// <summary>
    /// If <see cref="StartAmbient"/> has been called, returns the current ambient connection
    /// </summary>
    public abstract DbConnection? AmbientConnection { get; }

    public sealed override IDisposable? PrepareForHandleLost()
    {
        this.StartAmbient();
        return this.AmbientConnection;
    }

    public sealed override void PrepareForHandleAbandonment() => this.StartAmbient();

    public sealed override void PerformAdditionalCleanupForHandleAbandonment()
    {
        this.AmbientConnection!.Dispose();
        using var connection = this.Db.CreateConnection();
        this.Db.ClearPool(connection);
        this.EndAmbient();
    }
}

public sealed class TestingExternalConnectionSynchronizationStrategy<TDb> : TestingExternalConnectionOrTransactionSynchronizationStrategy<TDb>
    where TDb : TestingDb, new()
{
    private readonly DisposableCollection _disposables = new();
    private DbConnection? _ambientConnection;

    public override DbConnection? AmbientConnection => this._ambientConnection;

    public override void StartAmbient()
    {
        // clear first so GetConnectionOptions will make a new connection
        this._ambientConnection = null;

        this._ambientConnection = this.GetConnectionOptions().Connection;
    }

    protected override void EndAmbient() => this._ambientConnection = null;

    public override TestingDbConnectionOptions GetConnectionOptions()
    {
        DbConnection connection;
        if (this.AmbientConnection != null)
        {
            connection = this.AmbientConnection;
        }
        else
        {
            connection = this.Db.CreateConnection();
            this._disposables.Add(connection);
            connection.Open();
        }
        return new TestingDbConnectionOptions { Connection = connection };
    }

    public override void Dispose()
    {
        this._disposables.Dispose();
        base.Dispose();
    }
}

public sealed class TestingExternalTransactionSynchronizationStrategy<TDb> : TestingExternalConnectionOrTransactionSynchronizationStrategy<TDb>
    where TDb : TestingDb, new()
{
    private readonly DisposableCollection _disposables = new();

    public DbTransaction? AmbientTransaction { get; private set; }
    public override DbConnection? AmbientConnection => this.AmbientTransaction?.Connection;

    public override void StartAmbient()
    {
        // clear first so GetConnectionOptions will make a new transaction
        this.AmbientTransaction = null;

        this.AmbientTransaction = this.GetConnectionOptions().Transaction;
    }

    protected override void EndAmbient() => this.AmbientTransaction = null;

    public override TestingDbConnectionOptions GetConnectionOptions()
    {
        DbTransaction transaction;
        if (this.AmbientTransaction != null)
        {
            transaction = this.AmbientTransaction;
        }
        else
        {
            var connection = this.Db.CreateConnection();
            this._disposables.Add(connection);
            connection.Open();
            transaction = connection.BeginTransaction();
            this._disposables.Add(transaction);
        }

        return new TestingDbConnectionOptions { Transaction = transaction };
    }

    public override void Dispose()
    {
        this._disposables.Dispose();
        base.Dispose();
    }
}
