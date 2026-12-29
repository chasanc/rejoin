using Microsoft.EntityFrameworkCore;
using Rejoin.Data;
using Rejoin.Salesforce;

namespace Rejoin.Inbound;

public sealed class InboundWorker(
    IServiceScopeFactory scopes, SalesforceClient salesforce, ILogger<InboundWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(5);
        while (true)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<RejoinDbContext>();
                if (!await db.StreamState.AnyAsync(s => s.ReplayId != null, stoppingToken))
                {
                    var (members, certifications) = await FullCopy.RunAsync(salesforce, db, stoppingToken);
                    logger.LogInformation(
                        "Full copy: {Members} members, {Certifications} certifications", members, certifications);
                }
                return;
            }
            // A failure must not take the application down.
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "Full copy failed, trying again in {Delay}", delay);
                await Task.Delay(delay, stoppingToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromMinutes(5).Ticks));
            }
        }
    }
}
