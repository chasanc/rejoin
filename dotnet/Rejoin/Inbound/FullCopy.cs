using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Salesforce;

namespace Rejoin.Inbound;

public static class FullCopy
{
    // shortcut: all records are held in memory and saved at once, work in batches above a few thousand records.
    public static async Task<(int Members, int Certifications)> RunAsync(
        SalesforceClient salesforce, RejoinDbContext db, CancellationToken cancel)
    {
        // Certifications first: one created with a new member during the copy then never misses its member.
        var certifications = await salesforce.GetCertificationsAsync(cancel);
        var contacts = await salesforce.GetContactsAsync(cancel);

        // A member deleted during the copy: a new certification is left out, a row keeps its member until the events.
        var rows = await db.Certifications.ToDictionaryAsync(c => c.SalesforceId, cancel);
        var memberIds = contacts.Select(c => c.Id).ToHashSet();
        certifications.RemoveAll(c => !memberIds.Contains(c.Member__c) && !rows.ContainsKey(c.Id));

        // Each row that Salesforce returns is taken out, so the rows left over are the deleted ones.
        var members = await db.Members.ToDictionaryAsync(m => m.SalesforceId, cancel);
        foreach (var record in contacts)
        {
            if (members.Remove(record.Id, out var row))
                RowMapper.Apply(record, row);
            else
                db.Members.Add(RowMapper.Apply(record, null));
        }
        foreach (var row in members.Values)
            row.IsDeleted = true;

        foreach (var record in certifications)
        {
            if (rows.Remove(record.Id, out var row))
                RowMapper.Apply(
                    memberIds.Contains(record.Member__c) ? record : record with { Member__c = row.MemberId }, row);
            else
                db.Certifications.Add(RowMapper.Apply(record, null));
        }
        foreach (var row in rows.Values)
            row.IsDeleted = true;

        // One SaveChanges is one transaction.
        await db.SaveChangesAsync(cancel);
        return (contacts.Count, certifications.Count);
    }
}
