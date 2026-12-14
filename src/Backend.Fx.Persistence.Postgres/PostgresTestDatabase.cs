using System;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using NodaTime;
using Npgsql;

namespace Backend.Fx.Persistence.Postgres;

[PublicAPI]
public abstract class PostgresTestDatabaseBuilder
{
    public virtual string DatabaseNamePrefix => "test";

    public virtual string HostName => "localhost";

    public virtual int Port => 5432;

    public abstract string Username { get; }

    public abstract string Password { get; }

    public abstract string PostgresPassword { get; }

    public PostgresTestDatabase Build()
    {
        return new PostgresTestDatabase(
            Username,
            Password,
            DatabaseNamePrefix,
            new NpgsqlConnectionStringBuilder
            {
                Host = HostName,
                Port = Port,
                Username = "postgres",
                Password = PostgresPassword,
                PersistSecurityInfo = true,
                IncludeErrorDetail = true,
            }
        );
    }
}

/// <summary>
/// Leases one of 100 database slots per prefix. Dispose the fixture to return its slot to the pool.
/// </summary>
[PublicAPI]
public class PostgresTestDatabase : IDisposable, IAsyncDisposable
{
    private const int SlotCount = 100;
    private static readonly TimeSpan SlotWaitTimeout = TimeSpan.FromSeconds(30);
    private readonly NpgsqlConnection _leaseConnection;

    public string TestDbName { get; }

    public NpgsqlDataSource DataSource { get; }

    public PostgresTestDatabase(
        string username,
        string password,
        string databaseNamePrefix,
        NpgsqlConnectionStringBuilder connectionStringBuilder
    )
    {
        new PostgresTcpSocketAvailabilityAwaiter(
            connectionStringBuilder.ConnectionString
        ).WaitForDatabase(Duration.FromSeconds(10));

        // All callers use the same maintenance database for locks. Closing this unpooled
        // connection ends the PostgreSQL session and releases its lock.
        var leaseOptions = new DbConnectionStringBuilder
        {
            ConnectionString = connectionStringBuilder.ConnectionString,
            ["Database"] = "postgres",
            ["Pooling"] = false,
        };
        leaseOptions.Remove("Multiplexing");
        _leaseConnection = new NpgsqlConnection(leaseOptions.ConnectionString);

        try
        {
            _leaseConnection.Open();
            TestDbName = LeaseDatabaseSlot(databaseNamePrefix);
            RecreateDatabase(TestDbName, username);

            connectionStringBuilder.Username = username;
            connectionStringBuilder.Password = password;
            connectionStringBuilder.Database = TestDbName;
            ConnectionStringBuilder = connectionStringBuilder;

            var builder = new NpgsqlDataSourceBuilder(ConnectionStringBuilder.ConnectionString);
            builder.UseNodaTime();
            DataSource = builder.Build();
        }
        catch
        {
            _leaseConnection.Dispose();
            throw;
        }
    }

    public NpgsqlConnectionStringBuilder ConnectionStringBuilder { get; }

    public void Dispose()
    {
        try
        {
            DataSource.Dispose();
            ClearConnectionStringPool();
        }
        finally
        {
            _leaseConnection.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await DataSource.DisposeAsync().ConfigureAwait(false);
            ClearConnectionStringPool();
        }
        finally
        {
            await _leaseConnection.DisposeAsync().ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }

    private void ClearConnectionStringPool()
    {
        // Migration tools may open their own pooled connections using the fixture's connection string.
        using var connection = new NpgsqlConnection(DataSource.ConnectionString);
        NpgsqlConnection.ClearPool(connection);
    }

    private string LeaseDatabaseSlot(string prefix)
    {
        using var command = _leaseConnection.CreateCommand();

        // Leave room for the slot suffix so PostgreSQL cannot truncate distinct slot names to one name.
        command.CommandText =
            "SELECT octet_length(@prefix) + 3 <= current_setting('max_identifier_length')::int";
        command.Parameters.AddWithValue("prefix", prefix);
        if (command.ExecuteScalar() is not true)
        {
            throw new ArgumentException(
                "The database name prefix is too long for a slot suffix.",
                nameof(prefix)
            );
        }

        command.Parameters.Clear();
        command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended(@slot, 0))";
        var slotKey = command.Parameters.AddWithValue("slot", string.Empty);

        var elapsed = Stopwatch.StartNew();
        do
        {
            for (int slot = 0; slot < SlotCount; slot++)
            {
                string databaseName = $"{prefix}_{slot:00}";
                slotKey.Value = $"Backend.Fx.Persistence.Postgres:{databaseName}";
                if (command.ExecuteScalar() is true)
                {
                    return databaseName;
                }
            }

            Thread.Sleep(TimeSpan.FromMilliseconds(100));
        } while (elapsed.Elapsed < SlotWaitTimeout);

        throw new TimeoutException(
            $"No PostgreSQL test database slot for prefix '{prefix}' became available within {SlotWaitTimeout.TotalSeconds} seconds."
        );
    }

    private void RecreateDatabase(string databaseName, string username)
    {
        using var identifiers = new NpgsqlCommandBuilder();
        string database = identifiers.QuoteIdentifier(databaseName);
        string role = identifiers.QuoteIdentifier(username);

        // A previous owner may have left connections in other pools. Terminate them
        // only after acquiring the exclusive lease for this slot.
        using var command = _leaseConnection.CreateCommand();
        command.Parameters.AddWithValue("database", databaseName);
        command.CommandText =
            "UPDATE pg_database SET datallowconn = false WHERE datname = @database";
        command.ExecuteNonQuery();
        command.CommandText =
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @database AND pid <> pg_backend_pid()";
        command.ExecuteNonQuery();

        command.Parameters.Clear();
        command.CommandText = $"DROP DATABASE IF EXISTS {database}";
        command.ExecuteNonQuery();
        command.CommandText = $"CREATE DATABASE {database}";
        command.ExecuteNonQuery();
        command.CommandText = $"GRANT ALL PRIVILEGES ON DATABASE {database} TO {role}";
        command.ExecuteNonQuery();
    }
}
