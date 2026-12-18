using DealerPlatform.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Security.People;

/// <summary>
/// People data encryption Task 7 (ruling Q8 of 17 Dec 2026): the API and the Workers refuse to start on a database where rollout step (c) is
/// not applied (<see cref="StepCProblemAsync"/>). This build never writes the plain <c>Email</c> and <c>DisplayName</c> and reads every person's
/// encrypted columns as required: before step (c) every invitation would fail (the plain columns have no default yet) and every list holding
/// a person not converted yet would fail. The message names the migrator, never a person or a value. The Test environment skips the check
/// (test hosts may point at a database that is not there); everywhere else it runs, Development included.
/// </summary>
public sealed partial class PeopleSchemaStartupCheck(Func<Guid, PlatformDbContext> contexts, IHostEnvironment environment,
    ILogger<PeopleSchemaStartupCheck> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment.IsEnvironment("Test"))
            return;
        // A context bound to no real dealership: the query reads only the table's metadata.
        await using var db = contexts(Guid.NewGuid());
        if (await StepCProblemAsync(db, cancellationToken) is { } problem)
            throw new InvalidOperationException(problem);
        LogVerified(logger);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Why this build cannot run on <paramref name="db"/>'s database, or null when it can: <c>platform.User.EmailFingerprint</c> must be NOT NULL
    /// and the plain <c>Email</c> must have its default <c>DF_User_Email</c> (both made by migration <c>PeopleEncryptedRequired</c>).
    /// </summary>
    public static async Task<string?> StepCProblemAsync(PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var ready = await db.Database.SqlQueryRaw<int>("""
            SELECT CASE WHEN COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull') = 0
                         AND OBJECT_ID(N'platform.DF_User_Email', N'D') IS NOT NULL THEN 1 ELSE 0 END AS [Value]
            """).SingleAsync(ct);
        return ready == 1
            ? null
            : "The database is not at rollout step (c) of people data encryption (migration PeopleEncryptedRequired is not applied): this build "
              + "keeps people's names and addresses only in the encrypted columns. Run the migrator for this build first.";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The database is at rollout step (c) of people data encryption.")]
    private static partial void LogVerified(ILogger logger);
}
