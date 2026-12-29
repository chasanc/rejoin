using Grpc.Core;
using Microsoft.Data.SqlClient;

namespace Rejoin.Inbound;

public enum InboundPhase { Starting, Copying, Reading, Waiting, Stopped }

public sealed record InboundState(
    InboundPhase Phase = InboundPhase.Starting,
    string? Reason = null,
    DateTime? NextTry = null,
    DateTime? LastAnswer = null);

// Written by the inbound worker only, read by the status page. One swapped record, so a reader never sees half a change.
public sealed class InboundStatus
{
    private volatile InboundState _current = new();

    public InboundState Current => _current;

    public void Set(InboundPhase phase, string? reason = null, DateTime? nextTry = null) =>
        _current = _current with { Phase = phase, Reason = reason, NextTry = nextTry };

    public void Answered(DateTime at) => _current = _current with { LastAnswer = at };

    // For the page, which is recorded in public: other messages can name the org's host, so only codes are kept.
    public static string ShortReason(Exception error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is SqlException sql)
                // A failed connection has no error number.
                return sql.Number == 0 ? "SQL Server connection failed" : $"SQL Server error {sql.Number}";
        }
        return error switch
        {
            // Salesforce names its own error in a trailer.
            RpcException rpc => $"gRPC {rpc.StatusCode} {rpc.Trailers.GetValue("error-code")}".TrimEnd(),
            // With a status it is SalesforceClient's own message: the part before the colon is status and error code.
            HttpRequestException { StatusCode: not null } http => http.Message.Split(':')[0],
            HttpRequestException http => $"Salesforce cannot be reached ({http.HttpRequestError})",
            // Without an inner exception the message is one of the decoder's own.
            InvalidDataException { InnerException: null } => error.Message,
            InvalidDataException => $"Cannot decode a change event ({error.InnerException!.GetType().Name})",
            _ => error.GetType().Name,
        };
    }
}
