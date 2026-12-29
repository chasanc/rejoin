using System.Collections.Concurrent;
using System.Net;
using Eventbus.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Salesforce;

namespace Rejoin.Tests;

// The worker against a Pub/Sub API that runs inside the test.
[Trait("Category", "Database")]
public class InboundStreamTests(SqlServerFixture server) : IAsyncLifetime
{
    private readonly DatabaseFixture _database = new(server);
    private readonly FakeSalesforce _salesforce = new();
    private readonly FakePubSub _pubSub = new();
    private readonly InboundStatus _status = new();
    private readonly FastTime _time = new();
    private readonly List<IDisposable> _disposables = [];
    private readonly List<InboundWorker> _workers = [];
    private WebApplication _app = null!;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _salesforce.Contacts.Add(Invented.Contact(1));
        await _database.InitializeAsync();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(_pubSub);
        _app = builder.Build();
        _app.MapGrpcService<FakePubSub>();
        await _app.StartAsync(Cancel);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
            await worker.StopAsync(CancellationToken.None);
        _disposables.ForEach(d => d.Dispose());
        await _app.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task The_first_start_copies_everything_and_the_next_one_continues()
    {
        _pubSub.Scripts.Enqueue((_, stream) => stream.WriteAsync(Events(Email(1, "new@example.com"))));
        var worker = Start();
        await UntilReplayId(1);

        var first = _pubSub.Subscriptions.First().Request;
        Assert.Equal(ReplayPreset.Earliest, first.ReplayPreset);
        Assert.Equal("/data/ChangeEvents", first.TopicName);
        Assert.Equal(100, first.NumRequested);
        Assert.Equal("new@example.com", await StoredEmail());
        Assert.Equal(InboundPhase.Reading, _status.Current.Phase);
        Assert.NotNull(_status.Current.LastAnswer);
        await worker.StopAsync(Cancel);
        var queries = _salesforce.QueryTokens.Count;
        Assert.Equal(2, queries);

        Start();
        await Until(() => _pubSub.Subscriptions.Count == 2);

        var second = _pubSub.Subscriptions.Last().Request;
        Assert.Equal(ReplayPreset.Custom, second.ReplayPreset);
        Assert.Equal([1], second.ReplayId.ToByteArray());
        Assert.Equal(queries, _salesforce.QueryTokens.Count);
    }

    [Fact]
    public async Task An_empty_response_saves_the_latest_replay_id_and_more_events_are_asked_for()
    {
        var refill = new TaskCompletionSource<FetchRequest>();
        _pubSub.Scripts.Enqueue(async (requests, stream) =>
        {
            await stream.WriteAsync(new FetchResponse { LatestReplayId = Id(7), PendingNumRequested = 0 });
            await requests.MoveNext(Cancel);
            refill.SetResult(requests.Current);
        });

        Start();

        await UntilReplayId(7);
        Assert.Equal(100, (await refill.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel)).NumRequested);
    }

    [Fact]
    public async Task A_broken_connection_continues_from_the_saved_replay_id()
    {
        _pubSub.Scripts.Enqueue(async (_, stream) =>
        {
            await stream.WriteAsync(Events(Email(1, "new@example.com")));
            throw new RpcException(new Status(StatusCode.Unavailable, "Invented break"));
        });

        InboundState? waiting = null;
        _time.Waiting = () => waiting = _status.Current;
        var before = DateTime.UtcNow;

        Start();
        await Until(() => _pubSub.Subscriptions.Count == 2);

        Assert.Equal(InboundPhase.Waiting, waiting!.Phase);
        Assert.Equal("gRPC Unavailable", waiting.Reason);
        Assert.InRange(waiting.NextTry!.Value, before.AddSeconds(5), DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(InboundPhase.Reading, _status.Current.Phase);
        Assert.Null(_status.Current.Reason);

        var again = _pubSub.Subscriptions.Last();
        Assert.Equal(ReplayPreset.Custom, again.Request.ReplayPreset);
        Assert.Equal([1], again.Request.ReplayId.ToByteArray());
        Assert.Equal("invented-token-1", again.Token);
        Assert.Equal([TimeSpan.FromSeconds(5)], _time.Delays);
    }

    [Fact]
    public async Task A_refused_token_is_replaced()
    {
        _pubSub.Scripts.Enqueue((_, _) =>
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invented expiry")));

        Start();
        await Until(() => _pubSub.Subscriptions.Count == 2);

        Assert.Equal(["invented-token-1", "invented-token-2"], _pubSub.Subscriptions.Select(s => s.Token));
    }

    [Fact]
    public async Task An_event_that_cannot_be_decoded_stops_the_worker()
    {
        var broken = Email(2, "broken@example.com");
        broken.Event.Payload = ByteString.CopyFrom(0xFF);
        _pubSub.Scripts.Enqueue((_, stream) =>
            stream.WriteAsync(Events(Email(1, "new@example.com"), broken, Email(3, "later@example.com"))));

        var worker = Start();
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
        Assert.Equal("new@example.com", await StoredEmail());
        await UntilReplayId(1);
        Assert.Single(_pubSub.Subscriptions);
        Assert.Equal(InboundPhase.Stopped, _status.Current.Phase);
        Assert.StartsWith("Cannot decode a change event (", _status.Current.Reason);
    }

    private InboundWorker Start()
    {
        var salesforce = _salesforce.CreateClient();
        var pubSub = new PubSubClient(salesforce, _app.Urls.First());
        var services = new ServiceCollection().AddScoped(_ => _database.CreateContext()).BuildServiceProvider();
        var worker = new InboundWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            salesforce,
            pubSub,
            _time,
            _status,
            NullLogger<InboundWorker>.Instance);
        _disposables.AddRange([pubSub, services]);
        _workers.Add(worker);
        _ = worker.StartAsync(Cancel);
        return worker;
    }

    private static ConsumerEvent Email(byte replayId, string email) => new()
    {
        ReplayId = Id(replayId),
        Event = new ProducerEvent
        {
            SchemaId = "ContactChangeEvent",
            Payload = ByteString.CopyFrom(TestEvents.Encode(
                TestEvents.Contact, "UPDATE", [Invented.Contact(1).Id],
                new() { ["Email"] = email }, changed: ["0x1000"])),
        },
    };

    private static FetchResponse Events(params ConsumerEvent[] events) =>
        new() { Events = { events }, LatestReplayId = events[^1].ReplayId, PendingNumRequested = 100 - events.Length };

    private static ByteString Id(byte replayId) => ByteString.CopyFrom(replayId);

    private async Task UntilReplayId(byte expected)
    {
        await Until(async () =>
        {
            await using var db = _database.CreateContext();
            return (await db.StreamStates.SingleOrDefaultAsync(Cancel))?.ReplayId is [var id] && id == expected;
        });
    }

    private async Task<string?> StoredEmail()
    {
        await using var db = _database.CreateContext();
        return (await db.Members.SingleAsync(Cancel)).Email;
    }

    private static Task Until(Func<bool> done) => Until(() => Task.FromResult(done()));

    private static async Task Until(Func<Task<bool>> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await done())
            await Task.Delay(20, limit.Token);
    }

    // The worker's waits pass at once, and what it asked for is kept.
    private sealed class FastTime : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> Delays { get; } = new();

        public Action? Waiting { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Enqueue(dueTime);
            Waiting?.Invoke();
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(20), period);
        }
    }
}

// Each subscription runs the next script, then stays open and silent.
public sealed class FakePubSub : PubSub.PubSubBase
{
    public ConcurrentQueue<Func<IAsyncStreamReader<FetchRequest>, IServerStreamWriter<FetchResponse>, Task>> Scripts
    {
        get;
    } = new();

    public ConcurrentQueue<(FetchRequest Request, string Token)> Subscriptions { get; } = new();

    public override async Task Subscribe(
        IAsyncStreamReader<FetchRequest> requestStream,
        IServerStreamWriter<FetchResponse> responseStream,
        ServerCallContext context)
    {
        await requestStream.MoveNext(context.CancellationToken);
        Subscriptions.Enqueue((requestStream.Current, context.RequestHeaders.GetValue("accesstoken")!));
        if (Scripts.TryDequeue(out var script))
            await script(requestStream, responseStream);
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
    }

    // The schema ID in the tests is the name of the saved schema file.
    public override Task<SchemaInfo> GetSchema(SchemaRequest request, ServerCallContext context) =>
        Task.FromResult(new SchemaInfo { SchemaId = request.SchemaId, SchemaJson = TestEvents.SchemaJson(request.SchemaId) });
}
