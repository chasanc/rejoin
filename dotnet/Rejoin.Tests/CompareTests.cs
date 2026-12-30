using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Salesforce;

namespace Rejoin.Tests;

public class CompareTests
{
    private readonly List<SalesforceContact> _contacts = [Invented.Contact(1), Invented.Contact(2)];
    private readonly List<SalesforceCertification> _certifications =
        [Invented.Certification(1, member: 1), Invented.Certification(2, member: 2)];

    private readonly List<Member> _members;
    private readonly List<Certification> _rows;

    public CompareTests()
    {
        _members = _contacts.Select(c => RowMapper.Apply(c, null)).ToList();
        _rows = _certifications.Select(c => RowMapper.Apply(c, null)).ToList();
    }

    [Fact]
    public void Equal_data_gives_no_differences()
    {
        // Deleted rows and the row times do not count.
        _members.Add(RowMapper.Apply(Invented.Contact(3), null));
        _members[2].IsDeleted = true;
        _rows[0].SalesforceModifiedAt = Invented.Modified.AddDays(1);

        Assert.All(Compare(), d => Assert.True(d.IsEmpty));
    }

    [Fact]
    public void Each_category_is_found()
    {
        _members[0].IsDeleted = true;
        _members[1].Email = null;
        _rows.RemoveAt(1);
        _rows.Add(RowMapper.Apply(Invented.Certification(3, member: 2), null));
        _rows.Add(RowMapper.Apply(Invented.Certification(4, member: 2) with { Name = "CERT-00003" }, null));
        _rows[0].Status = "Suspended";
        _rows[0].IssuedOn = new DateOnly(2001, 2, 3);

        var result = Compare();

        Assert.Equal([_contacts[0].Id], result[0].Missing);
        Assert.Equal([$"{_contacts[1].Id} (Email)"], result[0].Different);
        Assert.Empty(result[0].Extra);
        Assert.Empty(result[0].Duplicated);
        Assert.Equal(["CERT-00002"], result[1].Missing);
        Assert.Equal(["CERT-00003", "CERT-00003"], result[1].Extra);
        Assert.Equal(["CERT-00003"], result[1].Duplicated);
        Assert.Equal(["CERT-00001 (IssuedOn, Status)"], result[1].Different);
    }

    [Fact]
    public void The_report_has_no_field_values()
    {
        _members[0].Email = "other@example.com";
        _members[0].Country = "Iceland";
        _rows[0].Status = "Suspended";
        _rows[0].CreditHours = 99.5m;
        _rows[0].ExpiresOn = new DateOnly(2031, 1, 1);
        _rows[0].CertificateType = "Platinum";

        var output = new StringWriter();
        CompareCommand.Report(Compare(), output);
        var report = output.ToString();

        Assert.Contains("Member: missing 0, extra 0, duplicated 0, different 1", report);
        Assert.Contains("different: CERT-00001 (CertificateType, Status, CreditHours, ExpiresOn)", report);
        string[] values =
            ["@example.com", "Norway", "Iceland", "Active", "Suspended", "Gold", "Platinum", "12.5", "99.5", "2027", "2031"];
        Assert.All(values, value => Assert.DoesNotContain(value, report));
    }

    [Fact]
    public void The_report_names_members_by_salesforce_id_only()
    {
        _members[0].Email = null;
        _members.RemoveAt(1);
        _members.Add(RowMapper.Apply(Invented.Contact(3), null));

        var output = new StringWriter();
        CompareCommand.Report(Compare(), output);
        var report = output.ToString();

        Assert.Contains($"different: {_contacts[0].Id} (Email)", report);
        Assert.Contains($"missing: {_contacts[1].Id}", report);
        Assert.Contains($"extra: {Invented.Contact(3).Id}", report);
        Assert.DoesNotContain("Pat", report);
        Assert.DoesNotContain("Example", report);
    }

    [Fact]
    public void A_sql_owned_difference_with_an_unsent_update_is_waiting()
    {
        _rows[0].Status = "Suspended";
        _rows[0].IssuedOn = new DateOnly(2001, 2, 3);
        _rows[1].Status = "Suspended";

        var result = CompareCommand.Compare(
            _contacts, _certifications, _members, _rows, new HashSet<string> { _rows[0].SalesforceId });

        Assert.Equal(["CERT-00001 (Status)"], result[1].Waiting);
        Assert.Equal(["CERT-00001 (IssuedOn)", "CERT-00002 (Status)"], result[1].Different);
        Assert.False(result[1].IsEmpty);
        var output = new StringWriter();
        CompareCommand.Report(result, output);
        Assert.Contains("different 2, waiting 1", output.ToString());
    }

    private List<Differences> Compare() => CompareCommand.Compare(_contacts, _certifications, _members, _rows);
}
