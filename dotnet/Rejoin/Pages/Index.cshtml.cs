using System.Globalization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Inbound;

namespace Rejoin.Pages;

public class IndexModel(RejoinDbContext db, InboundStatus status, ILogger<IndexModel> logger) : PageModel
{
    public InboundState Inbound { get; private set; } = new();
    public bool DatabaseRead { get; private set; }
    public int Members { get; private set; }
    public int Certifications { get; private set; }

    // Newest first.
    public List<ChangeLogEntry> Changes { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken cancel)
    {
        Inbound = status.Current;
        try
        {
            Members = await db.Members.CountAsync(m => !m.IsDeleted, cancel);
            Certifications = await db.Certifications.CountAsync(c => !c.IsDeleted, cancel);
            Changes = await db.ChangeLog.OrderByDescending(c => c.Id).Take(20).ToListAsync(cancel);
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
    public static string Delay(ChangeLogEntry change)
    {
        var delay = change.AppliedAt - change.CommittedAt;
        return delay.TotalMinutes < 1
            ? delay.TotalSeconds.ToString("0.0 's'", CultureInfo.InvariantCulture)
            : delay.ToString(delay.TotalDays < 1 ? @"h\:mm\:ss" : @"d\ \d\ h\:mm\:ss", CultureInfo.InvariantCulture);
    }
}
