using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Rejoin.Data;
using Rejoin.Inbound;

namespace Rejoin.Tests;

// A database per test, because a full copy touches every row.
[Trait("Category", "Database")]
public class FullCopyTests(SqlServerFixture server) : IAsyncLifetime
{
    private readonly DatabaseFixture _database = new(server);
    private readonly FakeSalesforce _salesforce = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _salesforce.Contacts.AddRange([Invented.Contact(1), Invented.Contact(2)]);
        _salesforce.Certifications.AddRange([Invented.Certification(1, member: 1), Invented.Certification(2, member: 2)]);
        return _database.InitializeAsync();
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task The_first_copy_inserts_everything()
    {
        Assert.Equal((2, 2), await Copy());

        var (members, certifications) = await Read();
        Assert.Equal(["Example1", "Example2"], members.Select(m => m.LastName));
        Assert.Equal("Norway", members[0].Country);
        Assert.Equal("Active", certifications[0].Status);
        Assert.Equal(12.5m, certifications[0].CreditHours);
        Assert.Equal(new DateOnly(2027, 3, 4), certifications[0].ExpiresOn);
        Assert.Equal(members[0].SalesforceId, certifications[0].MemberId);
        Assert.Equal(Invented.Modified, certifications[0].SalesforceModifiedAt);
    }

    [Fact]
    public async Task A_second_copy_keeps_the_sql_owned_fields()
    {
        await Copy();
        await using (var db = _database.CreateContext())
        {
            await db.Certifications.ExecuteUpdateAsync(set => set
                .SetProperty(c => c.Status, "Suspended")
                .SetProperty(c => c.CreditHours, 3m)
                .SetProperty(c => c.ExpiresOn, (DateOnly?)null), Cancel);
        }
        _salesforce.Certifications[0] = _salesforce.Certifications[0] with
        {
            Certificate_Type__c = "Silver",
            Issued_On__c = new DateOnly(2025, 5, 6),
            Status__c = "Expired",
        };

        await Copy();

        var certification = (await Read()).Certifications[0];
        Assert.Equal("Silver", certification.CertificateType);
        Assert.Equal(new DateOnly(2025, 5, 6), certification.IssuedOn);
        Assert.Equal("Suspended", certification.Status);
        Assert.Equal(3m, certification.CreditHours);
        Assert.Null(certification.ExpiresOn);
    }

    [Fact]
    public async Task A_field_cleared_in_salesforce_becomes_null()
    {
        await Copy();
        _salesforce.Contacts[0] = _salesforce.Contacts[0] with { Email = null };

        await Copy();

        Assert.Null((await Read()).Members[0].Email);
    }

    [Fact]
    public async Task A_record_that_is_gone_is_marked_deleted_and_comes_back_live()
    {
        await Copy();
        var contact = _salesforce.Contacts[1];
        var certification = _salesforce.Certifications[1];
        _salesforce.Contacts.Remove(contact);
        _salesforce.Certifications.Remove(certification);

        await Copy();

        var (members, certifications) = await Read();
        Assert.Equal([false, true], members.Select(m => m.IsDeleted));
        Assert.Equal([false, true], certifications.Select(c => c.IsDeleted));
        Assert.Equal(Invented.Modified, members[1].SalesforceModifiedAt);
        Assert.Equal(Invented.Modified, certifications[1].SalesforceModifiedAt);

        _salesforce.Contacts.Add(contact);
        _salesforce.Certifications.Add(certification);
        await Copy();

        (members, certifications) = await Read();
        Assert.All(members, m => Assert.False(m.IsDeleted));
        Assert.All(certifications, c => Assert.False(c.IsDeleted));
    }

    [Fact]
    public async Task A_copy_that_fails_on_a_later_page_changes_nothing()
    {
        await Copy();
        _salesforce.Contacts[0] = _salesforce.Contacts[0] with { Email = "new@example.com" };
        _salesforce.PageSize = 1;
        _salesforce.FailSecondPage = true;

        var failure = await Record.ExceptionAsync(Copy);

        // The data is checked first, so a failure here shows the damage.
        var (members, certifications) = await Read();
        Assert.All(members, m => Assert.False(m.IsDeleted));
        Assert.All(certifications, c => Assert.False(c.IsDeleted));
        Assert.Equal("pat1@example.com", members[0].Email);
        Assert.IsType<HttpRequestException>(failure);
    }

    [Fact]
    public async Task A_certification_without_its_member_is_left_out()
    {
        _salesforce.Certifications.Add(Invented.Certification(3, member: 9));

        Assert.Equal((2, 2), await Copy());
        Assert.Equal(["CERT-00001", "CERT-00002"], (await Read()).Certifications.Select(c => c.Name));
    }

    [Fact]
    public async Task A_member_deleted_during_a_copy_is_settled_by_the_events()
    {
        _salesforce.Certifications.Add(Invented.Certification(3, member: 1));
        await Copy();
        // The certifications were read before member 1 was deleted, the contacts after it.
        _salesforce.Contacts.RemoveAt(0);

        await Copy();

        // Certification 1 was moved to member 2, certification 3 was deleted. Member__c is field 11.
        await Apply(TestEvents.Decoded(
            TestEvents.Certification, "UPDATE", Invented.Certification(1, 1).Id,
            new() { ["Member__c"] = Invented.Contact(2).Id }, changed: ["0x800"]), 1);
        await Apply(TestEvents.Decoded(TestEvents.Certification, "DELETE", Invented.Certification(3, 1).Id), 2);

        var certifications = (await Read()).Certifications;
        Assert.Equal([false, false, true], certifications.Select(c => c.IsDeleted));
        Assert.Equal(Invented.Contact(2).Id, certifications[0].MemberId);
    }

    [Fact]
    public async Task A_copy_overwrites_a_row_with_a_later_time()
    {
        await Copy();
        await using (var db = _database.CreateContext())
        {
            await db.Members.ExecuteUpdateAsync(set => set
                .SetProperty(m => m.Email, "later@example.com")
                .SetProperty(m => m.SalesforceModifiedAt, Invented.Modified.AddDays(1)), Cancel);
        }

        await Copy();

        var member = (await Read()).Members[0];
        Assert.Equal("pat1@example.com", member.Email);
        Assert.Equal(Invented.Modified, member.SalesforceModifiedAt);
    }

    private async Task<(int, int)> Copy()
    {
        await using var db = _database.CreateContext();
        return await FullCopy.RunAsync(_salesforce.CreateClient(), db, Cancel);
    }

    private async Task Apply(ChangeEvent change, byte replayId)
    {
        await using var db = _database.CreateContext();
        await new ChangeApplier(_salesforce.CreateClient(), db, NullLogger.Instance, Cancel)
            .ApplyAsync(change, [replayId]);
    }

    private async Task<(List<Member> Members, List<Certification> Certifications)> Read()
    {
        await using var db = _database.CreateContext();
        return (
            await db.Members.OrderBy(m => m.SalesforceId).ToListAsync(Cancel),
            await db.Certifications.OrderBy(c => c.SalesforceId).ToListAsync(Cancel));
    }
}
