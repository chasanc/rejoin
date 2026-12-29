using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Outbound;

namespace Rejoin.Tests;

// A database per test. It starts with one member and two certifications from a full copy.
[Trait("Category", "Database")]
public class OutboundWorkerTests(SqlServerFixture server) : IAsyncLifetime
{
    private readonly DatabaseFixture _database = new(server);
    private readonly FakeSalesforce _salesforce = new();
    private readonly ManualTime _time = new();
    private readonly OutboundStatus _status = new();
    private ServiceProvider _services = null!;
    private OutboundWorker _worker = null!;

    private static readonly string First = Invented.Certification(1, 1).Id;
    private static readonly string Second = Invented.Certification(2, 1).Id;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _salesforce.Contacts.Add(Invented.Contact(1));
        _salesforce.Certifications.AddRange(
            [Invented.Certification(1, member: 1), Invented.Certification(2, member: 1)]);
        await _database.InitializeAsync();
        await using (var db = _database.CreateContext())
        {
            await FullCopy.RunAsync(_salesforce.CreateClient(), db, Cancel);
        }
        _services = new ServiceCollection().AddScoped(_ => _database.CreateContext()).BuildServiceProvider();
        _worker = new OutboundWorker(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _salesforce.CreateClient(),
            _time,
            _status,
            NullLogger<OutboundWorker>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _worker.StopAsync(CancellationToken.None);
        await _services.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task The_update_has_exactly_the_three_sql_owned_fields()
    {
        await Edit(First, "Status = N'Revoked', CreditHours = 7.5, ExpiresOn = '2031-02-03'");
        await Send();
        await Edit(First, "Status = NULL, CreditHours = NULL, ExpiresOn = NULL");
        await Send();

        Assert.Equal(
            [
                (First, """{"Status__c":"Revoked","Credit_Hours__c":7.5,"Expires_On__c":"2031-02-03"}"""),
                (First, """{"Status__c":null,"Credit_Hours__c":null,"Expires_On__c":null}"""),
            ],
            _salesforce.Updates);
        Assert.All(await Rows(), o => Assert.Equal(("Sent", 1), (o.State, o.Attempts)));
    }

    [Fact]
    public async Task Several_edits_of_one_certification_are_sent_as_one_update()
    {
        await Edit(First, "Status = N'Revoked'");
        await Edit(First, "CreditHours = 1");

        await Send();
        await Send();

        Assert.Single(_salesforce.Updates);
        Assert.Equal(["Sent", "Sent"], (await Rows()).Select(o => o.State));
    }

    [Fact]
    public async Task An_edit_made_while_the_previous_one_is_being_sent_stays_waiting()
    {
        await Edit(First, "Status = N'Revoked'");
        _salesforce.OnUpdate = id =>
        {
            _salesforce.OnUpdate = _ => null;
            using var db = _database.CreateContext();
            db.Database.ExecuteSql($"UPDATE Certifications SET Status = N'Expired' WHERE SalesforceId = {id}");
            return null;
        };

        await Send();

        Assert.Equal(["Sent", "Pending"], (await Rows()).Select(o => o.State));

        await Send();

        Assert.Equal(["Sent", "Sent"], (await Rows()).Select(o => o.State));
        Assert.Equal(2, _salesforce.Updates.Count);
        Assert.Contains("\"Status__c\":\"Expired\"", _salesforce.Updates[1].Body);
    }

    [Theory]
    [InlineData("timeout", "timeout")]
    [InlineData("network", "Salesforce cannot be reached")]
    [InlineData("429", "HTTP 429")]
    [InlineData("503", "SERVER_UNAVAILABLE: Invented: SERVER_UNAVAILABLE")]
    [InlineData("limit", "REQUEST_LIMIT_EXCEEDED: Invented: REQUEST_LIMIT_EXCEEDED")]
    [InlineData("lock", "UNABLE_TO_LOCK_ROW: Invented: UNABLE_TO_LOCK_ROW")]
    public async Task A_temporary_failure_is_tried_again_with_a_growing_delay(string failure, string reason)
    {
        _salesforce.OnUpdate = _ => failure switch
        {
            "timeout" => throw new TaskCanceledException(),
            "network" => throw new HttpRequestException("Invented break"),
            "429" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            "503" => FakeSalesforce.Error(HttpStatusCode.ServiceUnavailable, "SERVER_UNAVAILABLE"),
            "limit" => FakeSalesforce.Error(HttpStatusCode.Forbidden, "REQUEST_LIMIT_EXCEEDED"),
            _ => FakeSalesforce.Error(HttpStatusCode.BadRequest, "UNABLE_TO_LOCK_ROW"),
        };
        await Edit(First, "Status = N'Revoked'");

        var attempts = 0;
        foreach (var seconds in new[] { 5, 10, 20, 40, 80, 160, 300, 300 })
        {
            await Send();
            attempts++;

            var row = Assert.Single(await Rows());
            Assert.Equal(("Pending", attempts, reason), (row.State, row.Attempts, row.LastError));
            Assert.Equal(_time.Now.AddSeconds(seconds), row.NextAttemptAt);

            // Not due yet, so nothing is sent.
            _time.Now = _time.Now.AddSeconds(seconds - 1);
            await Send();
            Assert.Equal(attempts, _salesforce.Updates.Count);
            _time.Now = _time.Now.AddSeconds(1);
        }

        _salesforce.OnUpdate = _ => null;
        await Send();

        var sent = Assert.Single(await Rows());
        Assert.Equal(("Sent", (string?)null), (sent.State, sent.LastError));
    }

    [Fact]
    public async Task An_expired_token_is_renewed_once()
    {
        await Edit(First, "Status = N'Revoked'");
        // The one client that the worker uses logs in first, and then its token is refused.
        _salesforce.Rejections = 1;

        await Send();

        Assert.Equal("Sent", Assert.Single(await Rows()).State);
        Assert.Equal(["invented-token-2", "invented-token-3"], _salesforce.QueryTokens.TakeLast(2));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "INVALID_OR_NULL_FOR_RESTRICTED_PICKLIST")]
    [InlineData(HttpStatusCode.Unauthorized, "INVALID_SESSION_ID")]
    [InlineData(HttpStatusCode.NotFound, "ENTITY_IS_DELETED")]
    public async Task A_rejection_is_failed_and_does_not_hold_up_others(HttpStatusCode status, string code)
    {
        _salesforce.OnUpdate = id => id == First ? FakeSalesforce.Error(status, code) : null;
        await Edit(First, "Status = N'Bogus'");
        await Edit(Second, "Status = N'Revoked'");

        await Send();
        await Send();

        var rows = await Rows();
        Assert.Equal(("Failed", $"{code}: Invented: {code}"), (rows[0].State, rows[0].LastError));
        Assert.Equal("Sent", rows[1].State);
        // A failed row is not sent again by itself. A 401 is sent twice, with the old and the new token.
        Assert.Equal(status == HttpStatusCode.Unauthorized ? 2 : 1, _salesforce.Updates.Count(u => u.Id == First));
    }

    [Fact]
    public async Task A_certification_that_waits_does_not_hold_up_others()
    {
        _salesforce.OnUpdate = id => id == First ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : null;
        await Edit(First, "Status = N'Revoked'");
        await Send();

        await Edit(Second, "Status = N'Revoked'");
        await Send();

        Assert.Equal(["Pending", "Sent"], (await Rows()).Select(o => o.State));
    }

    [Fact]
    public async Task A_correction_that_arrives_ends_the_older_failure_too()
    {
        _salesforce.OnUpdate = _ => FakeSalesforce.Error(HttpStatusCode.BadRequest, "INVALID_FIELD");
        await Edit(First, "Status = N'Bogus'");
        await Send();
        _salesforce.OnUpdate = _ => null;

        await Edit(First, "Status = N'Revoked'");
        await Send();

        Assert.All(await Rows(), o => Assert.Equal(("Sent", (string?)null), (o.State, o.LastError)));
    }

    [Fact]
    public async Task Retry_failed_sends_a_failed_update_again()
    {
        _salesforce.OnUpdate = _ => FakeSalesforce.Error(HttpStatusCode.BadRequest, "INVALID_FIELD");
        await Edit(First, "Status = N'Revoked'");
        await Send();
        _salesforce.OnUpdate = _ => null;

        await using (var db = _database.CreateContext())
        {
            Assert.Equal(1, await RetryFailedCommand.RunAsync(db, Cancel));
        }
        await Send();

        Assert.Equal("Sent", Assert.Single(await Rows()).State);
        Assert.Equal(2, _salesforce.Updates.Count);
    }

    [Fact]
    public async Task A_deleted_certification_is_failed_and_sent_only_after_a_restore()
    {
        await Edit(First, "Status = N'Revoked'");
        await Edit(First, "IsDeleted = 1");

        await Send();

        var row = Assert.Single(await Rows());
        Assert.Equal(("Failed", "deleted in Salesforce"), (row.State, row.LastError));
        Assert.Empty(_salesforce.Updates);

        await Edit(First, "IsDeleted = 0");
        await using (var db = _database.CreateContext())
        {
            await RetryFailedCommand.RunAsync(db, Cancel);
        }
        await Send();

        Assert.Equal("Sent", Assert.Single(await Rows()).State);
        Assert.Single(_salesforce.Updates);
    }

    [Fact]
    public async Task A_crash_after_the_update_and_before_marking_sends_the_same_again()
    {
        await Edit(First, "Status = N'Revoked'");
        using var crash = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        _salesforce.OnUpdate = _ =>
        {
            crash.Cancel();
            return null;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _worker.SendDueAsync(crash.Token));
        Assert.Equal("Pending", Assert.Single(await Rows()).State);

        _salesforce.OnUpdate = _ => null;
        await Send();

        Assert.Equal("Sent", Assert.Single(await Rows()).State);
        Assert.Equal(_salesforce.Updates[0], _salesforce.Updates[1]);
    }

    [Fact]
    public async Task A_failed_login_marks_no_update_as_failed()
    {
        await Edit(First, "Status = N'Revoked'");
        _salesforce.RefuseLogin = true;

        await Assert.ThrowsAnyAsync<HttpRequestException>(Send);

        var row = Assert.Single(await Rows());
        Assert.Equal(("Pending", 0), (row.State, row.Attempts));
    }

    // The usual case after quiet hours: the token has expired, and the login for a new one is refused.
    [Fact]
    public async Task A_refused_new_login_leaves_the_updates_waiting()
    {
        await Edit(Second, "Status = N'Revoked'");
        await Send();
        await Edit(First, "Status = N'Revoked'");
        await Edit(Second, "Status = N'Expired'");
        _salesforce.Rejections = 1;
        _salesforce.RefuseLogin = true;

        await _worker.StartAsync(Cancel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (_time.Delays.Count == 0)
            await Task.Delay(20, limit.Token);

        Assert.Equal(
            [("Sent", 1), ("Pending", 0), ("Pending", 0)],
            (await Rows()).Select(o => (o.State, o.Attempts)));
        Assert.Equal(OutboundPhase.Waiting, _status.Current.Phase);
        Assert.Equal("Salesforce returned 400, invalid_client", _status.Current.Reason);

        _salesforce.RefuseLogin = false;
        await Send();

        Assert.All(await Rows(), o => Assert.Equal("Sent", o.State));
    }

    [Fact]
    public async Task The_running_worker_sends_by_itself_and_looks_every_2_seconds()
    {
        await Edit(First, "Status = N'Revoked'");

        await _worker.StartAsync(Cancel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (_time.Delays.Count == 0)
            await Task.Delay(20, limit.Token);

        Assert.Equal("Sent", Assert.Single(await Rows()).State);
        Assert.Equal(TimeSpan.FromSeconds(2), _time.Delays.First());
        Assert.Equal(OutboundPhase.Watching, _status.Current.Phase);
    }

    private Task Send() => _worker.SendDueAsync(Cancel);

    private async Task Edit(string id, string set)
    {
        await using var db = _database.CreateContext();
        // Both parts come from the test itself.
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"UPDATE Certifications SET {set} WHERE SalesforceId = '{id}'", Cancel);
#pragma warning restore EF1002
    }

    private async Task<List<Outbox>> Rows()
    {
        await using var db = _database.CreateContext();
        return await db.Outboxes.OrderBy(o => o.Id).ToListAsync(Cancel);
    }

    // The clock moves only when a test moves it. The worker's own waits are recorded and never end.
    private sealed class ManualTime : TimeProvider
    {
        public DateTime Now { get; set; } = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        public System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Delays { get; } = new();

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Enqueue(dueTime);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }
}

public class CommandTests
{
    [Fact]
    public void A_mistyped_command_exits_with_an_error_and_starts_nothing() =>
        Assert.Equal(2, typeof(OutboundWorker).Assembly.EntryPoint!.Invoke(null, [new[] { "compar" }]));
}
