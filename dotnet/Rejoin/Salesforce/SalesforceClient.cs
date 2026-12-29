using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rejoin.Salesforce;

public sealed record SalesforceSession(string AccessToken, string InstanceUrl, string OrgId)
{
    // A record prints all its properties by default, which would put the token in a log.
    public override string ToString() => nameof(SalesforceSession);
}

// A refused login says nothing about the record that was being read or sent.
public sealed class SalesforceLoginException(string message, HttpStatusCode? status)
    : HttpRequestException(message, null, status);

public sealed class SalesforceClient(HttpClient http, string loginUrl, string clientId, string clientSecret)
{
    // The same as sourceApiVersion in sfdx-project.json.
    private const string ApiVersion = "68.0";

    private const string ContactQuery =
        "SELECT Id, FirstName, LastName, Email, MailingCountry, SystemModstamp FROM Contact";

    private const string CertificationQuery =
        "SELECT Id, Name, Member__c, Certificate_Type__c, Issued_On__c, Status__c, Credit_Hours__c, " +
        "Expires_On__c, SystemModstamp FROM Certification__c";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SalesforceTimeConverter() },
    };

    // Where a failed request keeps Salesforce's "code: message" in its exception.
    public const string ErrorKey = "SalesforceError";

    private SalesforceSession? _session;

    public async Task<SalesforceSession> GetSessionAsync(CancellationToken cancel) =>
        _session ??= await LogInAsync(cancel);

    // For a token that was refused somewhere else than in a REST call.
    public void ForgetSession() => _session = null;

    public Task<List<SalesforceContact>> GetContactsAsync(CancellationToken cancel) =>
        QueryAsync<SalesforceContact>(ContactQuery, cancel);

    public Task<List<SalesforceCertification>> GetCertificationsAsync(CancellationToken cancel) =>
        QueryAsync<SalesforceCertification>(CertificationQuery, cancel);

    // Null when the record is gone. A query also leaves out the recycle bin.
    public async Task<SalesforceContact?> GetContactAsync(string id, CancellationToken cancel) =>
        (await QueryAsync<SalesforceContact>($"{ContactQuery} WHERE Id = '{id}'", cancel)).SingleOrDefault();

    public async Task<SalesforceCertification?> GetCertificationAsync(string id, CancellationToken cancel) =>
        (await QueryAsync<SalesforceCertification>($"{CertificationQuery} WHERE Id = '{id}'", cancel))
        .SingleOrDefault();

    // Only the fields that SQL Server owns. A null is sent, because a field left out keeps its old value.
    public async Task UpdateCertificationAsync(
        string id, string? status, decimal? creditHours, DateOnly? expiresOn, CancellationToken cancel)
    {
        var fields = new { Status__c = status, Credit_Hours__c = creditHours, Expires_On__c = expiresOn };
        using var response = await RequestAsync(
            HttpMethod.Patch, $"/services/data/v{ApiVersion}/sobjects/Certification__c/{id}", fields, cancel);
    }

    private async Task<List<T>> QueryAsync<T>(string soql, CancellationToken cancel)
    {
        var records = new List<T>();
        var path = $"/services/data/v{ApiVersion}/query?q={Uri.EscapeDataString(soql)}";
        while (path is not null)
        {
            using var response = await RequestAsync(HttpMethod.Get, path, null, cancel);
            var page = (await response.Content.ReadFromJsonAsync<QueryPage<T>>(Json, cancel))!;
            records.AddRange(page.Records);
            path = page.NextRecordsUrl;
        }
        return records;
    }

    private async Task<HttpResponseMessage> RequestAsync(
        HttpMethod method, string path, object? body, CancellationToken cancel)
    {
        var response = await SendAsync(method, path, body, cancel);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            _session = null;
            response = await SendAsync(method, path, body, cancel);
        }
        await ThrowIfFailedAsync(response, cancel);
        return response;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken cancel)
    {
        var session = await GetSessionAsync(cancel);
        using var request = new HttpRequestMessage(method, session.InstanceUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        // The default options keep the field names as they are written, the web ones would change their case.
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonSerializerOptions.Default);
        return await http.SendAsync(request, cancel);
    }

    private async Task<SalesforceSession> LogInAsync(CancellationToken cancel)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        });
        using var response = await http.PostAsync(loginUrl.TrimEnd('/') + "/services/oauth2/token", form, cancel);
        try
        {
            await ThrowIfFailedAsync(response, cancel);
        }
        catch (HttpRequestException refused)
        {
            throw new SalesforceLoginException(refused.Message, refused.StatusCode);
        }
        var token = (await response.Content.ReadFromJsonAsync<TokenResponse>(Json, cancel))!;
        // The id URL ends in /<org ID>/<user ID>.
        return new SalesforceSession(token.access_token, token.instance_url, token.id.Split('/')[^2]);
    }

    // Only Salesforce's error code and message go into the error, never anything that was sent.
    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        if (response.IsSuccessStatusCode)
            return;

        string? detail = null;
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
            // The REST API sends a list of errors, the token endpoint sends a single object.
            var (error, code, message) = body.RootElement.ValueKind == JsonValueKind.Array
                ? (body.RootElement[0], "errorCode", "message")
                : (body.RootElement, "error", "error_description");
            detail = $"{error.GetProperty(code)}: {error.GetProperty(message)}";
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            // Not a Salesforce error body, for example a proxy's HTML page: the status has to do.
        }

        var failure = new HttpRequestException(
            $"Salesforce returned {(int)response.StatusCode}, {detail ?? "no error details"}",
            null,
            response.StatusCode);
        failure.Data[ErrorKey] = detail;
        throw failure;
    }

    private sealed record TokenResponse(string access_token, string instance_url, string id);

    private sealed record QueryPage<T>(List<T> Records, string? NextRecordsUrl);

    // Salesforce writes the offset as +0000, which the built-in JSON reader rejects.
    private sealed class SalesforceTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture).UtcDateTime;

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}
