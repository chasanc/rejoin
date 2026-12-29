using System.Net;
using System.Net.Http.Json;
using System.Text;
using Rejoin.Salesforce;

namespace Rejoin.Tests;

// Answers the token request, the queries and the updates. All IDs are invented.
public sealed class FakeSalesforce : HttpMessageHandler
{
    public const string Secret = "invented-secret";

    public List<SalesforceContact> Contacts { get; } = [];
    public List<SalesforceCertification> Certifications { get; } = [];
    public int PageSize { get; set; } = 100;
    public bool FailSecondPage { get; set; }

    // How many queries from now on are answered with 401.
    public int Rejections { get; set; }

    public bool RefuseLogin { get; set; }

    public int Logins { get; private set; }
    public List<string> QueryTokens { get; } = [];
    public List<string> RecordsFetched { get; } = [];

    // Every update that arrived, also the ones that were refused.
    public List<(string Id, string Body)> Updates { get; } = [];

    // Runs while an update is being sent. It can refuse it with an answer of its own, or throw.
    public Func<string, HttpResponseMessage?> OnUpdate { get; set; } = _ => null;

    public static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        Body($$"""[{"errorCode":"{{code}}","message":"Invented: {{code}}"}]""", status);

    public SalesforceClient CreateClient() =>
        new(new HttpClient(this), "https://login.example.test", "invented-client", Secret);

    public static HttpResponseMessage Body(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Token(int number) => Body($$"""
        {"access_token":"invented-token-{{number}}","instance_url":"https://org.example.test",
         "id":"https://login.example.test/id/00D000000000001AAA/005000000000001AAA"}
        """);

    // Runs while a query is being answered.
    public Action? OnQuery { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
        Task.FromResult(Answer(request));

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
        if (url == "/services/oauth2/token")
        {
            return RefuseLogin
                ? Body("""{"error":"invalid_client","error_description":"Invented refusal"}""", HttpStatusCode.BadRequest)
                : Token(++Logins);
        }

        QueryTokens.Add(request.Headers.Authorization!.Parameter!);
        OnQuery?.Invoke();
        if (Rejections > 0)
        {
            Rejections--;
            return Body("""[{"errorCode":"INVALID_SESSION_ID","message":"Session expired or invalid"}]""",
                HttpStatusCode.Unauthorized);
        }

        if (request.Method == HttpMethod.Patch)
        {
            var id = url.Split("/sobjects/Certification__c/")[1];
            Updates.Add((id, request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
            return OnUpdate(id) ?? new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (url.Split(" WHERE Id = ") is [var query, var quoted])
        {
            var id = quoted.Trim('\'');
            RecordsFetched.Add(id);
            return query.EndsWith("FROM Contact")
                ? Page(Contacts.Where(c => c.Id == id).ToList(), "Contact", 0)
                : Page(Certifications.Where(c => c.Id == id).ToList(), "Certification", 0);
        }

        // The path of a next page ends in <object>-<first record>.
        var next = url.Contains("/query/");
        var isContact = next ? url.Contains("/Contact-") : url.EndsWith("FROM Contact");
        var from = next ? int.Parse(url.Split('-')[^1]) : 0;
        if (next && FailSecondPage)
            return Body("""[{"errorCode":"UNKNOWN_EXCEPTION","message":"Invented failure"}]""",
                HttpStatusCode.InternalServerError);

        return isContact ? Page(Contacts, "Contact", from) : Page(Certifications, "Certification", from);
    }

    private HttpResponseMessage Page<T>(List<T> records, string name, int from)
    {
        var to = from + PageSize;
        return new HttpResponseMessage
        {
            Content = JsonContent.Create(new
            {
                nextRecordsUrl = to < records.Count ? $"/services/data/v68.0/query/{name}-{to}" : null,
                records = records.Skip(from).Take(PageSize),
            }),
        };
    }
}

public static class Invented
{
    public static readonly DateTime Modified = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    public static SalesforceContact Contact(int number) => new(
        $"003{number:D12}AAA", "Pat", $"Example{number}", $"pat{number}@example.com", "Norway", Modified);

    public static SalesforceCertification Certification(int number, int member) => new(
        $"a00{number:D12}AAA", $"CERT-{number:D5}", Contact(member).Id, "Gold", new DateOnly(2025, 3, 4),
        "Active", 12.5m, new DateOnly(2027, 3, 4), Modified);
}
