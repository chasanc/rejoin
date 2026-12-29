using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Rejoin.Data;

namespace Rejoin.Tests;

[Trait("Category", "Database")]
public class SchemaTests(DatabaseFixture database) : IClassFixture<DatabaseFixture>
{
    [Fact]
    public async Task Migrations_apply_to_an_empty_database()
    {
        await using var db = database.CreateContext();

        Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Model_has_no_changes_without_a_migration()
    {
        await using var db = database.CreateContext();

        Assert.False(db.Database.HasPendingModelChanges());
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
        db.ChangeLog.Add(new ChangeLogEntry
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
