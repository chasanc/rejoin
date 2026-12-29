using System.Net;
using Rejoin.Salesforce;

namespace Rejoin.Tests;

public class SalesforceClientTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task All_pages_are_read_with_one_token()
    {
        var fake = new FakeSalesforce { PageSize = 2 };
        fake.Contacts.AddRange(Enumerable.Range(1, 5).Select(Invented.Contact));
        var client = fake.CreateClient();

        var contacts = await client.GetContactsAsync(Cancel);

        Assert.Equal(fake.Contacts, contacts);
        Assert.Equal(3, fake.QueryTokens.Count);
        Assert.Equal(1, fake.Logins);
        Assert.Equal("00D000000000001AAA", (await client.GetSessionAsync(Cancel)).OrgId);
    }

    [Fact]
    public async Task Salesforce_times_and_empty_fields_are_read()
    {
        var client = Client(request => request.Method == HttpMethod.Post
            ? FakeSalesforce.Token(1)
            : FakeSalesforce.Body("""
                {"done":true,"records":[{"attributes":{"type":"Certification__c"},"Id":"a00000000000001AAA",
                 "Name":"CERT-00001","Member__c":"003000000000001AAA","Certificate_Type__c":"Gold",
                 "Issued_On__c":"2025-03-04","Status__c":null,"Credit_Hours__c":12.0,"Expires_On__c":null,
                 "SystemModstamp":"2026-01-02T03:04:05.000+0000"}]}
                """));

        var record = Assert.Single(await client.GetCertificationsAsync(Cancel));

        Assert.Equal(Invented.Modified, record.SystemModstamp);
        Assert.Equal(DateTimeKind.Utc, record.SystemModstamp.Kind);
        Assert.Equal(new DateOnly(2025, 3, 4), record.Issued_On__c);
        Assert.Equal(12m, record.Credit_Hours__c);
        Assert.Null(record.Status__c);
        Assert.Null(record.Expires_On__c);
    }

    [Fact]
    public async Task A_rejected_token_is_renewed_once()
    {
        var fake = new FakeSalesforce { Rejections = 1 };
        fake.Contacts.Add(Invented.Contact(1));

        Assert.Single(await fake.CreateClient().GetContactsAsync(Cancel));
        Assert.Equal(["invented-token-1", "invented-token-2"], fake.QueryTokens);
    }

    [Fact]
    public async Task A_second_rejection_fails_without_leaking_the_token_or_secret()
    {
        var fake = new FakeSalesforce { Rejections = 2 };

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fake.CreateClient().GetContactsAsync(Cancel));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Equal("Salesforce returned 401, INVALID_SESSION_ID: Session expired or invalid", error.Message);
        Assert.Equal(2, fake.QueryTokens.Count);
        Assert.DoesNotContain("invented-token", error.ToString());
        Assert.DoesNotContain(FakeSalesforce.Secret, error.ToString());
    }

    [Fact]
    public async Task A_refused_login_says_why_without_the_secret()
    {
        var client = Client(_ => FakeSalesforce.Body(
            """{"error":"invalid_client","error_description":"invalid client credentials"}""",
            HttpStatusCode.BadRequest));

        var error = await Assert.ThrowsAsync<SalesforceLoginException>(() => client.GetContactsAsync(Cancel));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Equal("Salesforce returned 400, invalid_client: invalid client credentials", error.Message);
        Assert.DoesNotContain(FakeSalesforce.Secret, error.ToString());
    }

    private static SalesforceClient Client(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(new HttpClient(new Answers(answer)), "https://login.example.test", "invented-client", FakeSalesforce.Secret);

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(answer(request));
    }
}
