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
using Rejoin.Outbound;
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
    public async Task Changes_made_during_a_full_copy_arrive_with_the_events_after_it()
    {
        _salesforce.Certifications.AddRange(
            [Invented.Certification(1, member: 1), Invented.Certification(2, member: 1)]);
        var queries = 0;
        _salesforce.OnQuery = () =>
        {
            // The second query reads the contacts, so the certifications are already sent.
            if (++queries != 2)
                return;
            _salesforce.Certifications[0] = _salesforce.Certifications[0] with { Certificate_Type__c = "Silver" };
            _salesforce.Certifications.RemoveAt(1);
        };
        List<(string, bool)>? copied = null;
        _pubSub.Scripts.Enqueue(async (_, stream) =>
        {
            copied = await StoredCertifications();
            // Certificate_Type__c is field 7.
            await stream.WriteAsync(Events(
                CertificationChange(1, "UPDATE", 1, new() { ["Certificate_Type__c"] = "Silver" }, ["0x80"]),
                CertificationChange(2, "DELETE", 2)));
        });

        Start();
        await UntilReplayId(2);

        Assert.Equal([("Gold", false), ("Gold", false)], copied);
        Assert.Equal([("Silver", false), ("Gold", true)], await StoredCertifications());
        Assert.Equal(2, _salesforce.QueryTokens.Count);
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

    [Theory]
    [InlineData("GAP_OVERFLOW", "003*")]
    [InlineData("UPDATE", "003*")]
    public async Task Too_many_changes_copy_everything_and_reading_continues_behind_the_event(
        string changeType, string id)
    {
        await CopiedWithAWaitingEdit();
        _salesforce.Contacts.Add(Invented.Contact(2));
        _pubSub.Scripts.Enqueue((_, stream) =>
            stream.WriteAsync(Events(Change(6, changeType, id), Email(7, "after@example.com"))));
        var phases = new ConcurrentQueue<InboundPhase>();
        _salesforce.OnQuery = () => phases.Enqueue(_status.Current.Phase);

        Start();
        await UntilReplayId(7);

        Assert.Equal([InboundPhase.Copying, InboundPhase.Copying], phases);
        Assert.Equal("after@example.com", await StoredEmail());
        Assert.Single(_pubSub.Subscriptions);
        Assert.Equal(InboundPhase.Reading, _status.Current.Phase);
        await using var db = _database.CreateContext();
        Assert.Equal(2, await db.Members.CountAsync(Cancel));
        await AssertTheEditStillWaits();
    }

    [Fact]
    public async Task A_full_copy_that_fails_is_tried_again_from_the_same_replay_id()
    {
        await CopiedWithAWaitingEdit();
        _salesforce.Contacts.Add(Invented.Contact(2));
        _salesforce.PageSize = 1;
        _salesforce.FailSecondPage = true;
        for (var i = 0; i < 2; i++)
            _pubSub.Scripts.Enqueue((_, stream) => stream.WriteAsync(Events(Change(6, "GAP_OVERFLOW", "003*"))));
        byte[]? afterFailure = null;
        _time.Waiting = () =>
        {
            using var db = _database.CreateContext();
            afterFailure = db.StreamStates.Single().ReplayId;
            _salesforce.FailSecondPage = false;
        };

        Start();
        await UntilReplayId(6);

        Assert.Equal([5], afterFailure);
        Assert.Equal([5], _pubSub.Subscriptions.Last().Request.ReplayId.ToByteArray());
        Assert.Equal(2, _pubSub.Subscriptions.Count);
        await using var stored = _database.CreateContext();
        Assert.Equal(2, await stored.Members.CountAsync(Cancel));
    }

    [Fact]
    public async Task Too_many_changes_of_an_object_that_is_not_synced_only_move_the_position()
    {
        await CopiedWithAWaitingEdit();
        _pubSub.Scripts.Enqueue((_, stream) =>
            stream.WriteAsync(Events(Change(6, "GAP_OVERFLOW", "001*", entity: "Account"))));
        var queries = _salesforce.QueryTokens.Count;

        Start();
        await UntilReplayId(6);

        Assert.Equal(queries, _salesforce.QueryTokens.Count);
    }

    [Theory]
    [InlineData("sfdc.platform.eventbus.grpc.subscription.fetch.replayid.corrupted")]
    [InlineData("sfdc.platform.eventbus.grpc.subscription.fetch.replayid.validation.failed")]
    public async Task A_rejected_replay_id_is_cleared_and_everything_is_copied(string code)
    {
        await CopiedWithAWaitingEdit();
        _salesforce.Contacts[0] = _salesforce.Contacts[0] with { Email = "missed@example.com" };
        _pubSub.Scripts.Enqueue((_, _) => throw Refused(code));
        var saved = new ConcurrentQueue<byte[]?>();
        _salesforce.OnQuery = () =>
        {
            using var db = _database.CreateContext();
            saved.Enqueue(db.StreamStates.Single().ReplayId);
        };

        Start();
        await Until(() => _pubSub.Subscriptions.Count == 2);

        Assert.Equal([null, null], saved);
        var again = _pubSub.Subscriptions.Last().Request;
        Assert.Equal(ReplayPreset.Earliest, again.ReplayPreset);
        Assert.Empty(again.ReplayId);
        Assert.Equal("missed@example.com", await StoredEmail());
        await AssertTheEditStillWaits();
    }

    [Fact]
    public async Task A_rejection_without_a_saved_replay_id_reports_the_salesforce_error()
    {
        const string code = "sfdc.platform.eventbus.grpc.subscription.fetch.replayid.corrupted";
        _pubSub.Scripts.Enqueue((_, _) => throw Refused(code));
        InboundState? waiting = null;
        _time.Waiting = () => waiting = _status.Current;

        Start();
        await Until(() => _pubSub.Subscriptions.Count == 2);

        Assert.Equal($"gRPC InvalidArgument {code}", waiting!.Reason);
    }

    [Theory]
    [InlineData("sfdc.platform.eventbus.grpc.subscription.fetch.requested.events.invalid")]
    [InlineData(null)]
    public async Task Another_error_keeps_the_replay_id_and_copies_nothing(string? code)
    {
        await CopiedWithAWaitingEdit();
        _pubSub.Scripts.Enqueue((_, _) => throw Refused(code));
        var queries = _salesforce.QueryTokens.Count;

        Start();
        await Until(() => _pubSub.Subscriptions.Count == 2);

        var again = _pubSub.Subscriptions.Last().Request;
        Assert.Equal(ReplayPreset.Custom, again.ReplayPreset);
        Assert.Equal([5], again.ReplayId.ToByteArray());
        Assert.Equal(queries, _salesforce.QueryTokens.Count);
    }

    [Fact]
    public async Task An_unknown_change_type_stops_the_worker()
    {
        await CopiedWithAWaitingEdit();
        _pubSub.Scripts.Enqueue((_, stream) =>
            stream.WriteAsync(Events(Change(6, "SNAPSHOT", Invented.Contact(1).Id))));

        var worker = Start();
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        Assert.Equal(InboundPhase.Stopped, _status.Current.Phase);
        await UntilReplayId(5);
    }

    // Both sides have matched up to replay ID 5, and one SQL edit is not sent yet.
    private async Task CopiedWithAWaitingEdit()
    {
        _salesforce.Certifications.Add(Invented.Certification(1, member: 1));
        await using var db = _database.CreateContext();
        await FullCopy.RunAsync(_salesforce.CreateClient(), db, Cancel);
        await ChangeApplier.SaveReplayIdAsync(db, [5], Cancel);
        await db.Certifications.ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "Suspended"), Cancel);
    }

    private async Task AssertTheEditStillWaits()
    {
        await using var db = _database.CreateContext();
        Assert.Equal("Suspended", (await db.Certifications.SingleAsync(Cancel)).Status);
        Assert.Equal(OutboxState.Pending, (await db.Outboxes.SingleAsync(Cancel)).State);
    }

    private static RpcException Refused(string? code) => new(
        new Status(StatusCode.InvalidArgument, "Invented refusal"),
        code is null ? [] : new Metadata { { "error-code", code } });

    private static ConsumerEvent Change(byte replayId, string changeType, string id, string? entity = null) => new()
    {
        ReplayId = Id(replayId),
        Event = new ProducerEvent
        {
            SchemaId = "ContactChangeEvent",
            Payload = ByteString.CopyFrom(TestEvents.Encode(TestEvents.Contact, changeType, [id], entity: entity)),
        },
    };

    private static ConsumerEvent CertificationChange(
        byte replayId,
        string changeType,
        int number,
        Dictionary<string, object?>? fields = null,
        string[]? changed = null) => new()
    {
        ReplayId = Id(replayId),
        Event = new ProducerEvent
        {
            SchemaId = "Certification__ChangeEvent",
            Payload = ByteString.CopyFrom(TestEvents.Encode(
                TestEvents.Certification, changeType, [Invented.Certification(number, 1).Id], fields, changed)),
        },
    };

    private async Task<List<(string, bool)>> StoredCertifications()
    {
        await using var db = _database.CreateContext();
        var rows = await db.Certifications.OrderBy(c => c.SalesforceId).ToListAsync(Cancel);
        return rows.Select(c => (c.CertificateType, c.IsDeleted)).ToList();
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
        return (await db.Members.FindAsync([Invented.Contact(1).Id], Cancel))!.Email;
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
