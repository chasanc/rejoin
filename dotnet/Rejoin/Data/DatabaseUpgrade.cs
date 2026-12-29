using DbUp;
using DbUp.Engine.Output;

namespace Rejoin.Data;

public static class DatabaseUpgrade
{
    // Creates the database when it is missing and runs the scripts it has not run yet. Returns how many ran.
    public static int Run(string connectionString, ILogger logger)
    {
        // Silent, because DbUp would log the connection string here.
        EnsureDatabase.For.SqlDatabase(connectionString, new NoOpUpgradeLog());

        var result = DeployChanges.To
            .SqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(typeof(DatabaseUpgrade).Assembly)
            .WithTransactionPerScript()
            .LogTo(logger)
            .Build()
            .PerformUpgrade();

        if (!result.Successful)
            throw new InvalidOperationException(
                $"Database script {result.ErrorScript?.Name} failed: {result.Error.Message}", result.Error);
        return result.Scripts.Count();
    }
}
