using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Tests;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Rejoin.Tests;

// One container for the whole test run.
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container =
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

// A fresh, migrated database for each test class that uses it as a class fixture.
public sealed class DatabaseFixture(SqlServerFixture server) : IAsyncLifetime
{
    private readonly string _database = $"Test{Guid.NewGuid():N}";

    public RejoinDbContext CreateContext()
    {
        var connection = new SqlConnectionStringBuilder(server.ConnectionString) { InitialCatalog = _database };
        return new RejoinDbContext(
            new DbContextOptionsBuilder<RejoinDbContext>().UseSqlServer(connection.ConnectionString).Options);
    }

    public async ValueTask InitializeAsync()
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
