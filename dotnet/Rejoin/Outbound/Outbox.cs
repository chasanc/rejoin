using Microsoft.EntityFrameworkCore;
using Rejoin.Data;

namespace Rejoin.Outbound;

// The values of the State column.
public static class OutboxState
{
    public const string Pending = "Pending";
    public const string Sent = "Sent";
    public const string Failed = "Failed";
}

public static class RetryFailedCommand
{
    // Returns how many rows are waiting again.
    public static Task<int> RunAsync(RejoinDbContext db, CancellationToken cancel) =>
        db.Outboxes.Where(o => o.State == OutboxState.Failed).ExecuteUpdateAsync(
            set => set
                .SetProperty(o => o.State, OutboxState.Pending)
                // Zero attempts means due at once.
                .SetProperty(o => o.Attempts, 0)
                .SetProperty(o => o.LastError, (string?)null),
            cancel);
}
