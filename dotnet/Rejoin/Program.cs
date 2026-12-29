using DotNetEnv;
using DotNetEnv.Configuration;
using Microsoft.EntityFrameworkCore;
using Rejoin;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Outbound;
using Rejoin.Salesforce;

// A mistyped command must not start the service. Anything that starts with a dash is a setting.
if (args is [var first, ..] && !first.StartsWith('-') && args is not ["compare" or "retry-failed"])
{
    Console.Error.WriteLine("Unknown command. Known commands: compare, retry-failed. Without one the service starts.");
    return 2;
}

var builder = WebApplication.CreateBuilder(args);

// The content root is the project folder under `dotnet run`, from wherever it is called.
// NoClobber: a variable that is already set wins over the file.
builder.Configuration.AddDotNetEnv(
    Path.Combine(builder.Environment.ContentRootPath, ".env"), LoadOptions.NoClobber());

string Required(string key) =>
    builder.Configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new InvalidOperationException(
            $"{key} is not set. Run scripts/setup-secrets to write dotnet/Rejoin/.env, " +
            $"or set the environment variable {key.Replace(":", "__")}.");

var connectionString = Required("ConnectionStrings:Rejoin");

// The status page has no login, so it must never be reachable from the network. Only the container
// listens on all addresses, because Docker cannot reach its localhost.
var allAddresses = builder.Configuration.GetValue<bool>("ListenOnAllAddresses");
builder.WebHost.ConfigureKestrel(kestrel =>
{
    if (allAddresses)
        kestrel.ListenAnyIP(5080);
    else
        kestrel.ListenLocalhost(5080);
});
builder.Services.AddDbContext<RejoinDbContext>(options => options.UseSqlServer(connectionString));
// One client for the whole run keeps the token. The connection lifetime lets DNS changes through.
builder.Services.AddSingleton(new SalesforceClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }),
    Required("Salesforce:LoginUrl"),
    Required("Salesforce:ClientId"),
    Required("Salesforce:ClientSecret")));
builder.Services.AddSingleton(services => new PubSubClient(
    services.GetRequiredService<SalesforceClient>(), Required("Salesforce:PubSubUrl")));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<InboundStatus>();
builder.Services.AddHostedService<InboundWorker>();
builder.Services.AddSingleton<OutboundStatus>();
builder.Services.AddHostedService<OutboundWorker>();
builder.Services.AddRazorPages();

var app = builder.Build();

// Before the scripts, because compare changes nothing. The server and the worker only start with Run.
if (args is ["compare"])
{
    await using var scope = app.Services.CreateAsyncScope();
    return await CompareCommand.RunAsync(
        app.Services.GetRequiredService<SalesforceClient>(),
        scope.ServiceProvider.GetRequiredService<RejoinDbContext>(),
        CancellationToken.None);
}

if (args is ["retry-failed"])
{
    await using var scope = app.Services.CreateAsyncScope();
    var count = await RetryFailedCommand.RunAsync(
        scope.ServiceProvider.GetRequiredService<RejoinDbContext>(), CancellationToken.None);
    Console.WriteLine($"retry-failed: {count} failed updates are waiting again");
    return 0;
}

DatabaseUpgrade.Run(connectionString, app.Logger);

app.MapRazorPages();
app.Run();
return 0;
