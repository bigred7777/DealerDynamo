using DealerPlatform.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Security.People;

/// <summary>
/// People data encryption Task 7 (ruling Q8 of 17 Dec 2026): the API and the Workers refuse to start on a database where rollout step (c) is
/// not applied in full (<see cref="StepCProblemAsync"/>). This build never writes the plain <c>Email</c> and <c>DisplayName</c> and reads every
/// person's encrypted columns as required, so it needs the required encrypted columns and the superseded procedures refusing (a person not
/// converted could not be listed, and an older procedure would write a person without them). The message names the migrator, never a person
/// or a value. The Test environment skips the check (test hosts may point at a database that is not there); everywhere else it runs,
/// Development included.
/// <para>
/// Task 7 review I1: the superseded <c>[identity].usp_CreateInvite</c> must answer 50162, which it does only once the repeatables of the run
/// were re-applied. The probe runs inside a transaction that is rolled back, with a random person id, so even an older body changes nothing.
/// Task 8 (ruling Q4): a database at rollout step (d), where the plain columns are gone, is accepted too. Final review (ruling of 18 Dec 2026,
/// Task 9 review I1): the probe proves only that one repeatable ran, so the check also requires the completion marker
/// (<see cref="CompletedRunMarker"/> in <c>platform.MigratorMarker</c>), which the migrator writes as the very last action of a run that
/// exits 0 with step (c) applied in full: a run that died in its later repeatables, its policy rebuild or its grants records none. The marker is
/// never removed: once one run has completed, a later run that dies leaves that earlier marker in place, and this check passes on what it left
/// (final re-review N2).
/// </para>
/// <para>
/// With a <see cref="SchemaGate"/> (both hosts have one) it steps aside while the database could not be reached: the schema check then runs
/// <see cref="ProblemAsync"/> itself as soon as the database answers, before anything is served.
/// </para>
/// </summary>
public sealed partial class PeopleSchemaStartupCheck(Func<Guid, PlatformDbContext> contexts, IHostEnvironment environment,
    ILogger<PeopleSchemaStartupCheck> logger, SchemaGate? gate = null) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // CRM daily work Task 1: the build-time OpenAPI generator (GetDocument.Insider) starts the API host with placeholder connection strings
        // only to read its endpoints; it serves nothing and reaches no database, so the check would only stop the document being written.
        if (environment.IsEnvironment("Test") || IsOpenApiDocumentGenerator(System.Reflection.Assembly.GetEntryAssembly())
            || gate is { IsCurrent: false })
            return;
        if (await ProblemAsync(contexts, environment, cancellationToken) is not { } problem)
        {
            LogVerified(logger);
            return;
        }

        // The hosts' Program ends with exit code 1 for a refused gate; the host logs the message.
        if (gate is not null)
            gate.State = SchemaState.Refused;
        throw new InvalidOperationException(problem);
    }

    /// <summary>
    /// <see cref="StepCProblemAsync"/> on a context of its own, bound to no real dealership (the queries read only metadata and the marker); null
    /// in the Test environment, which skips the check.
    /// </summary>
    public static async Task<string?> ProblemAsync(Func<Guid, PlatformDbContext> contexts, IHostEnvironment environment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        if (environment.IsEnvironment("Test"))
            return null;
        await using var db = contexts(Guid.NewGuid());
        return await StepCProblemAsync(db, ct);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Whether <paramref name="entry"/> is the build-time OpenAPI document generator of Microsoft.Extensions.ApiDescription.Server.</summary>
    public static bool IsOpenApiDocumentGenerator(System.Reflection.Assembly? entry) =>
        string.Equals(entry?.GetName().Name, "GetDocument.Insider", StringComparison.Ordinal);

    /// <summary>
    /// Why this build cannot run on <paramref name="db"/>'s database, or null when it can: <c>platform.User.EmailFingerprint</c> must be NOT NULL,
    /// the plain <c>Email</c> must have its default <c>DF_User_Email</c> or be gone (step (d)), and the superseded
    /// <c>[identity].usp_CreateInvite</c> must refuse with 50162 (the repeatables of a step (c) run), and the completion marker must be recorded
    /// (<see cref="CompletedRunMarker"/>).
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
            if (answers is [SupersededProcedureError] && await db.Database.SqlQueryRaw<int>(CompletedRunMarkerProbe).ToListAsync(ct) is [1])
                return null;
        }

        return "The database is not at rollout step (c) of people data encryption (migration PeopleEncryptedRequired, the account migration "
               + "IdentityInviteFingerprintRequired or the procedures of that run are not applied, or no migrator run has completed since): this "
               + "build keeps people's names and addresses only in the encrypted columns. Run the migrator for this build first.";
    }

    /// <summary>
    /// The name of the row in <c>platform.MigratorMarker</c> that the migrator writes as the very last action of a run that exits 0 with rollout
    /// step (c) applied in full (after every repeatable, the policy rebuild and the grants). Rollout step (d) needs it at the start of a run.
    /// </summary>
    public const string CompletedRunMarker = "PeopleStepCRunCompleted";

    /// <summary>
    /// Read only: one row, 1 when the completion marker is recorded, 0 otherwise (also when <c>platform.MigratorMarker</c> does not exist yet).
    /// Not composable: read as a list. Shared with the migrator.
    /// </summary>
    public const string CompletedRunMarkerProbe = """
        SET NOCOUNT ON;
        IF OBJECT_ID(N'platform.MigratorMarker', N'U') IS NULL
            SELECT 0 AS [Value];
        ELSE
            SELECT CAST(COUNT(*) AS int) AS [Value] FROM platform.MigratorMarker WHERE Name = N'PeopleStepCRunCompleted';
        """;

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
