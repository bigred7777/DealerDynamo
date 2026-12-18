using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.Data.SqlClient;

namespace DealerPlatform.Migrator;

/// <summary>
/// People data encryption, Task 6 (rollout step (b)): the migrator converts every existing person of every dealership (Closed ones
/// included) to the encrypted columns, and <c>--verify-people</c> checks the result. Plain ADO.NET, never the EF model of <c>platform.User</c>:
/// the model loses the plain properties in Task 7 and this code must still upgrade an older database. Encryption and fingerprints go through
/// the people core (<see cref="PeopleWriter.EncryptAsync"/>, <see cref="PeopleDirectory.DecryptStoredAsync"/>, <see cref="PeopleFingerprints"/>).
/// <para>
/// Dealerships: listed as <c>Sql/010_chat_support_backfill.sql</c> lists them (a temporary member of dp_platform reads <c>platform.Tenant</c>),
/// but inside a transaction that is rolled back, so nothing of the temporary user survives even a crash. Each dealership is then visited with
/// its id in <c>SESSION_CONTEXT</c> (row-level security hides every person otherwise).
/// </para>
/// <para>
/// Per dealership: first, outside any lock, every plain address is put through <see cref="PeopleFingerprints.Normalize"/>. Addresses that
/// normalise to one value are a collision: the fingerprint's unique index would refuse the second. Every member of a colliding group stays
/// exactly as it was (converted or not) and is reported by person id only; everyone else in the dealership is converted, and the run ends
/// with exit code 5. An address with no fingerprint at all (empty, or ill-formed Unicode) is reported the same way and left as it was.
/// Then batches of <see cref="BatchSize"/> in ascending id: one transaction takes the dealership's People lock (the application's
/// <c>sp_getapplock</c> resource <see cref="PeopleLockResource"/>, Exclusive, Transaction owner, <see cref="LockTimeoutMilliseconds"/>),
/// reads the batch <c>WITH (UPDLOCK)</c>, decides each row, encrypts and writes in one statement guarded by the row's <c>RowVersion</c>.
/// Every application writer of a name or an address takes the same lock and reads under it, so a rename can never be overwritten with
/// the name it replaced. <c>UpdatedAt</c> and <c>UpdatedBy</c> are not touched and no audit row is written (plain SQL: no interceptor).
/// </para>
/// <para>
/// What a row gets: one not converted, or half converted (some but not all of the four encrypted columns: unreadable to the application),
/// is written from the plain values: both fields encrypted under the active data key, and the fingerprint. A converted row whose decrypted
/// name or address differs from the plain one, which does not decrypt, or whose fingerprint does not match, is written again from the plain
/// values the same way (an older build renamed the person in the plain column only): before step (c) the plain values are the truth.
/// </para>
/// <para>
/// People data encryption Task 7: once rollout step (c) is applied (<see cref="StepCAppliedAsync"/>: the fingerprint is NOT NULL), nobody can
/// be unconverted and the application no longer writes the plain columns (a person created afterwards has empty ones, a person renamed
/// afterwards keeps a stale plain name). From then on the migrator does no people work at all (<see cref="IsNeededAsync"/> is false and the
/// run is not started), and <c>--verify-people</c> checks decryption, fingerprints and collisions without comparing anything with the plain
/// columns.
/// Task 8: rollout step (d) drops the plain columns; nothing here reads them after step (c), so the run and <c>--verify-people</c> work
/// unchanged on such a database (verify then also says so), and <see cref="VerifyAsync"/>'s result decides whether step (d) may run
/// (<see cref="Verification.StepDReady"/>).
/// </para>
/// <para>
/// Keys: a dealership without a data key or a fingerprint key gets them on first use (outside the lock). A dealership whose existing keys do
/// not unwrap is skipped and reported. An unreachable key-encryption key stops the run at once: batches already committed stay, and the
/// next run finishes. Output: dealership ids, person ids, counts and exception type names only; never a name, an address, a domain, a
/// fingerprint or key material (a <see cref="SqlException"/> message can quote a duplicate key value, so none is ever printed).
/// </para>
/// </summary>
public static class PeopleBackfill
{
    public const int BatchSize = 200;

    /// <summary>How long a batch waits for the dealership's People lock (the application's People writes wait 10 s for it).</summary>
    public const int LockTimeoutMilliseconds = 30_000;

    /// <summary>How many times a batch is tried when the lock is busy or the batch is a deadlock victim, before the dealership is skipped.</summary>
    public const int BatchAttempts = 3;

    /// <summary>
    /// The collation the recorded address rules hold under (<c>AddressIndexVectors</c>); <c>--verify-people</c> warns about any other. Final review
    /// (ruling Q7): a warning only, at every step. Nothing the backfill or the verification decides depends on it (normalisation, comparison and
    /// grouping are done in C#, ordinal); the one comparison in SQL, <c>012</c>'s <c>Invite.Email = User.Email</c> at step (c), can at worst
    /// delete an unused invitation as "address changed" under a collation that tells the two spellings apart (the person can be sent it again).
    /// </summary>
    public const string ExpectedCollation = "SQL_Latin1_General_CP1_CI_AS";

    /// <summary>A person of a dealership the backfill reports (ids only).</summary>
    public sealed record Collision(Guid TenantId, Guid UserId);

    /// <summary>A dealership the run did not finish: <see cref="Reason"/> is <c>keys-do-not-unwrap</c> or <c>people-lock-busy</c>.</summary>
    public sealed record Skipped(Guid TenantId, string Reason);

    /// <summary>
    /// What a run did. <see cref="Converted"/>: people not converted (or half converted) before, now converted; <see cref="Repaired"/>: converted
    /// people written again from the plain values; <see cref="Remaining"/>: people the run meant to write but found changed under it twice.
    /// </summary>
    public sealed record Result(int Dealerships, int Converted, int Remaining, IReadOnlyList<Collision> Collisions)
    {
        public int Repaired { get; init; }

        /// <summary>
        /// People of every dealership still not fully converted when the run ended (counted afterwards, whatever the reason: collisions,
        /// addresses without a fingerprint, skipped dealerships, a stop). Task 6 review m6: the summary never reads 0 while people remain.
        /// </summary>
        public int NotConverted { get; init; }

        /// <summary>People whose address has no fingerprint (empty, or ill-formed Unicode): left as they were.</summary>
        public IReadOnlyList<Collision> Unconvertible { get; init; } = [];

        public IReadOnlyList<Skipped> SkippedDealerships { get; init; } = [];

        /// <summary>The key-encryption key became unreachable: the run stopped at once.</summary>
        public bool Stopped { get; init; }

        /// <summary>Every person that should be converted is (exit code 0); otherwise the migrator exits 5.</summary>
        public bool Complete => Collisions.Count == 0 && Unconvertible.Count == 0 && SkippedDealerships.Count == 0 && Remaining == 0 && !Stopped;
    }

    /// <summary>What <c>--verify-people</c> found. Ids and counts only.</summary>
    public sealed record Verification
    {
        public required string DatabaseCollation { get; init; }
        public required string EmailCollation { get; init; }
        public bool ColumnsMissing { get; init; }

        /// <summary>Rollout step (c) is applied: nothing is compared with the plain columns, and their collation does not matter.</summary>
        public bool StepCApplied { get; init; }
        public int Dealerships { get; init; }
        public int People { get; init; }
        public int Converted { get; init; }
        public IReadOnlyList<Collision> Unconverted { get; init; } = [];
        public IReadOnlyList<Collision> HalfConverted { get; init; } = [];
        public IReadOnlyList<Collision> NameDrift { get; init; } = [];
        public IReadOnlyList<Collision> AddressDrift { get; init; } = [];
        public IReadOnlyList<Collision> Unreadable { get; init; } = [];
        public IReadOnlyList<Collision> FingerprintMismatch { get; init; } = [];
        public IReadOnlyList<Collision> Collisions { get; init; } = [];
        public IReadOnlyList<Collision> Unconvertible { get; init; } = [];
        public IReadOnlyList<Guid> KeysDoNotUnwrap { get; init; } = [];

        /// <summary>Key rows whose dealership does not exist (left by a failed dealership creation): accepted, counted, never deleted.</summary>
        public int OrphanedDataKeys { get; init; }

        public int OrphanedFingerprintKeys { get; init; }

        /// <summary>Rollout step (d) is applied: the plain columns are gone.</summary>
        public bool StepDApplied { get; init; }

        /// <summary>
        /// Final review B M1: people of a dealership missing from <c>platform.Tenant</c>. Row-level security hides them from every session, so
        /// the backfill, guard 011 and this verification cannot see them; counted from the table's total (<c>sys.dm_db_partition_stats</c>)
        /// against the people of every listed dealership. Not clean while above 0.
        /// </summary>
        public int OutsideEveryDealership { get; init; }

        /// <summary>Whether the database collation (and before step (c) the address column's) is not the expected one: a warning only.</summary>
        public bool CollationDiffers =>
            DatabaseCollation != ExpectedCollation || (!StepCApplied && !ColumnsMissing && EmailCollation != ExpectedCollation);

        /// <summary>
        /// Task 8 (rulings Q2, Q3): whether rollout step (d) may remove the plain columns: every person converted, readable, with a matching
        /// fingerprint and no collision, every dealership's keys unwrap, no person outside every dealership. The collation is not part of it.
        /// Final review: the same as <see cref="Clean"/>.
        /// </summary>
        public bool StepDReady => Clean;

        /// <summary>The verification found nothing (final review, ruling Q7: a collation other than the expected one is a warning, not a failure).</summary>
        public bool Clean =>
            !ColumnsMissing
            && Unconverted.Count == 0 && HalfConverted.Count == 0 && NameDrift.Count == 0 && AddressDrift.Count == 0
            && Unreadable.Count == 0 && FingerprintMismatch.Count == 0 && Collisions.Count == 0 && Unconvertible.Count == 0
            && KeysDoNotUnwrap.Count == 0 && OutsideEveryDealership == 0;
    }

    /// <summary>
    /// People data encryption Task 8: rollout step (d) is due and verifying every person first needs the key-encryption key (and Unicode
    /// normalisation), which cannot be used: nothing was changed (exit code 4).
    /// </summary>
    public sealed class StepDKeyUnusableException(string problem) : InvalidOperationException(
        "Refusing to migrate: rollout step (d) of people data encryption removes the plain name and address columns for good and first verifies "
        + $"every person, which needs the key-encryption key, but {problem} Nothing was changed.");

    /// <summary>People data encryption Task 8: the verification before rollout step (d) found people who are not ready (exit code 5).</summary>
    public sealed class StepDRefusedException() : InvalidOperationException(
        "Rollout step (d) of people data encryption was not applied: the people verification found problems (listed above). Nothing was changed. "
        + "Resolve them and run the migrator again.");

    /// <summary>The key-encryption key (or Unicode normalisation) cannot be used and people need converting: nothing was changed (exit code 4).</summary>
    public sealed class KeyUnusableException(string message) : InvalidOperationException(message);

    /// <summary>
    /// Final review B I2: rollout step (c) is to come and people exist, but the key-encryption key (or Unicode normalisation) cannot be used, so the
    /// drift pass (which repairs converted people an older build renamed in the plain column only) cannot run: nothing was changed (exit code 4).
    /// </summary>
    public sealed class StepCKeyUnusableException(string problem) : InvalidOperationException(
        "Refusing to migrate: rollout step (c) of people data encryption makes the encrypted columns the only truth, and the run that applies it "
        + $"first checks every converted person against the plain columns, which needs the key-encryption key, but {problem} Nothing was changed.");

    /// <summary>
    /// People data encryption Task 7: the backfill left people unconverted while rollout step (c) (<c>PeopleEncryptedRequired</c>) is still to
    /// be applied, so the migrator stopped right after the backfill: nothing of step (c) and nothing after it was applied (exit code 5).
    /// </summary>
    public sealed class StepCRefusedException(Result result) : InvalidOperationException(
        $"Rollout step (c) of people data encryption was not applied: the people backfill is incomplete ({result.NotConverted} person(s) still not "
        + "converted, see above). Nothing after the backfill was migrated. Resolve the problems listed above and run the migrator again.")
    {
        public Result Result { get; } = result;
    }

    /// <summary>
    /// Task 7 review I1: invitations <c>012_invite_fingerprint_fill.sql</c> cannot give a fingerprint and does not delete, so the account half of
    /// step (c) would fail on them after the platform half committed: <see cref="NoDealership"/> whose <c>TenantId</c> is no dealership, and
    /// <see cref="NoPeople"/> whose person is gone in a dealership with no person at all (012 deletes orphans only where people are visible).
    /// </summary>
    public sealed record UnresolvableInvitations(int NoDealership, int NoPeople)
    {
        public int Total => NoDealership + NoPeople;
    }

    /// <summary>
    /// Task 7 review I1: invitations of a database before step (c) that step (c) cannot resolve were found, so the migrator applied nothing
    /// (exit code 5). Counts only.
    /// </summary>
    public sealed class InvitationsUnresolvableException(UnresolvableInvitations found) : InvalidOperationException(
        $"Rollout step (c) of people data encryption was not applied: {found.Total} invitation(s) can never be matched to a person "
        + $"({found.NoDealership} of no existing dealership, {found.NoPeople} of a person who no longer exists in a dealership that has no people). "
        + "Nothing was changed. Delete them by hand and run the migrator again.")
    {
        public UnresolvableInvitations Found { get; } = found;
    }

    /// <summary>The application's People lock of a dealership (<c>AdminEndpoints.PeopleLockResource</c>, restated: the migrator does not reference the API).</summary>
    public static string PeopleLockResource(Guid tenantId) => $"platform.People:{tenantId:N}";

    // ---------------------------------------------------------------- is it needed

    /// <summary>
    /// True when <c>platform.User</c> still has its plain <c>Email</c> column, rollout step (c) is not applied, and some dealership has a person
    /// who is not converted or is half converted. On a database from before step (a) (no encrypted columns yet) every person counts. Changes
    /// nothing.
    /// </summary>
    public static async Task<bool> IsNeededAsync(string adminConnectionString, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        if (await ScalarAsync(conn, null, "SELECT COL_LENGTH(N'platform.User', N'Email')", ct) is null || await StepCAppliedAsync(conn, ct))
            return false;
        var converting = await HasEncryptedColumnsAsync(conn, ct);
        var sql = converting
            ? "SELECT CASE WHEN EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = @t AND (" + NotFullyConverted + ")) THEN 1 ELSE 0 END"
            : "SELECT CASE WHEN EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = @t) THEN 1 ELSE 0 END";
        foreach (var tenantId in await TenantsAsync(adminConnectionString, ct))
        {
            await SetTenantAsync(conn, null, tenantId, ct);
            if ((int)(await ScalarAsync(conn, null, sql, ct, ("@t", tenantId)))! == 1)
                return true;
        }

        return false;
    }

    /// <summary>A row that is not converted or only half converted (the application cannot read a half-converted row).</summary>
    private const string NotFullyConverted =
        "EmailEncrypted IS NULL OR DisplayNameEncrypted IS NULL OR EncryptionKeyId IS NULL OR EncryptionKeyId = N'' OR EmailFingerprint IS NULL";

    // ---------------------------------------------------------------- pre-flight

    /// <summary>
    /// Unwraps every dealership's active data key and fingerprint key (they are needed for the run anyway, and stay cached). When keys exist and
    /// none of them unwraps, the key-encryption key is the wrong one (another environment's): converting would wrap new keys the application
    /// cannot use, so this refuses (<see cref="KeyUnusableException"/>) and nothing is changed. An unreachable key-encryption key refuses too.
    /// Returns the dealerships whose keys do not unwrap (the run skips them).
    /// </summary>
    public static async Task<IReadOnlySet<Guid>> PreflightAsync(string adminConnectionString, MigratorPeople people, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(people);
        var broken = new HashSet<Guid>();
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        if (await ScalarAsync(conn, null, "SELECT OBJECT_ID(N'platform.TenantDataKey', N'U')", ct) is null)
            return broken;
        var fingerprintTable = await ScalarAsync(conn, null, "SELECT OBJECT_ID(N'platform.TenantFingerprintKey', N'U')", ct) is not null;
        var probed = 0;
        try
        {
            foreach (var tenantId in await TenantsAsync(adminConnectionString, ct))
            {
                await SetTenantAsync(conn, null, tenantId, ct);
                switch (await ProbeKeysAsync(conn, people, tenantId, fingerprintTable, ct))
                {
                    case KeyProbe.None:
                        break;
                    case KeyProbe.Usable:
                        probed++;
                        return broken; // the key-encryption key is the right one; the run probes each dealership again (cached)
                    case KeyProbe.Broken:
                        probed++;
                        broken.Add(tenantId);
                        break;
                }
            }
        }
        catch (KeyEncryptionUnavailableException)
        {
            throw new KeyUnusableException("The key-encryption key cannot be reached right now.");
        }

        if (probed > 0)
            throw new KeyUnusableException(
                "None of the existing dealership keys unwraps with the configured key-encryption key (is it another environment's key?).");
        return broken;
    }

    private enum KeyProbe { None, Usable, Broken }

    /// <summary>Unwraps the dealership's active data key and its fingerprint key, where they exist (creates nothing).</summary>
    private static async Task<KeyProbe> ProbeKeysAsync(SqlConnection conn, MigratorPeople people, Guid tenantId, bool fingerprintTable,
        CancellationToken ct)
    {
        var keyId = (string?)await ScalarAsync(conn, null,
            "SELECT TOP (1) KeyId FROM platform.TenantDataKey WHERE TenantId = @t AND RetiredAt IS NULL", ct, ("@t", tenantId));
        var fingerprintKey = fingerprintTable && (int)(await ScalarAsync(conn, null,
            "SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t", ct, ("@t", tenantId)))! > 0;
        if (keyId is null && !fingerprintKey)
            return KeyProbe.None;
        try
        {
            if (keyId is not null)
                await people.DataKeys.UseKeyAsync(tenantId, keyId, static (_, _) => 0, ct);
            if (fingerprintKey)
                await people.Fingerprints.TryOfAsync(tenantId, "probe@example.com", ct);
            return KeyProbe.Usable;
        }
        catch (CryptographicException)
        {
            return KeyProbe.Broken;
        }
    }

    /// <summary>
    /// Read only (Task 7 review I1): the invitations without a fingerprint that <c>012_invite_fingerprint_fill.sql</c> could neither fill nor
    /// delete (see <see cref="UnresolvableInvitations"/>). Visits each dealership with its id in SESSION_CONTEXT, as 012 does. Zero when
    /// <c>[identity].Invite</c> does not exist yet.
    /// </summary>
    public static async Task<UnresolvableInvitations> UnresolvableInvitationsAsync(string adminConnectionString, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        if (await ScalarAsync(conn, null, "SELECT OBJECT_ID(N'[identity].Invite', N'U')", ct) is null
            || await ScalarAsync(conn, null, "SELECT OBJECT_ID(N'platform.[User]', N'U')", ct) is null)
            return new UnresolvableInvitations(0, 0);
        // Before step (a) the invitation has no fingerprint column: every invitation is one 012 would visit.
        var withoutFingerprint = await ScalarAsync(conn, null, "SELECT COL_LENGTH(N'identity.Invite', N'EmailFingerprint')", ct) is null
            ? "1 = 1"
            : "EmailFingerprint IS NULL";
        var byDealership = await QueryAsync(conn, null,
            $"SELECT TenantId, COUNT(*) FROM [identity].Invite WHERE {withoutFingerprint} GROUP BY TenantId", ct, r => (TenantId: r.GetGuid(0), Count: r.GetInt32(1)));
        if (byDealership.Count == 0)
            return new UnresolvableInvitations(0, 0);

        var tenants = (await TenantsAsync(adminConnectionString, ct)).ToHashSet();
        int noDealership = 0, noPeople = 0;
        try
        {
            foreach (var (tenantId, count) in byDealership)
            {
                if (!tenants.Contains(tenantId))
                {
                    noDealership += count;
                    continue;
                }

                await SetTenantAsync(conn, null, tenantId, ct);
                if ((int)(await ScalarAsync(conn, null,
                        "SELECT CASE WHEN EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = @t) THEN 1 ELSE 0 END", ct, ("@t", tenantId)))! == 0)
                    noPeople += count;
            }
        }
        finally
        {
            await ClearTenantAsync(conn);
        }

        return new UnresolvableInvitations(noDealership, noPeople);
    }

    /// <summary>
    /// Whether the database has a person (Task 8: rollout step (d) is at stake only then). True when the table's row count
    /// (<c>sys.dm_db_partition_stats</c>, which row-level security does not filter) is above 0, so that a person of a dealership missing from
    /// <c>platform.Tenant</c> counts too (final re-review N1: otherwise a database whose every person is such a person would reach step (d)
    /// without the switch, the marker or the verification); else visits each listed dealership with its id in SESSION_CONTEXT. False when
    /// <c>platform.User</c> does not exist yet. Read only.
    /// </summary>
    public static async Task<bool> AnyPersonAsync(string adminConnectionString, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        if (await ScalarAsync(conn, null, "SELECT OBJECT_ID(N'platform.[User]', N'U')", ct) is null)
            return false;
        if (await TotalRowsAsync(conn, "platform.[User]", ct) > 0)
            return true;
        try
        {
            foreach (var tenantId in await TenantsAsync(adminConnectionString, ct))
            {
                await SetTenantAsync(conn, null, tenantId, ct);
                if ((int)(await ScalarAsync(conn, null,
                        "SELECT CASE WHEN EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = @t) THEN 1 ELSE 0 END", ct, ("@t", tenantId)))! == 1)
                    return true;
            }
        }
        finally
        {
            await ClearTenantAsync(conn);
        }

        return false;
    }

    // ---------------------------------------------------------------- the run

    /// <summary>Converts (and, while the plain values are the truth, repairs) every person of every dealership. See the class summary.</summary>
    public static async Task<Result> RunAsync(string adminConnectionString, MigratorPeople people, TextWriter output, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(output);
        var clock = Stopwatch.StartNew();
        var run = new Run(people, output);
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        if (await StepCAppliedAsync(conn, ct))
            throw new InvalidOperationException("Rollout step (c) is applied: there is nobody to convert, and the plain columns are no longer the truth.");
        run.FingerprintTable = true;
        var tenants = await TenantsAsync(adminConnectionString, ct);
        try
        {
            foreach (var tenantId in tenants)
            {
                ct.ThrowIfCancellationRequested();
                await SetTenantAsync(conn, null, tenantId, ct);
                await run.DealershipAsync(conn, tenantId, ct);
                run.Dealerships++;
            }
        }
        catch (KeyEncryptionUnavailableException)
        {
            run.Stopped = true;
        }
        catch (SqlException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            await ClearTenantAsync(conn);
        }

        var notConverted = await NotConvertedAsync(conn, tenants, ct);
        var result = new Result(run.Dealerships, run.Converted, run.Remaining, run.Collisions)
        {
            Repaired = run.Repaired,
            NotConverted = notConverted,
            Unconvertible = run.Unconvertible,
            SkippedDealerships = run.SkippedDealerships,
            Stopped = run.Stopped,
        };
        await WriteSummaryAsync(output, result, tenants.Count, clock.Elapsed);
        return result;
    }

    private static async Task WriteSummaryAsync(TextWriter output, Result result, int dealerships, TimeSpan elapsed)
    {
        if (result.Stopped)
            await output.WriteLineAsync(
                $"People backfill stopped: the key-encryption key became unreachable (KeyEncryptionUnavailableException) after {result.Dealerships} of {dealerships} dealerships. Batches already committed stay. Incomplete, run again.");
        if (result.SkippedDealerships.Count > 0)
            await output.WriteLineAsync($"People backfill skipped {result.SkippedDealerships.Count} dealership(s): "
                + string.Join(", ", result.SkippedDealerships.Select(s => $"{s.TenantId} ({s.Reason})")) + ".");
        if (result.Collisions.Count > 0)
            await output.WriteLineAsync(
                $"People backfill: {result.Collisions.Count} person(s) in {result.Collisions.Select(c => c.TenantId).Distinct().Count()} dealership(s) share an address with another person once addresses are normalised; each was left exactly as it was (see the dealership lines above). Resolve them by hand, then run again.");
        if (result.Unconvertible.Count > 0)
            await output.WriteLineAsync(
                $"People backfill: {result.Unconvertible.Count} person(s) have an address that has no fingerprint (empty or ill-formed Unicode) and were left as they were (see the dealership lines above).");
        await output.WriteLineAsync(
            $"People backfill: {result.Dealerships} of {dealerships} dealerships visited, {result.Converted} converted, {result.Repaired} repaired, "
            + $"{result.Collisions.Count} collisions, {result.Unconvertible.Count} without a fingerprint, {result.SkippedDealerships.Count} dealerships skipped, "
            + $"{result.Remaining} changed during the run, {result.NotConverted} still not converted, in {elapsed.TotalSeconds:0.0} s. "
            + (result.Complete ? "Complete." : "Incomplete, run again once the problems above are resolved."));
    }

    /// <summary>How many people of <paramref name="tenants"/> are not fully converted (each dealership visited with its id in SESSION_CONTEXT).</summary>
    private static async Task<int> NotConvertedAsync(SqlConnection conn, IReadOnlyList<Guid> tenants, CancellationToken ct)
    {
        var count = 0;
        try
        {
            foreach (var tenantId in tenants)
            {
                await SetTenantAsync(conn, null, tenantId, ct);
                count += (int)(await ScalarAsync(conn, null,
                    "SELECT COUNT(*) FROM platform.[User] WHERE TenantId = @t AND (" + NotFullyConverted + ")", ct, ("@t", tenantId)))!;
            }
        }
        finally
        {
            await ClearTenantAsync(conn);
        }

        return count;
    }

    /// <summary>The state of one run.</summary>
    private sealed class Run(MigratorPeople people, TextWriter output)
    {
        public bool FingerprintTable;
        public bool Stopped;
        public int Dealerships;
        public int Converted;
        public int Repaired;
        public int Remaining;
        public readonly List<Collision> Collisions = [];
        public readonly List<Collision> Unconvertible = [];
        public readonly List<Skipped> SkippedDealerships = [];

        public async Task DealershipAsync(SqlConnection conn, Guid tenantId, CancellationToken ct)
        {
            // 1. Outside any lock: the collision pre-check over every plain address of the dealership (no key needed: the fingerprint is
            // a function of the normalised address, so two addresses collide exactly when they normalise to one value).
            var everyone = await QueryAsync(conn, null,
                "SELECT Id, Email, " + StateColumn + " FROM platform.[User] WHERE TenantId = @t", ct,
                r => (Id: r.GetGuid(0), Email: r.GetString(1), State: (RowState)r.GetInt32(2)), ("@t", tenantId));
            if (everyone.Count == 0)
                return;

            var excluded = new HashSet<Guid>();
            var groups = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
            var unconvertible = new List<Guid>();
            foreach (var person in everyone)
            {
                string normalized;
                try
                {
                    normalized = PeopleFingerprints.Normalize(person.Email);
                }
                catch (ArgumentException)
                {
                    unconvertible.Add(person.Id);
                    continue;
                }

                if (!groups.TryGetValue(normalized, out var ids))
                    groups[normalized] = ids = [];
                ids.Add(person.Id);
            }

            var colliding = groups.Values.Where(g => g.Count > 1).SelectMany(g => g).Order().ToList();
            excluded.UnionWith(colliding);
            excluded.UnionWith(unconvertible);
            if (colliding.Count > 0)
            {
                Collisions.AddRange(colliding.Select(id => new Collision(tenantId, id)));
                await output.WriteLineAsync(
                    $"Dealership {tenantId}: {colliding.Count} people share an address once addresses are normalised (fingerprint collision); each was left exactly as it was and everyone else is converted: {string.Join(", ", colliding)}.");
            }

            if (unconvertible.Count > 0)
            {
                Unconvertible.AddRange(unconvertible.Select(id => new Collision(tenantId, id)));
                await output.WriteLineAsync(
                    $"Dealership {tenantId}: {unconvertible.Count} people have an address with no fingerprint (empty or ill-formed Unicode) and were left as they were: {string.Join(", ", unconvertible)}.");
            }

            // 2. Keys, outside the lock: existing keys must unwrap (else the dealership is skipped); missing ones are created now when someone
            // is to be converted, so the lock is not held across a key-vault round trip.
            switch (await ProbeKeysAsync(conn, people, tenantId, FingerprintTable, ct))
            {
                case KeyProbe.Broken:
                    SkippedDealerships.Add(new Skipped(tenantId, "keys-do-not-unwrap"));
                    await output.WriteLineAsync($"Dealership {tenantId}: skipped, its keys do not unwrap (CryptographicException).");
                    return;
            }

            // Task 6 review m2 (final review): every data key the converted rows name (retired ones included) is unwrapped now, outside the
            // lock, so the drift check under the lock finds it cached rather than holding the lock across a key-vault round trip. A key that
            // does not work is left to the batch (its rows are rewritten from the plain values); an unreachable key-encryption key stops the
            // run, as anywhere else.
            var keyIds = await QueryAsync(conn, null,
                "SELECT DISTINCT EncryptionKeyId FROM platform.[User] WHERE TenantId = @t AND EncryptionKeyId IS NOT NULL AND EncryptionKeyId <> N''", ct,
                r => r.GetString(0), ("@t", tenantId));
            foreach (var keyId in keyIds)
            {
                try
                {
                    await people.DataKeys.UseKeyAsync(tenantId, keyId, static (_, _) => 0, ct);
                }
                catch (CryptographicException)
                {
                }
            }

            var toConvert = everyone.Where(p => p.State != RowState.Converted && !excluded.Contains(p.Id)).ToList();
            if (toConvert.Count > 0)
            {
                try
                {
                    await people.DataKeys.UseActiveKeyAsync(tenantId, static (_, _) => 0, ct);
                    await people.Fingerprints.OfAsync(tenantId, toConvert[0].Email, ct);
                }
                catch (CryptographicException)
                {
                    SkippedDealerships.Add(new Skipped(tenantId, "keys-do-not-unwrap"));
                    await output.WriteLineAsync($"Dealership {tenantId}: skipped, its keys do not unwrap (CryptographicException).");
                    return;
                }
            }

            // 3. Batches under the People lock. A row found changed under the run (RowVersion) is tried again in one more pass.
            var dealership = new Dealership(tenantId, excluded);
            for (var pass = 1; pass <= 2; pass++)
            {
                dealership.ChangedUnderUs = 0;
                Guid? last = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var outcome = await BatchWithRetriesAsync(conn, dealership, last, ct);
                    if (outcome is null)
                        return; // skipped (reported)
                    if (outcome.Value.Read == 0)
                        break;
                    last = outcome.Value.Last;
                }

                if (dealership.ChangedUnderUs == 0)
                    break;
                if (pass == 2)
                    Remaining += dealership.ChangedUnderUs;
            }
        }

        private async Task<(int Read, Guid Last)?> BatchWithRetriesAsync(SqlConnection conn, Dealership dealership, Guid? last, CancellationToken ct)
        {
            var rowByRow = false;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await BatchAsync(conn, dealership, last, rowByRow, ct);
                }
                catch (UniqueViolationException) when (!rowByRow)
                {
                    // Someone created a person with one of these addresses between the pre-check and this batch: do the batch again one
                    // row at a time, so only the refused row is left (and reported) and the others are written.
                    rowByRow = true;
                    attempt--;
                }
                catch (LockBusyException) when (attempt < BatchAttempts)
                {
                }
                catch (SqlException e) when (e.Number == 1205 && attempt < BatchAttempts)
                {
                }
                catch (Exception e) when (e is LockBusyException || e is SqlException { Number: 1205 })
                {
                    SkippedDealerships.Add(new Skipped(dealership.TenantId, "people-lock-busy"));
                    await output.WriteLineAsync(
                        $"Dealership {dealership.TenantId}: skipped, the People lock was not granted or the batch was a deadlock victim {BatchAttempts} times ({e.GetType().Name}).");
                    return null;
                }
                catch (CryptographicException)
                {
                    SkippedDealerships.Add(new Skipped(dealership.TenantId, "keys-do-not-unwrap"));
                    await output.WriteLineAsync($"Dealership {dealership.TenantId}: skipped, its keys do not unwrap (CryptographicException).");
                    return null;
                }
            }
        }

        /// <summary>One batch, in one transaction under the People lock. Returns how many rows were read and the last id.</summary>
        private async Task<(int Read, Guid Last)> BatchAsync(SqlConnection conn, Dealership dealership, Guid? last, bool rowByRow, CancellationToken ct)
        {
            var tenantId = dealership.TenantId;
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var granted = (int)(await ScalarAsync(conn, tx,
                "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @res, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @timeout; SELECT @r;",
                ct, ("@res", PeopleLockResource(tenantId)), ("@timeout", LockTimeoutMilliseconds)))!;
            if (granted < 0)
                throw new LockBusyException();

            var rows = await QueryAsync(conn, tx,
                """
                SELECT TOP (@n) Id, Email, DisplayName, EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, RowVersion
                FROM platform.[User] WITH (UPDLOCK, ROWLOCK)
                WHERE TenantId = @t AND (@last IS NULL OR Id > @last)
                ORDER BY Id
                """, ct,
                r => new Row(r.GetGuid(0), r.GetString(1), r.GetString(2), Bytes(r, 3), Bytes(r, 4), r.IsDBNull(5) ? null : r.GetString(5),
                    Bytes(r, 6), (byte[])r[7]),
                ("@n", BatchSize), ("@t", tenantId), ("@last", (object?)last ?? DBNull.Value));
            if (rows.Count == 0)
            {
                await tx.CommitAsync(ct);
                return (0, default);
            }

            var writes = new List<(Row Row, EncryptedPerson Values, bool Repair)>();
            foreach (var row in rows)
            {
                if (dealership.Excluded.Contains(row.Id))
                    continue;
                var state = StateOf(row);
                bool repair;
                if (state != RowState.Converted)
                {
                    repair = false;
                }
                else if (await NeedsRewriteAsync(dealership, row, ct))
                {
                    repair = true;
                }
                else
                {
                    continue;
                }

                EncryptedPerson values;
                try
                {
                    values = await people.Writer.EncryptAsync(tenantId, row.Id, row.Email, row.DisplayName, ct);
                }
                catch (ArgumentException)
                {
                    // An address written after the pre-check with no fingerprint: left as it was, reported.
                    dealership.Excluded.Add(row.Id);
                    Unconvertible.Add(new Collision(tenantId, row.Id));
                    await output.WriteLineAsync($"Dealership {tenantId}: person {row.Id} has an address with no fingerprint and was left as it was.");
                    continue;
                }

                writes.Add((row, values, repair));
            }

            var written = rowByRow
                ? await WriteOneByOneAsync(conn, tx, dealership, writes, ct)
                : await WriteAllAsync(conn, tx, tenantId, writes, ct);
            await tx.CommitAsync(ct);

            var collided = dealership.Collided.Where(id => !dealership.Reported.Contains(id)).Order().ToList();
            if (collided.Count > 0)
            {
                dealership.Reported.UnionWith(collided);
                Collisions.AddRange(collided.Select(id => new Collision(tenantId, id)));
                await output.WriteLineAsync(
                    $"Dealership {tenantId}: {collided.Count} people were refused by the fingerprint's unique index (another person with that address was written meanwhile); each was left exactly as it was: {string.Join(", ", collided)}.");
            }

            var converted = writes.Count(w => !w.Repair && written.Contains(w.Row.Id));
            var repaired = writes.Count(w => w.Repair && written.Contains(w.Row.Id));
            dealership.ChangedUnderUs += writes.Count(w => !written.Contains(w.Row.Id) && !dealership.Excluded.Contains(w.Row.Id));
            Converted += converted;
            Repaired += repaired;
            if (converted + repaired > 0)
                await output.WriteLineAsync($"Dealership {tenantId}: batch committed, {converted} converted, {repaired} repaired.");
            return (rows.Count, rows[^1].Id);
        }

        /// <summary>Whether a converted row disagrees with its plain values, does not decrypt, or has a fingerprint that does not match.</summary>
        private async Task<bool> NeedsRewriteAsync(Dealership dealership, Row row, CancellationToken ct)
        {
            if (dealership.UnusableKeys.Contains(row.KeyId!))
                return true;
            Person stored;
            try
            {
                stored = await people.Directory.DecryptStoredAsync(dealership.TenantId, row.Id, row.EmailEncrypted!, row.DisplayNameEncrypted!, row.KeyId!, ct);
            }
            catch (DataKeyUnusableException)
            {
                dealership.UnusableKeys.Add(row.KeyId!); // the key itself does not work: one key-store round trip, not one per row
                return true;
            }
            catch (CryptographicException)
            {
                return true;
            }

            if (!string.Equals(stored.Email, row.Email, StringComparison.Ordinal) || !string.Equals(stored.DisplayName, row.DisplayName, StringComparison.Ordinal))
                return true;
            var fingerprint = await people.Fingerprints.TryOfAsync(dealership.TenantId, row.Email, ct);
            return fingerprint is null || !CryptographicOperations.FixedTimeEquals(fingerprint, row.EmailFingerprint);
        }
    }

    /// <summary>One statement for the whole batch; a unique-index refusal rolls back to <see cref="UniqueViolationException"/>.</summary>
    private static async Task<HashSet<Guid>> WriteAllAsync(SqlConnection conn, SqlTransaction tx, Guid tenantId,
        List<(Row Row, EncryptedPerson Values, bool Repair)> writes, CancellationToken ct)
    {
        var written = new HashSet<Guid>();
        if (writes.Count == 0)
            return written;
        var sql = new StringBuilder("""
            DECLARE @v TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY, E varbinary(max) NOT NULL, N varbinary(max) NOT NULL,
                              K nvarchar(100) NOT NULL, F binary(32) NOT NULL, R binary(8) NOT NULL);
            DECLARE @done TABLE (Id uniqueidentifier NOT NULL);
            INSERT @v (Id, E, N, K, F, R) VALUES
            """);
        await using var cmd = new SqlCommand { Connection = conn, Transaction = tx, CommandTimeout = 300 };
        for (var i = 0; i < writes.Count; i++)
        {
            sql.Append(i == 0 ? "\n" : ",\n").Append($"(@i{i}, @e{i}, @n{i}, @k{i}, @f{i}, @r{i})");
            AddWriteParameters(cmd, i.ToString(System.Globalization.CultureInfo.InvariantCulture), writes[i].Row, writes[i].Values);
        }

        sql.Append("""
            ;
            UPDATE u SET u.EmailEncrypted = v.E, u.DisplayNameEncrypted = v.N, u.EncryptionKeyId = v.K, u.EmailFingerprint = v.F
            OUTPUT inserted.Id INTO @done (Id)
            FROM platform.[User] AS u JOIN @v AS v ON v.Id = u.Id
            WHERE u.TenantId = @t AND u.RowVersion = v.R;
            SELECT Id FROM @done;
            """);
        cmd.CommandText = sql.ToString();
        cmd.Parameters.Add(new SqlParameter("@t", SqlDbType.UniqueIdentifier) { Value = tenantId });
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                written.Add(reader.GetGuid(0));
        }
        catch (SqlException e) when (e.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new UniqueViolationException();
        }

        return written;
    }

    /// <summary>One statement per row: a row the unique index refuses is left as it was and reported as a collision; the others are written.</summary>
    private static async Task<HashSet<Guid>> WriteOneByOneAsync(SqlConnection conn, SqlTransaction tx, Dealership dealership,
        List<(Row Row, EncryptedPerson Values, bool Repair)> writes, CancellationToken ct)
    {
        var written = new HashSet<Guid>();
        foreach (var (row, values, _) in writes)
        {
            await using var cmd = new SqlCommand("""
                UPDATE platform.[User] SET EmailEncrypted = @e0, DisplayNameEncrypted = @n0, EncryptionKeyId = @k0, EmailFingerprint = @f0
                WHERE TenantId = @t AND Id = @i0 AND RowVersion = @r0;
                SELECT @@ROWCOUNT;
                """, conn, tx) { CommandTimeout = 300 };
            AddWriteParameters(cmd, "0", row, values);
            cmd.Parameters.Add(new SqlParameter("@t", SqlDbType.UniqueIdentifier) { Value = dealership.TenantId });
            try
            {
                if ((int)(await cmd.ExecuteScalarAsync(ct))! == 1)
                    written.Add(row.Id);
            }
            catch (SqlException e) when (e.Number is 2601 or 2627)
            {
                // A statement-level error: the transaction stays usable (XACT_ABORT is off on this connection).
                dealership.Excluded.Add(row.Id);
                dealership.Collided.Add(row.Id);
            }
        }

        return written;
    }

    private static void AddWriteParameters(SqlCommand cmd, string suffix, Row row, EncryptedPerson values)
    {
        cmd.Parameters.Add(new SqlParameter("@i" + suffix, SqlDbType.UniqueIdentifier) { Value = row.Id });
        cmd.Parameters.Add(new SqlParameter("@e" + suffix, SqlDbType.VarBinary, -1) { Value = values.EmailEncrypted });
        cmd.Parameters.Add(new SqlParameter("@n" + suffix, SqlDbType.VarBinary, -1) { Value = values.DisplayNameEncrypted });
        cmd.Parameters.Add(new SqlParameter("@k" + suffix, SqlDbType.NVarChar, 100) { Value = values.EncryptionKeyId });
        cmd.Parameters.Add(new SqlParameter("@f" + suffix, SqlDbType.Binary, PeopleFingerprints.Size) { Value = values.EmailFingerprint });
        cmd.Parameters.Add(new SqlParameter("@r" + suffix, SqlDbType.Binary, 8) { Value = row.RowVersion });
    }

    // ---------------------------------------------------------------- verify

    /// <summary>
    /// Read only (<c>--verify-people</c>): for every person of every dealership, whether it is converted, whether the decrypted values equal the
    /// plain ones (only before rollout step (c): afterwards the plain columns are not read) and the stored fingerprint the recomputed one;
    /// addresses the fingerprint treats as one; dealerships whose keys do not unwrap; key rows whose dealership does not exist (counted:
    /// row-level security hides their ids); the database collation, and before step (c) the address column's. Never creates a key. Prints
    /// ids and counts only.
    /// </summary>
    public static async Task<Verification> VerifyAsync(string adminConnectionString, MigratorPeople people, TextWriter output, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(output);
        await using var conn = new SqlConnection(adminConnectionString);
        await conn.OpenAsync(ct);
        var databaseCollation = (string?)await ScalarAsync(conn, null, "SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))", ct) ?? "";
        var stepC = await StepCAppliedAsync(conn, ct);
        var stepD = stepC && await ScalarAsync(conn, null, "SELECT COL_LENGTH(N'platform.User', N'Email')", ct) is null;
        var emailCollation = stepC
            ? "(not compared)"
            : (string?)await ScalarAsync(conn, null,
                "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID(N'platform.[User]') AND name = N'Email'", ct) ?? "";
        await output.WriteLineAsync(stepC
            ? $"Collation: database {databaseCollation} (expected {ExpectedCollation})."
            : $"Collation: database {databaseCollation}, addresses {emailCollation} (expected {ExpectedCollation}).");

        // Final review B M1: the people total is read before and after the visit (rows added or removed while counting must not count).
        var peopleBefore = await TotalRowsAsync(conn, "platform.[User]", ct);
        var tenants = await TenantsAsync(adminConnectionString, ct);
        if (!await HasEncryptedColumnsAsync(conn, ct))
        {
            var count = 0;
            foreach (var tenantId in tenants)
            {
                await SetTenantAsync(conn, null, tenantId, ct);
                count += (int)(await ScalarAsync(conn, null, "SELECT COUNT(*) FROM platform.[User] WHERE TenantId = @t", ct, ("@t", tenantId)))!;
            }

            await SetTenantAsync(conn, null, null, ct);
            await output.WriteLineAsync($"The encrypted people columns do not exist yet: {count} people in {tenants.Count} dealerships are not converted.");
            return new Verification { DatabaseCollation = databaseCollation, EmailCollation = emailCollation, ColumnsMissing = true, Dealerships = tenants.Count, People = count };
        }

        // Before step (c) the plain values are the truth and are compared; afterwards they are not even read (the application no longer writes
        // them: a person created afterwards has empty ones, a person renamed afterwards a stale name).
        var plainIsTruth = !stepC;
        var dataKeysBefore = await TotalRowsAsync(conn, "platform.TenantDataKey", ct);
        var fingerprintKeysBefore = await TotalRowsAsync(conn, "platform.TenantFingerprintKey", ct);
        int visibleDataKeys = 0, visibleFingerprintKeys = 0, total = 0, converted = 0;
        List<Collision> unconverted = [], half = [], nameDrift = [], addressDrift = [], unreadable = [], mismatch = [], collisions = [], unconvertible = [];
        List<Guid> keysDoNotUnwrap = [];
        try
        {
            foreach (var tenantId in tenants)
            {
                await SetTenantAsync(conn, null, tenantId, ct);
                visibleDataKeys += (int)(await ScalarAsync(conn, null, "SELECT COUNT(*) FROM platform.TenantDataKey WHERE TenantId = @t", ct, ("@t", tenantId)))!;
                visibleFingerprintKeys += (int)(await ScalarAsync(conn, null, "SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t", ct, ("@t", tenantId)))!;
                var brokenKeys = await ProbeKeysAsync(conn, people, tenantId, true, ct) == KeyProbe.Broken;
                if (brokenKeys)
                    keysDoNotUnwrap.Add(tenantId);

                var rows = await QueryAsync(conn, null,
                    (plainIsTruth ? "SELECT Id, Email, DisplayName," : "SELECT Id, N'' AS Email, N'' AS DisplayName,") + """
                     EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, RowVersion
                    FROM platform.[User] WHERE TenantId = @t ORDER BY Id
                    """, ct,
                    r => new Row(r.GetGuid(0), r.GetString(1), r.GetString(2), Bytes(r, 3), Bytes(r, 4), r.IsDBNull(5) ? null : r.GetString(5),
                        Bytes(r, 6), (byte[])r[7]),
                    ("@t", tenantId));
                total += rows.Count;
                var groups = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
                var unusableKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    var state = StateOf(row);
                    // The address the collision check groups by: the plain one before step (c), the decrypted one afterwards (none for a row
                    // that does not decrypt: it is listed as such).
                    string? address = plainIsTruth ? row.Email : null;
                    if (state == RowState.Unconverted)
                        unconverted.Add(new Collision(tenantId, row.Id));
                    else if (state == RowState.Half)
                        half.Add(new Collision(tenantId, row.Id));
                    else
                    {
                        converted++;
                        Person? stored = null;
                        if (!unusableKeys.Contains(row.KeyId!))
                        {
                            try
                            {
                                stored = await people.Directory.DecryptStoredAsync(tenantId, row.Id, row.EmailEncrypted!, row.DisplayNameEncrypted!, row.KeyId!, ct);
                            }
                            catch (DataKeyUnusableException)
                            {
                                unusableKeys.Add(row.KeyId!);
                            }
                            catch (CryptographicException)
                            {
                            }
                        }

                        if (stored is null)
                        {
                            unreadable.Add(new Collision(tenantId, row.Id));
                        }
                        else
                        {
                            if (plainIsTruth && !string.Equals(stored.DisplayName, row.DisplayName, StringComparison.Ordinal))
                                nameDrift.Add(new Collision(tenantId, row.Id));
                            if (plainIsTruth && !string.Equals(stored.Email, row.Email, StringComparison.Ordinal))
                                addressDrift.Add(new Collision(tenantId, row.Id));
                            if (!plainIsTruth)
                                address = stored.Email;
                            if (!brokenKeys)
                            {
                                byte[]? expected = null;
                                try
                                {
                                    expected = await people.Fingerprints.TryOfAsync(tenantId, stored.Email, ct);
                                }
                                catch (ArgumentException)
                                {
                                }

                                if (expected is null || !CryptographicOperations.FixedTimeEquals(expected, row.EmailFingerprint))
                                    mismatch.Add(new Collision(tenantId, row.Id));
                            }
                        }
                    }

                    if (address is null)
                        continue;
                    try
                    {
                        var normalized = PeopleFingerprints.Normalize(address);
                        if (!groups.TryGetValue(normalized, out var ids))
                            groups[normalized] = ids = [];
                        ids.Add(row.Id);
                    }
                    catch (ArgumentException)
                    {
                        unconvertible.Add(new Collision(tenantId, row.Id));
                    }
                }

                collisions.AddRange(groups.Values.Where(g => g.Count > 1).SelectMany(g => g.Order()).Select(id => new Collision(tenantId, id)));
            }
        }
        finally
        {
            await ClearTenantAsync(conn);
        }

        var dataKeysAfter = await TotalRowsAsync(conn, "platform.TenantDataKey", ct);
        var fingerprintKeysAfter = await TotalRowsAsync(conn, "platform.TenantFingerprintKey", ct);
        var peopleAfter = await TotalRowsAsync(conn, "platform.[User]", ct);
        var report = new Verification
        {
            DatabaseCollation = databaseCollation,
            EmailCollation = emailCollation,
            StepCApplied = stepC,
            StepDApplied = stepD,
            Dealerships = tenants.Count,
            People = total,
            Converted = converted,
            Unconverted = unconverted,
            HalfConverted = half,
            NameDrift = nameDrift,
            AddressDrift = addressDrift,
            Unreadable = unreadable,
            FingerprintMismatch = mismatch,
            Collisions = collisions,
            Unconvertible = unconvertible,
            KeysDoNotUnwrap = keysDoNotUnwrap,
            OrphanedDataKeys = Math.Max(0, Math.Max(dataKeysBefore, dataKeysAfter) - visibleDataKeys),
            OrphanedFingerprintKeys = Math.Max(0, Math.Max(fingerprintKeysBefore, fingerprintKeysAfter) - visibleFingerprintKeys),
            // A person present at both counts and in no listed dealership is counted; one added or removed while counting is not.
            OutsideEveryDealership = Math.Max(0, Math.Min(peopleBefore, peopleAfter) - total),
        };
        await WriteVerificationAsync(output, report, plainIsTruth, dataKeysBefore != dataKeysAfter || fingerprintKeysBefore != fingerprintKeysAfter);
        return report;
    }

    private static async Task WriteVerificationAsync(TextWriter output, Verification v, bool plainIsTruth, bool keysChanged)
    {
        await output.WriteLineAsync(
            $"People: {v.People} in {v.Dealerships} dealerships; {v.Converted} converted, {v.Unconverted.Count} not converted, {v.HalfConverted.Count} half converted.");
        if (!plainIsTruth)
        {
            await output.WriteLineAsync("Rollout step (c) is applied: decrypted values are not compared with the plain columns.");
            if (v.StepDApplied)
                await output.WriteLineAsync("Rollout step (d) is applied: the plain columns are gone.");
        }

        await ListAsync(output, "Not converted", v.Unconverted);
        await ListAsync(output, "Half converted (unreadable to the application)", v.HalfConverted);
        await ListAsync(output, "Name differs from the plain name", v.NameDrift);
        await ListAsync(output, "Address differs from the plain address", v.AddressDrift);
        await ListAsync(output, "Does not decrypt", v.Unreadable);
        await ListAsync(output, "Fingerprint does not match the address", v.FingerprintMismatch);
        await ListAsync(output, "Share an address once addresses are normalised (fingerprint collision)", v.Collisions);
        await ListAsync(output, "Address has no fingerprint (empty or ill-formed Unicode)", v.Unconvertible);
        if (v.KeysDoNotUnwrap.Count > 0)
            await output.WriteLineAsync($"Dealerships whose keys do not unwrap: {v.KeysDoNotUnwrap.Count}: {string.Join(", ", v.KeysDoNotUnwrap)}.");
        await output.WriteLineAsync(
            $"Key rows whose dealership does not exist (accepted, not deleted; row-level security hides their ids): {v.OrphanedDataKeys} data keys, {v.OrphanedFingerprintKeys} fingerprint keys"
            + (keysChanged ? " (keys were created while counting: approximate)." : "."));
        if (v.OutsideEveryDealership > 0)
            await output.WriteLineAsync(
                $"People of no dealership in platform.Tenant (row-level security hides them from every session, so nothing here checked them): {v.OutsideEveryDealership}.");
        if (v.CollationDiffers)
            await output.WriteLineAsync($"Warning: the collation is not {ExpectedCollation}. Nothing here depends on it; it is reported only.");
        await output.WriteLineAsync(v.Clean ? "People verification: clean." : "People verification: FAILED.");
    }

    private static async Task ListAsync(TextWriter output, string what, IReadOnlyList<Collision> people)
    {
        if (people.Count == 0)
            return;
        await output.WriteLineAsync($"{what}: {people.Count}.");
        foreach (var dealership in people.GroupBy(p => p.TenantId))
            await output.WriteLineAsync($"  Dealership {dealership.Key}: {string.Join(", ", dealership.Select(p => p.UserId))}.");
    }

    // ---------------------------------------------------------------- shared

    /// <summary>
    /// THE signal (people data encryption Task 7, replacing Task 6's "the plain index exists"): whether rollout step (c) is applied, that is
    /// whether <c>platform.User.EmailFingerprint</c> is NOT NULL (migration <c>PeopleEncryptedRequired</c>). Before it the plain columns hold the
    /// truth about a person (the only build that writes one side and not the other renames in the plain column only), so the backfill converts
    /// from them and repairs converted rows that disagree. From it on nobody can be unconverted and the application no longer writes the plain
    /// columns, so the migrator does no people work and nothing is compared with them.
    /// </summary>
    public static async Task<bool> StepCAppliedAsync(SqlConnection conn, CancellationToken ct) =>
        await ScalarAsync(conn, null, "SELECT COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull')", ct) is int allowsNull
        && allowsNull == 0;

    private static async Task<bool> HasEncryptedColumnsAsync(SqlConnection conn, CancellationToken ct) =>
        await ScalarAsync(conn, null, "SELECT COL_LENGTH(N'platform.User', N'EmailEncrypted')", ct) is not null;

    private static async Task<int> TotalRowsAsync(SqlConnection conn, string table, CancellationToken ct) =>
        Convert.ToInt32(await ScalarAsync(conn, null,
            "SELECT ISNULL(SUM(row_count), 0) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(@table) AND index_id IN (0, 1)", ct, ("@table", table)),
            System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Every dealership's id. <c>platform.Tenant</c> shows every row only to members of dp_platform, so a temporary, login-less member reads the
    /// list, inside a transaction that is rolled back: the user never exists outside it, even if the process dies half way.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> TenantsAsync(string adminConnectionString, CancellationToken ct)
    {
        var user = "dp_migration_people_" + Guid.NewGuid().ToString("N")[..12];
        var conn = new SqlConnection(adminConnectionString);
        var clean = false;
        try
        {
            await conn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            var tenants = await QueryAsync(conn, tx, $"""
                DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
                CREATE USER [{user}] WITHOUT LOGIN;
                ALTER ROLE dp_platform ADD MEMBER [{user}];
                EXECUTE AS USER = N'{user}';
                INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
                REVERT;
                SELECT Id FROM @Tenants ORDER BY Id;
                """, ct, r => r.GetGuid(0));
            await tx.RollbackAsync(ct);
            clean = true;
            return tenants;
        }
        finally
        {
            // A failure between EXECUTE AS and REVERT would leave this connection impersonating: never return it to the pool.
            if (!clean)
                SqlConnection.ClearPool(conn);
            await conn.DisposeAsync();
        }
    }

    /// <summary>Clears the dealership from SESSION_CONTEXT at the end, best effort (the connection is not reused either way).</summary>
    private static async Task ClearTenantAsync(SqlConnection conn)
    {
        if (conn.State != ConnectionState.Open)
            return;
        try
        {
            await SetTenantAsync(conn, null, null, CancellationToken.None);
        }
        catch (SqlException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task SetTenantAsync(SqlConnection conn, SqlTransaction? tx, Guid? tenantId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("EXEC sys.sp_set_session_context @key = N'TenantId', @value = @t;", conn, tx);
        cmd.Parameters.Add(new SqlParameter("@t", SqlDbType.UniqueIdentifier) { Value = (object?)tenantId ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ScalarAsync(SqlConnection conn, SqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 300 };
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        var value1 = await cmd.ExecuteScalarAsync(ct);
        return value1 is DBNull ? null : value1;
    }

    private static async Task<List<T>> QueryAsync<T>(SqlConnection conn, SqlTransaction? tx, string sql, CancellationToken ct, Func<SqlDataReader, T> map,
        params (string Name, object Value)[] args)
    {
        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 300 };
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct))
            rows.Add(map(reader));
        return rows;
    }

    private static byte[]? Bytes(SqlDataReader r, int i) => r.IsDBNull(i) ? null : (byte[])r[i];

    /// <summary>0 not converted, 1 half converted, 2 converted (as <see cref="RowState"/>), computed by the database.</summary>
    private const string StateColumn =
        "CASE WHEN EmailEncrypted IS NULL AND DisplayNameEncrypted IS NULL AND (EncryptionKeyId IS NULL OR EncryptionKeyId = N'') AND EmailFingerprint IS NULL THEN 0 "
        + "WHEN " + NotFullyConverted + " THEN 1 ELSE 2 END";

    private enum RowState { Unconverted = 0, Half = 1, Converted = 2 }

    private static RowState StateOf(Row row)
    {
        var set = (row.EmailEncrypted is not null ? 1 : 0) + (row.DisplayNameEncrypted is not null ? 1 : 0)
                  + (!string.IsNullOrEmpty(row.KeyId) ? 1 : 0) + (row.EmailFingerprint is not null ? 1 : 0);
        return set switch { 0 => RowState.Unconverted, 4 => RowState.Converted, _ => RowState.Half };
    }

    private sealed record Row(Guid Id, string Email, string DisplayName, byte[]? EmailEncrypted, byte[]? DisplayNameEncrypted, string? KeyId,
        byte[]? EmailFingerprint, byte[] RowVersion);

    private sealed class Dealership(Guid tenantId, HashSet<Guid> excluded)
    {
        public Guid TenantId { get; } = tenantId;
        public HashSet<Guid> Excluded { get; } = excluded;
        public HashSet<Guid> Collided { get; } = [];
        public HashSet<Guid> Reported { get; } = [];
        public HashSet<string> UnusableKeys { get; } = new(StringComparer.Ordinal);
        public int ChangedUnderUs { get; set; }
    }

    private sealed class LockBusyException : Exception;

    private sealed class UniqueViolationException : Exception;
}
