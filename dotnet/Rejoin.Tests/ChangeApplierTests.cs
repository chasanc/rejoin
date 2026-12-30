using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Rejoin.Data;
using Rejoin.Inbound;

namespace Rejoin.Tests;

// A database per test. It starts with one member and one certification from a full copy.
[Trait("Category", "Database")]
public class ChangeApplierTests(SqlServerFixture server) : IAsyncLifetime
{
    private readonly DatabaseFixture _database = new(server);
    private readonly FakeSalesforce _salesforce = new();

    private static readonly string MemberId = Invented.Contact(1).Id;
    private static readonly string CertificationId = Invented.Certification(1, 1).Id;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _salesforce.Contacts.Add(Invented.Contact(1));
        _salesforce.Certifications.Add(Invented.Certification(1, member: 1));
        await _database.InitializeAsync();
        await using var db = _database.CreateContext();
        await FullCopy.RunAsync(_salesforce.CreateClient(), db, Cancel);
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task The_same_event_twice_changes_data_once()
    {
        var change = Email("new@example.com");
        await Apply(change, 1);
        await using (var db = _database.CreateContext())
        {
            // The row keeps the event's time, so only the change log can stop the second round.
            await db.Members.ExecuteUpdateAsync(set => set.SetProperty(m => m.Email, "marker@example.com"), Cancel);
        }

        await Apply(change, 1);

        Assert.Equal("marker@example.com", (await Member()).Email);
        Assert.Single(await Log());
    }

    [Fact]
    public async Task An_older_event_after_a_newer_one_changes_no_data()
    {
        await Apply(Email("newer@example.com", TestEvents.Committed.AddHours(1)), 1);

        await Apply(Email("older@example.com", TestEvents.Committed), 2);

        var member = await Member();
        Assert.Equal("newer@example.com", member.Email);
        Assert.Equal(TestEvents.Committed.AddHours(1), member.SalesforceModifiedAt);
        Assert.Equal(2, (await Log()).Count);
        Assert.Equal([2], await ReplayId());
    }

    [Theory]
    [InlineData("UPDATE")]
    [InlineData("DELETE")]
    public async Task An_older_certification_event_changes_no_data(string olderType)
    {
        // Certificate_Type__c is field 7.
        ChangeEvent Change(string type, string certificateType, DateTime at) => TestEvents.Decoded(
            TestEvents.Certification, type, CertificationId,
            new() { ["Certificate_Type__c"] = certificateType }, changed: ["0x80"], at: at);

        await Apply(Change("UPDATE", "Newer", TestEvents.Committed.AddHours(1)), 1);

        await Apply(Change(olderType, "Older", TestEvents.Committed), 2);

        var certification = await Certification();
        Assert.Equal("Newer", certification.CertificateType);
        Assert.False(certification.IsDeleted);
        Assert.Equal(TestEvents.Committed.AddHours(1), certification.SalesforceModifiedAt);
        Assert.Equal(2, (await Log()).Count);
        Assert.Equal([2], await ReplayId());
    }

    [Fact]
    public async Task An_update_changes_only_the_named_fields()
    {
        await Apply(TestEvents.Decoded(
            TestEvents.Contact, "UPDATE", MemberId, new() { ["Name.FirstName"] = "Sam" },
            changed: ["0x02000000", "2-0x2"]), 1);

        var member = await Member();
        Assert.Equal("Sam", member.FirstName);
        Assert.Equal("Example1", member.LastName);
        Assert.Equal("pat1@example.com", member.Email);
        Assert.Equal("Norway", member.Country);
        Assert.Equal(TestEvents.Committed, member.SalesforceModifiedAt);

        var entry = Assert.Single(await Log());
        Assert.Equal(("Contact", "UPDATE", "Name.FirstName"), (entry.Entity, entry.ChangeType, entry.ChangedFields));
    }

    [Theory]
    [InlineData("0x1000", "4-0x10")]
    // The whole address was cleared.
    [InlineData("0x1000", "0x10")]
    public async Task A_cleared_field_becomes_null(string email, string country)
    {
        await Apply(TestEvents.Decoded(TestEvents.Contact, "UPDATE", MemberId, nulled: [email, country]), 1);

        var member = await Member();
        Assert.Null(member.Email);
        Assert.Null(member.Country);
        Assert.Equal("Pat", member.FirstName);
    }

    [Fact]
    public async Task A_create_for_a_row_we_have_sets_every_field()
    {
        await Apply(TestEvents.Decoded(
            TestEvents.Contact, "CREATE", MemberId, new() { ["Name.LastName"] = "Created" }), 1);

        var member = await Member();
        Assert.Equal("Created", member.LastName);
        Assert.Null(member.FirstName);
        Assert.Null(member.Email);
        Assert.Null(member.Country);
        Assert.Empty(_salesforce.RecordsFetched);
    }

    [Fact]
    public async Task An_update_never_writes_the_sql_owned_fields()
    {
        // Credit_Hours__c is field 8, Status__c 12.
        await Apply(TestEvents.Decoded(
            TestEvents.Certification, "UPDATE", CertificationId,
            new() { ["Certificate_Type__c"] = "Silver", ["Status__c"] = "Expired", ["Credit_Hours__c"] = 99.0 },
            changed: ["0x1180"], nulled: ["0x200"]), 1);

        var certification = await Certification();
        Assert.Equal("Silver", certification.CertificateType);
        Assert.Equal("Active", certification.Status);
        Assert.Equal(12.5m, certification.CreditHours);
        Assert.Equal(new DateOnly(2027, 3, 4), certification.ExpiresOn);
        Assert.Equal(new DateOnly(2025, 3, 4), certification.IssuedOn);
    }

    [Fact]
    public async Task Delete_and_undelete()
    {
        await Apply(TestEvents.Decoded(TestEvents.Certification, "DELETE", CertificationId), 1);
        Assert.True((await Certification()).IsDeleted);

        await Apply(TestEvents.Decoded(
            TestEvents.Certification, "UNDELETE", CertificationId,
            new()
            {
                ["Name"] = "CERT-00001",
                ["Member__c"] = MemberId,
                ["Certificate_Type__c"] = "Gold",
                ["Issued_On__c"] = TestEvents.Milliseconds(new DateOnly(2025, 3, 4)),
                ["Status__c"] = "Other",
            },
            at: TestEvents.Committed.AddMinutes(1)), 2);

        var certification = await Certification();
        Assert.False(certification.IsDeleted);
        Assert.Equal("Active", certification.Status);
    }

    [Fact]
    public async Task An_unknown_record_and_its_member_are_fetched_first()
    {
        _salesforce.Contacts.Add(Invented.Contact(2));
        _salesforce.Certifications.Add(Invented.Certification(2, member: 2));

        await Apply(TestEvents.Decoded(TestEvents.Certification, "CREATE", Invented.Certification(2, 2).Id), 1);

        Assert.Equal([Invented.Certification(2, 2).Id, Invented.Contact(2).Id], _salesforce.RecordsFetched);
        await using var db = _database.CreateContext();
        var certification = await db.Certifications.SingleAsync(c => c.Name == "CERT-00002", Cancel);
        Assert.Equal(Invented.Contact(2).Id, certification.MemberId);
        Assert.Equal("Active", certification.Status);
        Assert.Equal(2, await db.Members.CountAsync(Cancel));
    }

    [Fact]
    public async Task A_certification_moved_to_an_unknown_member_fetches_that_member()
    {
        _salesforce.Contacts.Add(Invented.Contact(2));

        // Member__c is field 11.
        await Apply(TestEvents.Decoded(
            TestEvents.Certification, "UPDATE", CertificationId,
            new() { ["Member__c"] = Invented.Contact(2).Id }, changed: ["0x800"]), 1);

        Assert.Equal(Invented.Contact(2).Id, (await Certification()).MemberId);
        Assert.Equal([Invented.Contact(2).Id], _salesforce.RecordsFetched);
    }

    [Fact]
    public async Task A_move_to_a_member_that_is_gone_keeps_the_member_and_applies_the_rest()
    {
        // Certificate_Type__c is field 7, Member__c field 11.
        await Apply(TestEvents.Decoded(
            TestEvents.Certification, "UPDATE", CertificationId,
            new() { ["Certificate_Type__c"] = "Silver", ["Member__c"] = Invented.Contact(9).Id },
            changed: ["0x880"]), 1);

        var certification = await Certification();
        Assert.Equal("Silver", certification.CertificateType);
        Assert.Equal(MemberId, certification.MemberId);
        Assert.Equal(TestEvents.Committed, certification.SalesforceModifiedAt);
    }

    [Theory]
    [InlineData("CREATE")]
    [InlineData("UPDATE")]
    [InlineData("UNDELETE")]
    [InlineData("DELETE")]
    public async Task A_record_that_is_gone_is_skipped_and_the_position_moves(string changeType)
    {
        await Apply(TestEvents.Decoded(TestEvents.Contact, changeType, Invented.Contact(9).Id), 1);

        await using var db = _database.CreateContext();
        Assert.Equal(1, await db.Members.CountAsync(Cancel));
        Assert.Single(await Log());
        Assert.Equal([1], await ReplayId());
    }

    [Fact]
    public async Task An_object_that_is_not_synced_only_moves_the_position()
    {
        await Apply(ChangeEventDecoder.Decode(
            TestEvents.Contact,
            TestEvents.Encode(TestEvents.Contact, "UPDATE", ["001000000000001AAA"], entity: "Account")), 1);

        Assert.Empty(await Log());
        Assert.Equal([1], await ReplayId());
        Assert.Empty(_salesforce.RecordsFetched);
    }

    // Writing to one of the three tables fails. Whichever it is, nothing of the event may stay.
    [Theory]
    [InlineData("Members")]
    [InlineData("ChangeLog")]
    [InlineData("StreamState")]
    public async Task A_failure_before_the_commit_changes_nothing(string table)
    {
        await Apply(Email("first@example.com"), 1);
        await using (var db = _database.CreateContext())
        {
            // NOCHECK leaves the existing rows alone, and every later write fails.
#pragma warning disable EF1002 // The table name comes from the test itself.
            await db.Database.ExecuteSqlRawAsync(
                $"ALTER TABLE {table} WITH NOCHECK ADD CONSTRAINT Invented_Failure CHECK (1 = 0)", Cancel);
#pragma warning restore EF1002
        }

        await Assert.ThrowsAsync<DbUpdateException>(
            () => Apply(Email("second@example.com", TestEvents.Committed.AddHours(1)), 2));

        Assert.Equal("first@example.com", (await Member()).Email);
        Assert.Single(await Log());
        Assert.Equal([1], await ReplayId());
    }

    // The event is older than the rows and has no values: what Salesforce holds now wins.
    [Theory]
    [InlineData("GAP_CREATE")]
    [InlineData("GAP_UPDATE")]
    [InlineData("GAP_DELETE")]
    [InlineData("GAP_UNDELETE")]
    public async Task A_gap_event_reads_the_record_again(string changeType)
    {
        _salesforce.Contacts[0] = _salesforce.Contacts[0] with { Email = null };
        _salesforce.Certifications[0] = _salesforce.Certifications[0] with
        {
            Certificate_Type__c = "Silver",
            Status__c = "Expired",
        };
        var older = Invented.Modified.AddHours(-1);

        await Apply(TestEvents.Decoded(TestEvents.Contact, changeType, MemberId, at: older), 1);
        await Apply(TestEvents.Decoded(TestEvents.Certification, changeType, CertificationId, at: older), 2);

        var member = await Member();
        Assert.Null(member.Email);
        Assert.False(member.IsDeleted);
        Assert.Equal(Invented.Modified, member.SalesforceModifiedAt);
        var certification = await Certification();
        Assert.Equal("Silver", certification.CertificateType);
        Assert.Equal("Active", certification.Status);
        Assert.False(certification.IsDeleted);
        Assert.Equal([changeType, changeType], (await Log()).Select(c => c.ChangeType));
        Assert.Equal([2], await ReplayId());
    }

    [Fact]
    public async Task A_gap_event_for_an_unknown_record_inserts_it_and_its_member()
    {
        _salesforce.Contacts.Add(Invented.Contact(2));
        _salesforce.Certifications.Add(Invented.Certification(2, member: 2));

        await Apply(TestEvents.Decoded(TestEvents.Certification, "GAP_CREATE", Invented.Certification(2, 2).Id), 1);

        await using var db = _database.CreateContext();
        var certification = await db.Certifications.SingleAsync(c => c.Name == "CERT-00002", Cancel);
        Assert.Equal(Invented.Contact(2).Id, certification.MemberId);
        Assert.Equal("Active", certification.Status);
        Assert.Equal(2, await db.Members.CountAsync(Cancel));
    }

    [Fact]
    public async Task A_gap_event_for_a_record_that_is_gone_marks_it_deleted()
    {
        _salesforce.Contacts.Clear();
        _salesforce.Certifications.Clear();

        await Apply(TestEvents.Decoded(TestEvents.Certification, "GAP_UPDATE", CertificationId), 1);
        await Apply(TestEvents.Decoded(TestEvents.Contact, "GAP_DELETE", MemberId), 2);
        await Apply(TestEvents.Decoded(TestEvents.Contact, "GAP_UPDATE", Invented.Contact(9).Id), 3);

        Assert.True((await Certification()).IsDeleted);
        Assert.True((await Member()).IsDeleted);
        await using var db = _database.CreateContext();
        Assert.Equal(1, await db.Members.CountAsync(Cancel));
        Assert.Equal(3, (await Log()).Count);
        Assert.Equal([3], await ReplayId());
    }

    private static ChangeEvent Email(string email, DateTime? at = null) =>
        TestEvents.Decoded(
            TestEvents.Contact, "UPDATE", MemberId, new() { ["Email"] = email }, changed: ["0x1000"], at: at);

    private async Task Apply(ChangeEvent change, byte replayId)
    {
        await using var db = _database.CreateContext();
        await new ChangeApplier(_salesforce.CreateClient(), db, NullLogger.Instance, Cancel)
            .ApplyAsync(change, [replayId]);
    }

    private async Task<Member> Member()
    {
        await using var db = _database.CreateContext();
        return await db.Members.SingleAsync(m => m.SalesforceId == MemberId, Cancel);
    }

    private async Task<Certification> Certification()
    {
        await using var db = _database.CreateContext();
        return await db.Certifications.SingleAsync(c => c.SalesforceId == CertificationId, Cancel);
    }

    private async Task<List<ChangeLog>> Log()
    {
        await using var db = _database.CreateContext();
        return await db.ChangeLogs.ToListAsync(Cancel);
    }

    private async Task<byte[]?> ReplayId()
    {
        await using var db = _database.CreateContext();
        return (await db.StreamStates.SingleAsync(Cancel)).ReplayId;
    }
}
