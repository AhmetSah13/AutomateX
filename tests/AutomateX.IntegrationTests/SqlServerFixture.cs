using AutomateX.IntegrationTests;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace AutomateX.IntegrationTests;

/// <summary>One disposable SQL Server for the whole run. Every test gets its own freshly migrated database.</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    // The same image as compose.yaml.
    private readonly MsSqlContainer _container =
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-CU9-GDR1-ubuntu-24.04").Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public string NewConnectionString() =>
        new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = $"test_{Guid.NewGuid():N}" }.ConnectionString;

    public async Task<TestDatabase<TContext>> CreateDatabaseAsync<TContext>(Func<DbContextOptions<TContext>, TContext> create)
        where TContext : DbContext
    {
        var database = new TestDatabase<TContext>(NewConnectionString(), create);
        await using var db = database.NewContext();
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        return database;
    }
}

/// <summary>Creates independent contexts, configured as in production, so tests read what was committed.</summary>
public sealed class TestDatabase<TContext>(string connectionString, Func<DbContextOptions<TContext>, TContext> create)
    where TContext : DbContext
{
    public string ConnectionString => connectionString;

    public TContext NewContext() => create(
        new DbContextOptionsBuilder<TContext>().UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure()).Options);
}
