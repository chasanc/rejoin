using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Outbound;
using Rejoin.Salesforce;

namespace Rejoin;

// Member IDs, certification numbers and field names only, never values.
public sealed record Differences(
    string Object,
    List<string> Missing,
    List<string> Extra,
    List<string> Duplicated,
    List<string> Different,
    List<string> Waiting)
{
    // A waiting difference still is one, so it counts.
    public bool IsEmpty => Missing.Count + Extra.Count + Duplicated.Count + Different.Count + Waiting.Count == 0;
}

public static class CompareCommand
{
    // Exit codes: 0 both sides match, 1 they differ, 2 a side cannot be read.
    public static async Task<int> RunAsync(SalesforceClient salesforce, RejoinDbContext db, CancellationToken cancel)
    {
        var side = "Salesforce";
        List<Differences> result;
        try
        {
            var certifications = await salesforce.GetCertificationsAsync(cancel);
            var contacts = await salesforce.GetContactsAsync(cancel);
            side = "SQL Server";
            result = Compare(
                contacts,
                certifications,
                await db.Members.AsNoTracking().ToListAsync(cancel),
                await db.Certifications.AsNoTracking().ToListAsync(cancel),
                (await db.Outboxes.Where(o => o.State == OutboxState.Pending)
                    .Select(o => o.CertificationId)
                    .ToListAsync(cancel)).ToHashSet());
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"compare: cannot read {side}: {error.Message}");
            return 2;
        }

        Report(result, Console.Out);
        return result.All(d => d.IsEmpty) ? 0 : 1;
    }

    public static List<Differences> Compare(
        IEnumerable<SalesforceContact> contacts,
        IEnumerable<SalesforceCertification> certifications,
        IEnumerable<Member> members,
        IEnumerable<Certification> certificationRows,
        IReadOnlySet<string>? unsent = null)
    {
        var liveCertifications = certificationRows.Where(c => !c.IsDeleted).ToList();
        return
        [
            CompareObject(
                "Member",
                // A new row made from the record is what SQL should hold.
                contacts.Select(c => RowMapper.Apply(c, null)),
                members.Where(m => !m.IsDeleted),
                m => m.SalesforceId,
                // A member's name is personal data, so the ID stands for it.
                m => m.SalesforceId,
                duplicated: [],
                isWaiting: (_, _) => false,
                ("FirstName", m => m.FirstName),
                ("LastName", m => m.LastName),
                ("Email", m => m.Email),
                ("Country", m => m.Country)),
            CompareObject(
                "Certification",
                certifications.Select(c => RowMapper.Apply(c, null)),
                liveCertifications,
                c => c.SalesforceId,
                c => c.Name,
                // The key already rules out a double ID, so the certification number is what can repeat.
                duplicated: liveCertifications.GroupBy(c => c.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToList(),
                // Only the SQL-owned fields are on their way to Salesforce.
                isWaiting: (row, field) =>
                    field is "Status" or "CreditHours" or "ExpiresOn" && unsent?.Contains(row.SalesforceId) == true,
                ("Name", c => c.Name),
                ("MemberId", c => c.MemberId),
                ("CertificateType", c => c.CertificateType),
                ("IssuedOn", c => c.IssuedOn),
                ("Status", c => c.Status),
                ("CreditHours", c => c.CreditHours),
                ("ExpiresOn", c => c.ExpiresOn)),
        ];
    }

    public static void Report(IEnumerable<Differences> result, TextWriter output)
    {
        foreach (var d in result)
        {
            output.WriteLine(
                $"{d.Object}: missing {d.Missing.Count}, extra {d.Extra.Count}, " +
                $"duplicated {d.Duplicated.Count}, different {d.Different.Count}, waiting {d.Waiting.Count}");
            foreach (var (category, names) in new[]
            {
                ("missing", d.Missing), ("extra", d.Extra), ("duplicated", d.Duplicated),
                ("different", d.Different), ("waiting", d.Waiting),
            })
            {
                foreach (var name in names)
                    output.WriteLine($"  {category}: {name}");
            }
        }
    }

    private static Differences CompareObject<T>(
        string objectName,
        IEnumerable<T> salesforce,
        IEnumerable<T> sql,
        Func<T, string> id,
        Func<T, string> name,
        List<string> duplicated,
        Func<T, string, bool> isWaiting,
        params (string Name, Func<T, object?> Value)[] fields)
    {
        var rows = sql.ToDictionary(id);
        var missing = new List<string>();
        var different = new List<string>();
        var waiting = new List<string>();
        foreach (var expected in salesforce)
        {
            if (!rows.Remove(id(expected), out var row))
            {
                missing.Add(name(expected));
                continue;
            }
            var changed = fields.Where(f => !Equals(f.Value(expected), f.Value(row))).Select(f => f.Name).ToList();
            foreach (var group in changed.GroupBy(field => isWaiting(row, field)))
                (group.Key ? waiting : different).Add($"{name(expected)} ({string.Join(", ", group)})");
        }
        return new Differences(
            objectName, missing, rows.Values.Select(name).ToList(), duplicated, different, waiting);
    }
}
