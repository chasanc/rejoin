using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Salesforce;

namespace Rejoin.Inbound;

public sealed class ChangeApplier(
    SalesforceClient salesforce, RejoinDbContext db, ILogger logger, CancellationToken cancel)
{
    // Everything is read first and written by one SaveChanges, so one event is one transaction.
    public async Task ApplyAsync(ChangeEvent change, byte[] replayId)
    {
        // A full copy, run before this, names no records: only the position is left to save.
        if (change.IsSynced && !change.NeedsFullCopy)
        {
            var changed = string.Join(
                ",", change.ChangedFields.Where(f => f is not ("LastModifiedDate" or "LastModifiedById")));
            foreach (var id in change.RecordIds.Distinct())
            {
                if (await db.ChangeLogs.AnyAsync(c => c.ReplayId == replayId && c.RecordId == id, cancel))
                    continue;

                if (change.Entity == "Contact")
                    await ApplyMemberAsync(id, change);
                else
                    await ApplyCertificationAsync(id, change);

                db.ChangeLogs.Add(new ChangeLog
                {
                    ReplayId = replayId,
                    RecordId = id,
                    Entity = change.Entity,
                    ChangeType = change.ChangeType,
                    ChangedFields = changed,
                    CommittedAt = change.CommittedAt,
                    AppliedAt = DateTime.UtcNow,
                });
            }
        }
        await SaveReplayIdAsync(db, replayId, cancel);
    }

    // Also saves whatever else is waiting in the context.
    public static async Task SaveReplayIdAsync(RejoinDbContext db, byte[] replayId, CancellationToken cancel)
    {
        var state = await db.StreamStates.FindAsync([PubSubClient.Topic], cancel)
            ?? db.StreamStates.Add(new StreamState { Topic = PubSubClient.Topic }).Entity;
        state.ReplayId = replayId;
        await db.SaveChangesAsync(cancel);
    }

    private async Task ApplyMemberAsync(string id, ChangeEvent change)
    {
        var row = await db.Members.FindAsync([id], cancel);
        // A gap event has no values and no time to rely on, so the record is read again.
        if (change.IsGap)
        {
            if (await salesforce.GetContactAsync(id, cancel) is { } record)
            {
                var read = RowMapper.Apply(record, row);
                if (row is null)
                    db.Members.Add(read);
            }
            else if (row is not null)
            {
                row.IsDeleted = true;
            }
            return;
        }
        if (row is null)
        {
            // The record as it is now is at least as new as the event, so the event adds nothing to it.
            if (change.ChangeType != "DELETE")
                await HasMemberAsync(id);
            return;
        }
        if (row.SalesforceModifiedAt > change.CommittedAt)
            return;

        row.SalesforceModifiedAt = change.CommittedAt;
        if (change.ChangeType == "DELETE")
        {
            row.IsDeleted = true;
            return;
        }
        if (change.ChangeType == "UNDELETE")
            row.IsDeleted = false;
        Set(change, "Name.FirstName", value => row.FirstName = (string?)value);
        Set(change, "Name.LastName", value => row.LastName = (string)value!);
        Set(change, "Email", value => row.Email = (string?)value);
        Set(change, "MailingAddress.Country", value => row.Country = (string?)value);
    }

    private async Task ApplyCertificationAsync(string id, ChangeEvent change)
    {
        var row = await db.Certifications.FindAsync([id], cancel);
        if (change.IsGap)
        {
            if (await salesforce.GetCertificationAsync(id, cancel) is not { } record)
            {
                if (row is not null)
                    row.IsDeleted = true;
            }
            else if (await HasMemberAsync(record.Member__c))
            {
                var read = RowMapper.Apply(record, row);
                if (row is null)
                    db.Certifications.Add(read);
            }
            return;
        }
        if (row is null)
        {
            if (change.ChangeType != "DELETE"
                && await salesforce.GetCertificationAsync(id, cancel) is { } record
                && await HasMemberAsync(record.Member__c))
                db.Certifications.Add(RowMapper.Apply(record, null));
            return;
        }
        if (row.SalesforceModifiedAt > change.CommittedAt)
            return;

        if (change.ChangeType == "DELETE")
        {
            row.SalesforceModifiedAt = change.CommittedAt;
            row.IsDeleted = true;
            return;
        }
        var member = row.MemberId;
        Set(change, "Member__c", value => member = (string)value!);
        // A member that is gone again keeps the old one. The other fields have no later event to bring them.
        if (member != row.MemberId && !await HasMemberAsync(member))
            member = row.MemberId;

        row.SalesforceModifiedAt = change.CommittedAt;
        if (change.ChangeType == "UNDELETE")
            row.IsDeleted = false;
        row.MemberId = member;
        Set(change, "Name", value => row.Name = (string)value!);
        Set(change, "Certificate_Type__c", value => row.CertificateType = (string)value!);
        Set(change, "Issued_On__c", value => row.IssuedOn = (DateOnly)value!);
    }

    // Fetches a missing member. False when Salesforce no longer has it.
    private async Task<bool> HasMemberAsync(string id)
    {
        if (await db.Members.FindAsync([id], cancel) is not null)
            return true;
        if (await salesforce.GetContactAsync(id, cancel) is not { } record)
        {
            logger.LogWarning("A member named by a change event is no longer in Salesforce, so nothing is stored for it");
            return false;
        }
        db.Members.Add(RowMapper.Apply(record, null));
        return true;
    }

    // CREATE and UNDELETE set every field. UPDATE sets what it names, a compound field as a whole or in parts.
    private static void Set(ChangeEvent change, string path, Action<object?> set)
    {
        if (change.ChangeType != "UPDATE"
            || change.ChangedFields.Contains(path)
            || change.ChangedFields.Contains(path.Split('.')[0]))
            set(change.Values[path]);
    }
}
