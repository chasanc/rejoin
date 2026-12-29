using System.Runtime.CompilerServices;
using Eventbus.V1;
using Grpc.Core;
using Grpc.Net.Client;

namespace Rejoin.Salesforce;

public sealed class PubSubClient : IDisposable
{
    public const string Topic = "/data/ChangeEvents";

    private readonly SalesforceClient _salesforce;
    private readonly GrpcChannel _channel;
    private readonly PubSub.PubSubClient _client;
    private readonly Dictionary<string, Avro.Schema> _schemas = [];

    public PubSubClient(SalesforceClient salesforce, string url)
    {
        _salesforce = salesforce;
        _channel = GrpcChannel.ForAddress(url, new GrpcChannelOptions
        {
            // Pings notice a connection that died during a laptop suspend.
            HttpHandler = new SocketsHttpHandler
            {
                KeepAlivePingDelay = TimeSpan.FromSeconds(60),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            },
            DisposeHttpClient = true,
            // So that stopping the service is not logged as a failure.
            ThrowOperationCanceledOnCancellation = true,
        });
        _client = new PubSub.PubSubClient(_channel);
    }

    // Without a replay ID the stream starts at the earliest event that Salesforce still keeps.
    public async IAsyncEnumerable<FetchResponse> SubscribeAsync(
        byte[]? replayId, [EnumeratorCancellation] CancellationToken cancel)
    {
        // The most that Salesforce allows in one request.
        const int batch = 100;

        using var call = _client.Subscribe(await HeadersAsync(cancel), cancellationToken: cancel);
        var request = new FetchRequest { TopicName = Topic, NumRequested = batch, ReplayPreset = ReplayPreset.Earliest };
        if (replayId is not null)
        {
            request.ReplayPreset = ReplayPreset.Custom;
            request.ReplayId = Google.Protobuf.ByteString.CopyFrom(replayId);
        }
        await call.RequestStream.WriteAsync(request, cancel);

        while (await call.ResponseStream.MoveNext(cancel))
        {
            var response = call.ResponseStream.Current;
            yield return response;
            // Reached after the caller has handled the events, so no more arrive than it can take.
            if (response.PendingNumRequested == 0)
                await call.RequestStream.WriteAsync(
                    new FetchRequest { TopicName = Topic, NumRequested = batch }, cancel);
        }
    }

    // A schema ID always means the same schema, so each one is asked for once.
    public async Task<Avro.Schema> GetSchemaAsync(string schemaId, CancellationToken cancel)
    {
        if (!_schemas.TryGetValue(schemaId, out var schema))
        {
            var info = await _client.GetSchemaAsync(
                new SchemaRequest { SchemaId = schemaId }, await HeadersAsync(cancel), cancellationToken: cancel);
            _schemas[schemaId] = schema = Avro.Schema.Parse(info.SchemaJson);
        }
        return schema;
    }

    public void Dispose() => _channel.Dispose();

    private async Task<Metadata> HeadersAsync(CancellationToken cancel)
    {
        var session = await _salesforce.GetSessionAsync(cancel);
        return new Metadata
        {
            { "accesstoken", session.AccessToken },
            { "instanceurl", session.InstanceUrl },
            { "tenantid", session.OrgId },
        };
    }
}
