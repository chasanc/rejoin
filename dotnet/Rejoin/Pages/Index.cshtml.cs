using System.Globalization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Outbound;

namespace Rejoin.Pages;

public class IndexModel(
    RejoinDbContext db, InboundStatus status, OutboundStatus outboundStatus, ILogger<IndexModel> logger) : PageModel
{
    public InboundState Inbound { get; private set; } = new();
    public OutboundState Outbound { get; private set; } = new();
    public int Waiting { get; private set; }
    public int Failed { get; private set; }

    // The certification number and Salesforce's error code, never a value. Newest first.
    public List<(string Certification, string Code)> Failures { get; private set; } = [];
    public bool DatabaseRead { get; private set; }
    public int Members { get; private set; }
    public int Certifications { get; private set; }

    // Newest first.
    public List<ChangeLog> Changes { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken cancel)
    {
        Inbound = status.Current;
        Outbound = outboundStatus.Current;
        try
        {
            Waiting = await db.Outboxes.CountAsync(o => o.State == OutboxState.Pending, cancel);
            Failed = await db.Outboxes.CountAsync(o => o.State == OutboxState.Failed, cancel);
            var failures = await db.Outboxes
                .Where(o => o.State == OutboxState.Failed)
                .OrderByDescending(o => o.Id)
                .Take(20)
                .Select(o => new { o.Certification.Name, o.LastError })
                .ToListAsync(cancel);
            // The message after the code can repeat a value, so it stays in the table.
            Failures = failures.Select(f => (f.Name, f.LastError?.Split(':')[0] ?? "")).ToList();
            Members = await db.Members.CountAsync(m => !m.IsDeleted, cancel);
            Certifications = await db.Certifications.CountAsync(c => !c.IsDeleted, cancel);
            Changes = await db.ChangeLogs.OrderByDescending(c => c.Id).Take(20).ToListAsync(cancel);
            DatabaseRead = true;
        }
        // The page is where a broken database must show, so it opens anyway.
        catch (Exception error) when (!cancel.IsCancellationRequested)
        {
            logger.LogError(error, "The status page cannot read SQL Server");
        }
    }

    public static string Utc(DateTime time) =>
        time.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    // From the commit in Salesforce to the row in SQL Server.
    public static string Delay(ChangeLog change)
    {
        var delay = change.AppliedAt - change.CommittedAt;
        return delay.TotalMinutes < 1
            ? delay.TotalSeconds.ToString("0.0 's'", CultureInfo.InvariantCulture)
            : delay.ToString(delay.TotalDays < 1 ? @"h\:mm\:ss" : @"d\ \d\ h\:mm\:ss", CultureInfo.InvariantCulture);
    }
}
