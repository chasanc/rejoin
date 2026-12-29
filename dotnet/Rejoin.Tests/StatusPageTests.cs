using Grpc.Core;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Outbound;
using Rejoin.Pages;

namespace Rejoin.Tests;

// A database per test.
[Trait("Category", "Database")]
public class StatusPageTests(SqlServerFixture server) : IAsyncLifetime
{
    private readonly DatabaseFixture _database = new(server);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _database.InitializeAsync();

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task An_empty_database_shows_no_changes()
    {
        var page = await Read();

        Assert.True(page.DatabaseRead);
        Assert.Equal(0, page.Members);
        Assert.Equal(0, page.Certifications);
        Assert.Empty(page.Changes);
    }

    [Fact]
    public async Task The_newest_20_changes_come_first_with_their_delay_and_only_live_rows_are_counted()
    {
        await using (var db = _database.CreateContext())
        {
            db.Members.AddRange(Member(1, deleted: false), Member(2, deleted: true));
            for (var i = 1; i <= 25; i++)
            {
                db.ChangeLogs.Add(new ChangeLog
                {
                    ReplayId = [(byte)i],
                    RecordId = Invented.Contact(1).Id,
                    Entity = "Contact",
                    ChangeType = "UPDATE",
                    ChangedFields = "Email",
                    CommittedAt = TestEvents.Committed,
                    AppliedAt = TestEvents.Committed.AddSeconds(i),
                });
                // One at a time, so that the IDs follow the order of applying.
                await db.SaveChangesAsync(Cancel);
            }
        }

        var page = await Read();

        Assert.Equal(1, page.Members);
        Assert.Equal(Enumerable.Range(6, 20).Reverse(), page.Changes.Select(c => (int)c.ReplayId[0]));
        Assert.Equal("25.0 s", IndexModel.Delay(page.Changes[0]));
    }

    [Fact]
    public async Task Waiting_and_failed_updates_show_the_certification_number_and_the_error_code_only()
    {
        await using (var db = _database.CreateContext())
        {
            db.Members.Add(Member(1, deleted: false));
            var certification = RowMapper.Apply(Invented.Certification(1, member: 1), null);
            db.Certifications.Add(certification);
            db.Outboxes.AddRange(
                new Outbox { Certification = certification },
                new Outbox { Certification = certification, State = "Sent" },
                new Outbox
                {
                    Certification = certification,
                    State = "Failed",
                    LastError = "INVALID_FIELD: bad value: Invented",
                });
            await db.SaveChangesAsync(Cancel);
        }

        var page = await Read();

        Assert.Equal((1, 1), (page.Waiting, page.Failed));
        Assert.Equal([("CERT-00001", "INVALID_FIELD")], page.Failures);
    }

    private async Task<IndexModel> Read()
    {
        await using var db = _database.CreateContext();
        var page = new IndexModel(db, new InboundStatus(), new OutboundStatus(), NullLogger<IndexModel>.Instance);
        await page.OnGetAsync(Cancel);
        return page;
    }

    private static Member Member(int number, bool deleted) => new()
    {
        SalesforceId = Invented.Contact(number).Id,
        LastName = "Example",
        SalesforceModifiedAt = TestEvents.Committed,
        IsDeleted = deleted,
    };
}

// No database is needed for these.
public class StatusPageFailureTests
{
    [Fact]
    public async Task The_page_opens_when_sql_server_cannot_be_read()
    {
        // Port 1 has no server.
        var options = new DbContextOptionsBuilder<RejoinDbContext>()
            .UseSqlServer(new SqlConnectionStringBuilder
            {
                DataSource = "127.0.0.1,1",
                UserID = "invented",
                Password = "invented",
                ConnectTimeout = 1,
            }.ConnectionString)
            .Options;
        await using var db = new RejoinDbContext(options);
        var page = new IndexModel(db, new InboundStatus(), new OutboundStatus(), NullLogger<IndexModel>.Instance);

        await page.OnGetAsync(TestContext.Current.CancellationToken);

        Assert.False(page.DatabaseRead);
    }

    [Fact]
    public void A_reason_on_the_page_never_repeats_a_message_that_can_name_the_org()
    {
        const string host = "invented.my.salesforce.example";

        Exception[] errors =
        [
            new RpcException(new Status(StatusCode.Unavailable, $"Cannot connect to {host}")),
            new HttpRequestException(HttpRequestError.NameResolutionError, $"No such host ({host}:443)"),
            new HttpRequestException($"Salesforce returned 400, invalid_grant: not for {host}", null, System.Net.HttpStatusCode.BadRequest),
            new InvalidDataException($"Cannot decode a change event: {host}", new FormatException(host)),
            new InvalidOperationException(host),
        ];

        Assert.Equal(
            [
                "gRPC Unavailable",
                "Salesforce cannot be reached (NameResolutionError)",
                "Salesforce returned 400, invalid_grant",
                "Cannot decode a change event (FormatException)",
                "InvalidOperationException",
            ],
            errors.Select(InboundStatus.ShortReason));
    }
}
