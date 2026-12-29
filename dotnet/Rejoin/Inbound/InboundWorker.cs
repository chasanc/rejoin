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
            {
                status.Set(InboundPhase.Copying);
                var (members, certifications) = await FullCopy.RunAsync(salesforce, db, cancel);
                logger.LogInformation(
                    "Full copy: {Members} members, {Certifications} certifications", members, certifications);
            }
        }

        logger.LogInformation(
            "Reading changes from {Start}", replayId is null ? "the earliest event" : "the saved replay ID");
        status.Set(InboundPhase.Reading);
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
                await new ChangeApplier(salesforce, Database(scope), logger, cancel)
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
