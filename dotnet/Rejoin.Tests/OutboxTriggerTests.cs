using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Rejoin.Data;
using Rejoin.Inbound;

namespace Rejoin.Tests;

// A database per test. It starts with one member and 50 certifications from a full copy.
[Trait("Category", "Database")]
public class OutboxTriggerTests(SqlServerFixture server) : IAsyncLifetime
{
    private readonly DatabaseFixture _database = new(server);
    private readonly FakeSalesforce _salesforce = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _salesforce.Contacts.Add(Invented.Contact(1));
        _salesforce.Certifications.AddRange(Enumerable.Range(1, 50).Select(n => Invented.Certification(n, member: 1)));
        await _database.InitializeAsync();
        await using var db = _database.CreateContext();
        await FullCopy.RunAsync(_salesforce.CreateClient(), db, Cancel);
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task One_update_of_many_rows_adds_one_waiting_row_for_each()
    {
        await Update("UPDATE Certifications SET Status = N'Expired'");

        var rows = await Rows();
        Assert.Equal(50, rows.Select(o => o.CertificationId).Distinct().Count());
        Assert.Equal(50, rows.Count);
        Assert.All(rows, o => Assert.Equal(("Pending", 0), (o.State, o.Attempts)));
    }

    [Theory]
    [InlineData("Status = Status, CreditHours = CreditHours, ExpiresOn = ExpiresOn")]
    [InlineData("Status = N'Active'")]
    [InlineData("Name = N'CERT-X', CertificateType = N'Silver', IssuedOn = '2001-01-01', IsDeleted = 1")]
    public async Task No_row_without_a_real_change_of_a_sql_owned_field(string set)
    {
        await Update($"UPDATE Certifications SET {set}");

        Assert.Empty(await Rows());
    }

    [Theory]
    [InlineData("Status", "N'Revoked'")]
    [InlineData("CreditHours", "3.5")]
    [InlineData("ExpiresOn", "'2031-01-01'")]
    public async Task Clearing_and_filling_a_field_each_add_a_row(string field, string value)
    {
        const string one = "WHERE Name = N'CERT-00001'";
        await Update($"UPDATE Certifications SET {field} = NULL {one}");
        Assert.Single(await Rows());

        // NULL to NULL is no change.
        await Update($"UPDATE Certifications SET {field} = NULL {one}");
        Assert.Single(await Rows());

        await Update($"UPDATE Certifications SET {field} = {value} {one}");
        Assert.Equal(2, (await Rows()).Count);
    }

    [Fact]
    public async Task A_change_of_letter_case_only_adds_a_row()
    {
        await Update("UPDATE Certifications SET Status = N'active' WHERE Name = N'CERT-00001'");

        Assert.Single(await Rows());
    }

    // Also proves that EF can still update the table that has the trigger. Without this there would be a loop.
    [Fact]
    public async Task An_inbound_event_and_a_full_copy_add_no_row()
    {
        await using (var db = _database.CreateContext())
        {
            // Certificate_Type__c is field 7, Credit_Hours__c 8, Status__c 12.
            var change = TestEvents.Decoded(
                TestEvents.Certification, "UPDATE", Invented.Certification(1, 1).Id,
                new() { ["Certificate_Type__c"] = "Silver", ["Status__c"] = "Expired", ["Credit_Hours__c"] = 99.0 },
                changed: ["0x1180"]);
            await new ChangeApplier(_salesforce.CreateClient(), db, NullLogger.Instance, Cancel)
                .ApplyAsync(change, [1]);
        }
        // Salesforce has other SQL-owned values than SQL Server, and a change the copy must write.
        for (var i = 0; i < 2; i++)
        {
            _salesforce.Certifications[i] = _salesforce.Certifications[i] with
            {
                Certificate_Type__c = "Silver",
                Status__c = "Expired",
            };
        }
        await using (var db = _database.CreateContext())
        {
            await FullCopy.RunAsync(_salesforce.CreateClient(), db, Cancel);
        }

        await using var read = _database.CreateContext();
        Assert.Equal(2, await read.Certifications.CountAsync(c => c.CertificateType == "Silver", Cancel));
        Assert.Empty(await Rows());
    }

    private async Task Update(string sql)
    {
        await using var db = _database.CreateContext();
        // Plain SQL, as a person would write it. The text comes from the test itself.
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql, Cancel);
#pragma warning restore EF1002
    }

    private async Task<List<Outbox>> Rows()
    {
        await using var db = _database.CreateContext();
        return await db.Outboxes.ToListAsync(Cancel);
    }
}
