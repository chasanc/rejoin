namespace Rejoin.Outbound;

public enum OutboundPhase { Starting, Watching, Waiting }

public sealed record OutboundState(
    OutboundPhase Phase = OutboundPhase.Starting,
    string? Reason = null,
    DateTime? NextTry = null);

// Written by the outbound worker only, read by the status page.
public sealed class OutboundStatus
{
    private volatile OutboundState _current = new();

    public OutboundState Current => _current;

    public void Set(OutboundPhase phase, string? reason = null, DateTime? nextTry = null) =>
        _current = new(phase, reason, nextTry);
}
