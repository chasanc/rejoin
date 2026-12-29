using System.Net;
using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Salesforce;

namespace Rejoin.Outbound;

public sealed class OutboundWorker(
    IServiceScopeFactory scopes,
    SalesforceClient salesforce,
    TimeProvider time,
    OutboundStatus status,
    ILogger<OutboundWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    // After a failure that is not about one certification, such as SQL Server being down.
    private static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            var wait = Interval;
            try
            {
                await SendDueAsync(stoppingToken);
                status.Set(OutboundPhase.Watching);
            }
            // A failure must not take the application down.
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                wait = FailureDelay;
                status.Set(OutboundPhase.Waiting, InboundStatus.ShortReason(error), Now() + wait);
                logger.LogError(error, "Sending changes failed, looking again in {Delay}", wait);
            }
            await Task.Delay(wait, time, stoppingToken);
        }
    }

    // One round: every certification with a waiting update that is due is sent once.
    public async Task SendDueAsync(CancellationToken cancel)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RejoinDbContext>();

        // The row IDs are read before the values. An edit made after this has a new row, which stays waiting.
        var waiting = await db.Outboxes.AsNoTracking()
            .Where(o => o.State == OutboxState.Pending)
            .ToListAsync(cancel);
        var now = Now();
        var due = waiting
            .GroupBy(o => o.CertificationId)
            .Where(group => group.Any(o => o.Attempts == 0 || o.NextAttemptAt <= now))
            .ToList();
        foreach (var group in due)
            await SendAsync(db, group.Key, group.ToList(), cancel);
    }

    private async Task SendAsync(RejoinDbContext db, string id, List<Outbox> rows, CancellationToken cancel)
    {
        var certification = await db.Certifications.AsNoTracking().SingleAsync(c => c.SalesforceId == id, cancel);
        if (certification.IsDeleted)
        {
            await MarkFailedAsync(db, rows, "deleted in Salesforce", cancel);
            return;
        }

        try
        {
            await salesforce.UpdateCertificationAsync(
                id, certification.Status, certification.CreditHours, certification.ExpiresOn, cancel);
        }
        // A timeout arrives as a cancellation that we did not ask for.
        // A refused login is left to end the round: it must not mark any update as failed.
        catch (Exception error) when (
            error is HttpRequestException and not SalesforceLoginException or OperationCanceledException
            && !cancel.IsCancellationRequested)
        {
            var reason = Reason(error);
            // The code only: a message can repeat a value or a record ID.
            logger.LogWarning("Salesforce did not take an update: {Code}", reason.Split(':')[0]);
            if (IsTemporary(error))
                await TryLaterAsync(db, rows, reason, cancel);
            else
                await MarkFailedAsync(db, rows, reason, cancel);
            return;
        }

        var ids = rows.Select(o => o.Id).ToList();
        var newest = ids.Max();
        // Older failures are over too, because the current values have arrived.
        await db.Outboxes
            .Where(o => ids.Contains(o.Id)
                || (o.CertificationId == id && o.State == OutboxState.Failed && o.Id < newest))
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(o => o.State, OutboxState.Sent)
                    .SetProperty(o => o.Attempts, o => o.Attempts + 1)
                    .SetProperty(o => o.LastError, (string?)null),
                cancel);
        logger.LogInformation("Sent an update to Salesforce");
    }

    // The wait doubles from 5 seconds to 5 minutes. It belongs to the rows, so other certifications go on.
    private async Task TryLaterAsync(RejoinDbContext db, List<Outbox> rows, string reason, CancellationToken cancel)
    {
        var ids = rows.Select(o => o.Id).ToList();
        var attempts = rows.Max(o => o.Attempts) + 1;
        var next = Now() + TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, attempts - 1), 300));
        await db.Outboxes.Where(o => ids.Contains(o.Id)).ExecuteUpdateAsync(
            set => set
                .SetProperty(o => o.Attempts, attempts)
                .SetProperty(o => o.NextAttemptAt, next)
                .SetProperty(o => o.LastError, reason),
            cancel);
    }

    private static async Task MarkFailedAsync(
        RejoinDbContext db, List<Outbox> rows, string reason, CancellationToken cancel)
    {
        var ids = rows.Select(o => o.Id).ToList();
        await db.Outboxes.Where(o => ids.Contains(o.Id)).ExecuteUpdateAsync(
            set => set
                .SetProperty(o => o.State, OutboxState.Failed)
                .SetProperty(o => o.Attempts, o => o.Attempts + 1)
                .SetProperty(o => o.LastError, reason),
            cancel);
    }

    // Salesforce's "code: message" when it sent one, otherwise what kind of failure it was.
    private static string Reason(Exception error) => error switch
    {
        _ when error.Data[SalesforceClient.ErrorKey] is string detail => detail,
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        HttpRequestException => "Salesforce cannot be reached",
        _ => "timeout",
    };

    private static bool IsTemporary(Exception error) =>
        error is not HttpRequestException http
        // No status: the request never got an answer.
        || http.StatusCode is null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
        // These two come with a status that otherwise means a rejection.
        || Reason(error).Split(':')[0] is "REQUEST_LIMIT_EXCEEDED" or "UNABLE_TO_LOCK_ROW";

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
