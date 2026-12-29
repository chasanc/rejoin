using Microsoft.EntityFrameworkCore;
using Rejoin.Data;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Rejoin");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException(
        "ConnectionStrings:Rejoin is not set. Run scripts/setup-secrets, or set the environment variable ConnectionStrings__Rejoin.");

// The status page has no login, so it must never be reachable from the network.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenLocalhost(5080));
builder.Services.AddDbContext<RejoinDbContext>(options => options.UseSqlServer(connectionString));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<RejoinDbContext>().Database.MigrateAsync();

app.Run();
