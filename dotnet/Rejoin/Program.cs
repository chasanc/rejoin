using DotNetEnv;
using DotNetEnv.Configuration;
using Microsoft.EntityFrameworkCore;
using Rejoin;
using Rejoin.Data;
using Rejoin.Inbound;
using Rejoin.Salesforce;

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

// The status page has no login, so it must never be reachable from the network.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenLocalhost(5080));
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
builder.Services.AddRazorPages();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<RejoinDbContext>();
    // Before the migration, because compare changes nothing. The server and the worker only start with Run.
    if (args is ["compare"])
        return await CompareCommand.RunAsync(
            app.Services.GetRequiredService<SalesforceClient>(), db, CancellationToken.None);

    await db.Database.MigrateAsync();
}

app.MapRazorPages();
app.Run();
return 0;
