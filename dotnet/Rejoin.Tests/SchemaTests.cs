using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Rejoin.Data;

namespace Rejoin.Tests;

[Trait("Category", "Database")]
public class SchemaTests(DatabaseFixture database) : IClassFixture<DatabaseFixture>
{
    [Fact]
    public void Running_the_scripts_again_does_nothing() =>
        Assert.Equal(0, DatabaseUpgrade.Run(database.ConnectionString, NullLogger.Instance));

    // Fails when a script changes a table and nobody runs scripts/scaffold.
    [Fact]
    public async Task The_model_matches_the_database_made_by_the_scripts()
    {
        await using var db = database.CreateContext();

        var model = db.Model.GetRelationalModel().Tables.SelectMany(table => table.Columns.Select(column =>
            $"{table.Name}.{column.Name} {column.StoreType} {(column.IsNullable ? "null" : "not null")}"));
        // The type is written the way EF writes it. SchemaVersions is DbUp's own table.
        var columns = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(t.name, '.', c.name, ' ', ty.name,
                CASE
                    WHEN ty.name IN ('char', 'varchar', 'binary', 'varbinary')
                        THEN CONCAT('(', IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(10))), ')')
                    WHEN ty.name IN ('nchar', 'nvarchar')
                        THEN CONCAT('(', IIF(c.max_length = -1, 'max', CAST(c.max_length / 2 AS varchar(10))), ')')
                    WHEN ty.name = 'decimal' THEN CONCAT('(', c.precision, ',', c.scale, ')')
                    WHEN ty.name = 'datetime2' THEN CONCAT('(', c.scale, ')')
                END,
                IIF(c.is_nullable = 1, ' null', ' not null')) AS Value
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE t.name <> 'SchemaVersions'
            """).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(columns.Order(), model.Order());
    }

    [Fact]
    public async Task An_event_is_logged_once_per_record()
    {
        await Save("001000000000001AAA");
        await Save("001000000000002AAA");

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Save("001000000000001AAA"));
        // 2601: duplicate key in a unique index.
        Assert.Equal(2601, Assert.IsType<SqlException>(error.InnerException).Number);
    }

    [Fact]
    public async Task A_saved_time_is_read_back_as_utc()
    {
        var saved = new DateTime(2026, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc);
        await using (var db = database.CreateContext())
        {
            // A local time must be stored as the same instant in UTC.
            db.Members.Add(new Member
            {
                SalesforceId = "003000000000001AAA",
                LastName = "Example",
                SalesforceModifiedAt = saved.ToLocalTime(),
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var read = database.CreateContext();
        var time = (await read.Members.SingleAsync(TestContext.Current.CancellationToken)).SalesforceModifiedAt;

        Assert.Equal(saved, time);
        Assert.Equal(DateTimeKind.Utc, time.Kind);
    }

    private async Task Save(string recordId)
    {
        await using var db = database.CreateContext();
        db.ChangeLogs.Add(new ChangeLog
        {
            ReplayId = [1, 2, 3],
            RecordId = recordId,
            Entity = "Contact",
            ChangeType = "UPDATE",
            ChangedFields = "Email",
            CommittedAt = DateTime.UtcNow,
            AppliedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
