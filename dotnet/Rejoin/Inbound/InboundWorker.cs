using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Salesforce;

namespace Rejoin.Inbound;

public sealed class InboundWorker(
    IServiceScopeFactory scopes,
    SalesforceClient salesforce,
    PubSubClient pubSub,
    TimeProvider time,
    InboundStatus status,
    ILogger<InboundWorker> logger) : BackgroundService
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);

    private TimeSpan _delay = FirstDelay;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            string reason;
            try
            {
                await RunStreamAsync(stoppingToken);
                reason = "The event stream was closed";
                logger.LogWarning("The event stream was closed, starting again in {Delay}", _delay);
            }
            catch (InvalidDataException error)
            {
                // Skipping the event would lose a change, so the replay ID stays and the worker stops.
                logger.LogCritical(error, "The inbound worker stopped");
                status.Set(InboundPhase.Stopped, InboundStatus.ShortReason(error));
                return;
            }
            // A failure must not take the application down.
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                if (error is RpcException { StatusCode: StatusCode.Unauthenticated })
                    salesforce.ForgetSession();
                reason = InboundStatus.ShortReason(error);
                logger.LogError(error, "Reading changes failed, starting again in {Delay}", _delay);
            }
            status.Set(InboundPhase.Waiting, reason, time.GetUtcNow().UtcDateTime + _delay);
            await Task.Delay(_delay, time, stoppingToken);
            _delay = TimeSpan.FromTicks(Math.Min(_delay.Ticks * 2, TimeSpan.FromMinutes(5).Ticks));
        }
    }

    private async Task RunStreamAsync(CancellationToken cancel)
    {
        // SQL first: when it is down nothing is requested, so no event quota is used.
        byte[]? replayId;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = Database(scope);
            replayId = (await db.StreamStates.SingleOrDefaultAsync(s => s.Topic == PubSubClient.Topic, cancel))?.ReplayId;
            if (replayId is null)
                await CopyAsync(db, "no replay ID is saved", cancel);
        }

        logger.LogInformation(
            "Reading changes from {Start}", replayId is null ? "the earliest event" : "the saved replay ID");
        status.Set(InboundPhase.Reading);
        try
        {
            await ReadChangesAsync(replayId, cancel);
        }
        // Without the saved ID the next start copies everything, then reads from the earliest event.
        catch (RpcException error) when (replayId is not null && IsRejectedReplayId(error))
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = Database(scope);
            (await db.StreamStates.SingleAsync(s => s.Topic == PubSubClient.Topic, cancel)).ReplayId = null;
            await db.SaveChangesAsync(cancel);
            logger.LogWarning(
                "Salesforce rejected the saved replay ID ({Code}), so it is cleared and a full copy follows",
                error.Trailers.GetValue("error-code"));
            throw;
        }
    }

    // Salesforce's names for a replay ID that it cannot continue from: too old or not valid.
    // The status code alone says less, so anything else is tried again with the same ID.
    private static bool IsRejectedReplayId(RpcException error) => error.Trailers.GetValue("error-code") is
        "sfdc.platform.eventbus.grpc.subscription.fetch.replayid.corrupted" or
        "sfdc.platform.eventbus.grpc.subscription.fetch.replayid.validation.failed";

    private async Task CopyAsync(RejoinDbContext db, string why, CancellationToken cancel)
    {
        status.Set(InboundPhase.Copying);
        logger.LogInformation("Full copy, because {Why}", why);
        var (members, certifications) = await FullCopy.RunAsync(salesforce, db, cancel);
        logger.LogInformation("Full copy: {Members} members, {Certifications} certifications", members, certifications);
    }

    private async Task ReadChangesAsync(byte[]? replayId, CancellationToken cancel)
    {
        await foreach (var response in pubSub.SubscribeAsync(replayId, cancel))
        {
            status.Answered(time.GetUtcNow().UtcDateTime);
            // An empty response moves the position, so that a quiet stream does not expire.
            if (response.Events.Count == 0 && !response.LatestReplayId.IsEmpty)
            {
                await using var scope = scopes.CreateAsyncScope();
                await ChangeApplier.SaveReplayIdAsync(Database(scope), response.LatestReplayId.ToByteArray(), cancel);
            }

            foreach (var received in response.Events)
            {
                var schema = await pubSub.GetSchemaAsync(received.Event.SchemaId, cancel);
                var change = ChangeEventDecoder.Decode(schema, received.Event.Payload.ToByteArray());
                await using var scope = scopes.CreateAsyncScope();
                var db = Database(scope);
                // The copy comes first and this event's replay ID after it, so a crash only repeats the copy.
                if (change.NeedsFullCopy)
                {
                    await CopyAsync(db, $"{change.Entity} has more changes than one event can name", cancel);
                    status.Set(InboundPhase.Reading);
                }
                await new ChangeApplier(salesforce, db, logger, cancel)
                    .ApplyAsync(change, received.ReplayId.ToByteArray());
                // Names only, never values.
                logger.LogInformation(
                    "Applied {ChangeType} of {Entity}: {Fields}",
                    change.ChangeType, change.Entity, string.Join(",", change.ChangedFields));
                _delay = FirstDelay;
            }
        }
    }

    private static RejoinDbContext Database(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<RejoinDbContext>();
}
