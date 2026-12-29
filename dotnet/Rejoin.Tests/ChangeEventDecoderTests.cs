using Rejoin.Inbound;

namespace Rejoin.Tests;

// The bitmaps are written out by hand. Contact: Name is field 2, MailingAddress 4, Email 12, LastModifiedDate 25.
// FirstName is field 1 of Name, Country field 4 of MailingAddress.
// Certification: LastModifiedDate is field 5, Issued_On__c 10.
public class ChangeEventDecoderTests
{
    private static readonly string Id = Invented.Contact(1).Id;

    [Fact]
    public void A_changed_field()
    {
        var change = TestEvents.Decoded(
            TestEvents.Contact, "UPDATE", Id, new() { ["Email"] = "new@example.com" }, changed: ["0x02001000"]);

        Assert.Equal("Contact", change.Entity);
        Assert.Equal([Id], change.RecordIds);
        Assert.Equal("UPDATE", change.ChangeType);
        Assert.Equal(TestEvents.Committed, change.CommittedAt);
        Assert.Equal(DateTimeKind.Utc, change.CommittedAt.Kind);
        Assert.Equal(["Email", "LastModifiedDate"], change.ChangedFields);
        Assert.Equal("new@example.com", change.Values["Email"]);
    }

    [Theory]
    [InlineData("2-0x2", "Name.FirstName", "Sam")]
    [InlineData("4-0x10", "MailingAddress.Country", "Sweden")]
    public void A_changed_nested_field(string bitmap, string field, string value)
    {
        var change = TestEvents.Decoded(
            TestEvents.Contact, "UPDATE", Id, new() { [field] = value }, changed: [bitmap]);

        Assert.Equal([field], change.ChangedFields);
        Assert.Equal(value, change.Values[field]);
    }

    [Theory]
    [InlineData("0x1000", "Email", "Email")]
    [InlineData("4-0x10", "MailingAddress.Country", "MailingAddress.Country")]
    // The whole address was cleared, not one of its parts.
    [InlineData("0x10", "MailingAddress", "MailingAddress.Country")]
    public void A_cleared_field(string bitmap, string name, string synced)
    {
        var change = TestEvents.Decoded(TestEvents.Contact, "UPDATE", Id, nulled: [bitmap]);

        Assert.Equal([name], change.ChangedFields);
        Assert.Null(change.Values[synced]);
    }

    [Fact]
    public void Dates()
    {
        var change = TestEvents.Decoded(
            TestEvents.Certification, "UPDATE", Invented.Certification(1, 1).Id,
            new() { ["Issued_On__c"] = TestEvents.Milliseconds(new DateOnly(2025, 5, 6)) },
            changed: ["0x420"]);

        Assert.Equal("Certification__c", change.Entity);
        Assert.Equal(["LastModifiedDate", "Issued_On__c"], change.ChangedFields);
        Assert.Equal(new DateOnly(2025, 5, 6), change.Values["Issued_On__c"]);
    }

    [Fact]
    public void A_create()
    {
        var change = TestEvents.Decoded(
            TestEvents.Contact, "CREATE", Id,
            new() { ["Name.FirstName"] = "Sam", ["Name.LastName"] = "Example", ["MailingAddress.Country"] = "Sweden" });

        Assert.Equal("CREATE", change.ChangeType);
        Assert.Empty(change.ChangedFields);
        Assert.Equal("Sam", change.Values["Name.FirstName"]);
        Assert.Equal("Example", change.Values["Name.LastName"]);
        Assert.Equal("Sweden", change.Values["MailingAddress.Country"]);
        Assert.Null(change.Values["Email"]);
    }

    [Fact]
    public void Several_records_in_one_event()
    {
        string[] ids = [Invented.Contact(1).Id, Invented.Contact(2).Id];

        var change = ChangeEventDecoder.Decode(
            TestEvents.Contact, TestEvents.Encode(TestEvents.Contact, "DELETE", ids));

        Assert.Equal(ids, change.RecordIds);
    }

    [Fact]
    public void A_payload_that_cannot_be_decoded()
    {
        var good = TestEvents.Encode(TestEvents.Contact, "DELETE", [Id]);

        foreach (var payload in new byte[][] { [], good[..^5], [.. good, 0], [0xFF, 0xFF, 0xFF, 0xFF] })
            Assert.Throws<InvalidDataException>(() => ChangeEventDecoder.Decode(TestEvents.Contact, payload));
    }

    [Theory]
    [InlineData("GAP_UPDATE", "003000000000001AAA", false)]
    [InlineData("GAP_OVERFLOW", "003000000000001AAA", true)]
    [InlineData("UPDATE", "003*", true)]
    public void Which_events_need_a_full_copy(string changeType, string id, bool copy) =>
        Assert.Equal(copy, TestEvents.Decoded(TestEvents.Contact, changeType, id).NeedsFullCopy);

    [Fact]
    public void An_unknown_change_type_cannot_be_decoded() =>
        Assert.Throws<InvalidDataException>(() => TestEvents.Decoded(TestEvents.Contact, "SNAPSHOT", Id));

    [Fact]
    public void An_object_that_is_not_synced_is_never_a_problem()
    {
        var change = ChangeEventDecoder.Decode(
            TestEvents.Contact,
            TestEvents.Encode(TestEvents.Contact, "GAP_OVERFLOW", ["001*"], entity: "Account"));

        Assert.Empty(change.Values);
        Assert.False(change.NeedsFullCopy);
    }
}
