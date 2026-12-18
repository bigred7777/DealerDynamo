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
/// <para>
/// Task 7 review I1: the check also proves that the migrator finished the run that applied step (c), not only its platform half: the
/// superseded <c>[identity].usp_CreateInvite</c> answers 50162, which it does only once the repeatables were re-applied, and the migrator
/// re-applies them only after the account migrations (the invitation half of step (c)) succeeded. The probe runs inside a transaction that
/// is rolled back, with a random person id, so even an older body changes nothing. Task 8 (ruling Q4): a database at rollout step (d), where
/// the plain columns are gone, is accepted too.
/// </para>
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
    /// Why this build cannot run on <paramref name="db"/>'s database, or null when it can: <c>platform.User.EmailFingerprint</c> must be NOT NULL,
    /// the plain <c>Email</c> must have its default <c>DF_User_Email</c> or be gone (step (d)), and the superseded
    /// <c>[identity].usp_CreateInvite</c> must refuse with 50162 (the repeatables of a finished step (c) run).
    /// </summary>
    public static async Task<string?> StepCProblemAsync(PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var ready = await db.Database.SqlQueryRaw<int>("""
            SELECT CASE WHEN COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull') = 0
                         AND (OBJECT_ID(N'platform.DF_User_Email', N'D') IS NOT NULL OR COL_LENGTH(N'platform.User', N'Email') IS NULL)
                    THEN 1 ELSE 0 END AS [Value]
            """).SingleAsync(ct);
        if (ready == 1)
        {
            // Not composable (a batch with TRY and a transaction): read as a list, never composed.
            var answers = await db.Database.SqlQueryRaw<int>(SupersededProcedureProbe).ToListAsync(ct);
            if (answers is [SupersededProcedureError])
                return null;
        }

        return "The database is not at rollout step (c) of people data encryption (migration PeopleEncryptedRequired, the account migration "
               + "IdentityInviteFingerprintRequired or the procedures of that run are not applied): this build keeps people's names and addresses "
               + "only in the encrypted columns. Run the migrator for this build first.";
    }

    /// <summary>
    /// The probe of the superseded <c>[identity].usp_CreateInvite</c>: executed with a random person id inside a transaction that is rolled
    /// back, it returns one row, the error number the procedure raised (0 when it raised none). Since rollout step (c) the body refuses at once
    /// with <see cref="SupersededProcedureError"/>; an older body fails on the random id before writing, and anything written is rolled back.
    /// Shared with the migrator (Task 8 review I1: a run "starts at step (c)" only when this answers 50162). Not composable: read as a list.
    /// </summary>
    public const string SupersededProcedureProbe = """
        SET NOCOUNT ON;
        DECLARE @Answer int = 0, @Token varbinary(32), @Probe uniqueidentifier = NEWID();
        BEGIN TRANSACTION;
        BEGIN TRY
            EXEC [identity].usp_CreateInvite @UserId = @Probe, @RawToken = @Token OUTPUT;
        END TRY
        BEGIN CATCH
            SET @Answer = ERROR_NUMBER();
        END CATCH;
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        SELECT @Answer AS [Value];
        """;

    /// <summary>The error a superseded people procedure answers since rollout step (c) (<c>Repeatable/108</c>, <c>109</c>, <c>110</c>).</summary>
    public const int SupersededProcedureError = 50162;

    [LoggerMessage(Level = LogLevel.Information, Message = "The database is at rollout step (c) of people data encryption.")]
    private static partial void LogVerified(ILogger logger);
}
