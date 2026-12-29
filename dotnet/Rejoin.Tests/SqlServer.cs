using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Tests;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Rejoin.Tests;

// One container for the whole test run.
public sealed class SqlServerFixture : IAsyncDisposable
{
    // Started by the first database test, so a run without them needs no Docker.
    private readonly Lazy<Task<MsSqlContainer>> _container = new(async () =>
    {
        var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await container.StartAsync();
        return container;
    });

    public async Task<string> StartAsync() => (await _container.Value).GetConnectionString();

    public async ValueTask DisposeAsync()
    {
        if (_container.IsValueCreated)
            await (await _container.Value).DisposeAsync();
    }
}

// A fresh, migrated database for each test class that uses it as a class fixture.
public sealed class DatabaseFixture(SqlServerFixture server) : IAsyncLifetime
{
    private readonly string _database = $"Test{Guid.NewGuid():N}";

    private string _server = "";

    public RejoinDbContext CreateContext()
    {
        var connection = new SqlConnectionStringBuilder(_server) { InitialCatalog = _database };
        return new RejoinDbContext(
            new DbContextOptionsBuilder<RejoinDbContext>().UseSqlServer(connection.ConnectionString).Options);
    }

    public async ValueTask InitializeAsync()
    {
        _server = await server.StartAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
