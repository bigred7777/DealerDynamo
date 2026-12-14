using System.Data;
using System.Data.SqlTypes;
using System.Security.Cryptography;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;

namespace DealerPlatform.Data.Tests.Platform;

/// <summary>
/// People data encryption, Task 1 (rollout step (a)): the new nullable columns of <c>platform.User</c>, the filtered unique fingerprint index,
/// the per-dealership fingerprint key table, <c>identity.Invite.EmailFingerprint</c> and the three successor procedures, which nothing calls yet.
/// </summary>
[Collection("sql")]
public class PeopleColumnsTests(SqlServerFixture sql)
{
    private const int InvalidInvite = 50046;

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static byte[] Fingerprint() => RandomNumberGenerator.GetBytes(32);

    private static bool IsDuplicateKey(SqlException e) => e.Number is 2601 or 2627;

    /// <summary>Inserts a person as the admin login with the tenant pinned (RLS still applies), with the given fingerprint.</summary>
    private async Task<Guid> PersonAsync(Guid tenantId, string email, byte[]? fingerprint, string status = "Invited")
    {
        var id = Guid.NewGuid();
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString, tenantId);
        // Hand-built on purpose: these schema tests choose the fingerprint (or none) to exercise the columns and indexes themselves.
        await Db.ExecAsync(conn, """
            INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, EmailFingerprint, CreatedAt, UpdatedAt)
            VALUES (@id, @t, @e, N'Pat Example', @s, @f, SYSUTCDATETIME(), SYSUTCDATETIME());
            """, ("@id", id), ("@t", tenantId), ("@e", email), ("@s", status), ("@f", (object?)fingerprint ?? SqlBinary.Null));
        return id;
    }

    private async Task SetPersonAsync(Guid tenantId, Guid userId, string column, object? value)
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString, tenantId);
        await Db.ExecAsync(conn, $"UPDATE platform.[User] SET {column} = @v WHERE TenantId = @t AND Id = @id",
            ("@v", value ?? SqlBinary.Null), ("@t", tenantId), ("@id", userId));
    }

    private async Task<byte[]> CreateInviteV2Async(Guid tenantId, Guid userId)
    {
        await using var app = await Db.OpenAsync(sql.AppConnectionString, tenantId);
        await using var cmd = new SqlCommand("[identity].usp_CreateInviteV2", app) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@UserId", userId);
        var raw = cmd.Parameters.Add(new SqlParameter("@RawToken", SqlDbType.VarBinary, 32) { Direction = ParameterDirection.Output });
        await cmd.ExecuteNonQueryAsync();
        return (byte[])raw.Value;
    }

    /// <summary>An invitation made by today's procedure, which knows nothing of fingerprints.</summary>
    private async Task CreateInviteV1Async(Guid tenantId, Guid userId)
    {
        await using var app = await Db.OpenAsync(sql.AppConnectionString, tenantId);
        await Db.ExecAsync(app, "DECLARE @raw VARBINARY(32); EXEC [identity].usp_CreateInvite @UserId = @u, @RawToken = @raw OUTPUT;", ("@u", userId));
    }

    private async Task<(Guid Id, string Email, byte[]? Fingerprint, byte[] TokenHash, DateTime? UsedAt)> InviteOfAsync(Guid tenantId, Guid userId)
    {
        var row = (await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT Id, Email, EmailFingerprint, TokenHash, UsedAt FROM [identity].Invite WHERE TenantId = @t AND UserId = @u AND UsedAt IS NULL",
            ("@t", tenantId), ("@u", userId))).Single();
        return ((Guid)row[0]!, (string)row[1]!, (byte[]?)row[2], (byte[])row[3]!, (DateTime?)row[4]);
    }

    private async Task<Guid> AccountAsync()
    {
        var id = Guid.NewGuid();
        await Db.ExecAsync(sql.AdminConnectionString, """
            INSERT [identity].Account (Id, IsPlatformOperator, CreatedAt, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
            VALUES (@id, 0, SYSUTCDATETIME(), 0, 0, 0, 0, 0);
            """, ("@id", id));
        return id;
    }

    private async Task AcceptV2Async(Guid inviteId, Guid accountId, byte[]? fingerprint)
    {
        await using var conn = await Db.OpenAsync(sql.IdentityConnectionString);
        await using var cmd = new SqlCommand("platform.usp_AcceptInviteLinkV2", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@InviteId", inviteId);
        cmd.Parameters.AddWithValue("@AccountId", accountId);
        cmd.Parameters.Add(new SqlParameter("@EmailFingerprint", SqlDbType.Binary, 32) { Value = (object?)fingerprint ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(string Status, string? Subject)> PersonStateAsync(Guid tenantId, Guid userId)
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString, tenantId);
        var row = (await Db.QueryAsync(conn,
            "SELECT Status, IdentityProviderSubject FROM platform.[User] WHERE TenantId = @t AND Id = @id", ("@t", tenantId), ("@id", userId))).Single();
        return ((string)row[0]!, (string?)row[1]);
    }

    [Fact]
    public async Task New_people_columns_are_nullable_and_the_fingerprint_index_is_unique_and_filtered()
    {
        var columns = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT c.name, TYPE_NAME(c.user_type_id), c.max_length, c.is_nullable
                FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'platform.[User]')
                  AND c.name IN (N'EmailEncrypted', N'DisplayNameEncrypted', N'EncryptionKeyId', N'EmailFingerprint')
                ORDER BY c.name;
                """))
            .Select(r => $"{r[0]} {r[1]} {r[2]} {r[3]}").ToArray();
        Assert.Equal(new[]
        {
            "DisplayNameEncrypted varbinary -1 True", "EmailEncrypted varbinary -1 True", "EmailFingerprint binary 32 True",
            "EncryptionKeyId nvarchar 200 True",
        }, columns);

        var index = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT i.is_unique, i.has_filter, i.filter_definition,
                       (SELECT STRING_AGG(COL_NAME(ic.object_id, ic.column_id), N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                        FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id)
                FROM sys.indexes i WHERE i.object_id = OBJECT_ID(N'platform.[User]') AND i.name = N'UX_User_Tenant_EmailFingerprint';
                """)).Single();
        Assert.Equal(true, index[0]);
        Assert.Equal(true, index[1]);
        Assert.Equal("([EmailFingerprint] IS NOT NULL)", index[2]);
        Assert.Equal("TenantId,EmailFingerprint", index[3]);
        // The plain index stays until Task 7.
        Assert.Equal(1, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'platform.[User]') AND name = N'IX_User_TenantId_Email' AND is_unique = 1"))!);

        var (a, _) = await TestData.SeedTenantAsync(sql, "Fp A " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Fp B " + Unique());

        // Two people without a fingerprint coexist (every person until the backfill).
        await PersonAsync(a, $"n1{Unique()}@example.com", null);
        await PersonAsync(a, $"n2{Unique()}@example.com", null);

        // One fingerprint twice in one dealership is refused, whatever the plain addresses say.
        var fingerprint = Fingerprint();
        await PersonAsync(a, $"f1{Unique()}@example.com", fingerprint);
        var e = await Assert.ThrowsAsync<SqlException>(() => PersonAsync(a, $"f2{Unique()}@example.com", fingerprint));
        Assert.True(IsDuplicateKey(e), $"expected a duplicate key, got {e.Number}: {e.Message}");

        // The same fingerprint in another dealership is accepted.
        await PersonAsync(b, $"f3{Unique()}@example.com", fingerprint);
    }

    /// <summary>
    /// Today's rule for one address, recorded in <see cref="AddressIndexVectors"/> on 14 Dec 2026, re-checked against the plain index while it
    /// exists. Task 7 drops <c>IX_User_TenantId_Email</c> and removes this test with it.
    /// </summary>
    [Fact]
    public async Task Recorded_address_vectors_match_the_plain_index()
    {
        Assert.Equal(AddressIndexVectors.DatabaseCollation,
            await Db.ScalarAsync(sql.AdminConnectionString, "SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))"));
        Assert.Equal(AddressIndexVectors.EmailColumnCollation, await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID(N'platform.[User]') AND name = N'Email'"));

        // Every pair is two different strings (ordinal): an editor that normalised the file to form C would silently make the composed and
        // decomposed pair identical, and this test and the fingerprint's vector test would then pass on nothing. The file writes every
        // non-ASCII character as an escape for that reason.
        Assert.All(AddressIndexVectors.All, v => Assert.False(string.Equals(v.First, v.Second, StringComparison.Ordinal), v.Name));

        var problems = new List<string>();
        foreach (var vector in AddressIndexVectors.All)
        {
            var (tenant, _) = await TestData.SeedTenantAsync(sql, "Vec " + Unique());
            await PersonAsync(tenant, vector.First, null);
            bool refused;
            try
            {
                await PersonAsync(tenant, vector.Second, null);
                refused = false;
            }
            catch (SqlException e) when (IsDuplicateKey(e))
            {
                refused = true;
            }

            if (refused != vector.IndexRefuses)
                problems.Add($"{vector.Name}: index refuses = {refused}, recorded {vector.IndexRefuses}");

            // The application's lookup before Task 3 (AdminEndpoints.PersonWithAddressAsync at 6ab4a1d), with the first stored alone.
            var (alone, _) = await TestData.SeedTenantAsync(sql, "Vec " + Unique());
            await PersonAsync(alone, vector.First, null);
            await using var conn = await Db.OpenAsync(sql.AdminConnectionString, alone);
            await using var lookup = new SqlCommand("SELECT COUNT(*) FROM platform.[User] WHERE TenantId = @t AND UPPER(Email) = @upper", conn);
            lookup.Parameters.AddWithValue("@t", alone);
            lookup.Parameters.Add(new SqlParameter("@upper", System.Data.SqlDbType.NVarChar, 320) { Value = vector.Second.Trim().ToUpperInvariant() });
            var same = (int)(await lookup.ExecuteScalarAsync())! > 0;
            if (same != vector.LookupSameBeforeTask3)
                problems.Add($"{vector.Name}: lookup before Task 3 says same = {same}, recorded {vector.LookupSameBeforeTask3}");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task Fingerprint_key_table_is_under_row_level_security_and_insert_only_for_the_app_login()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Key A " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Key B " + Unique());
        var (c, _) = await TestData.SeedTenantAsync(sql, "Key C " + Unique());
        const string insert = """
            INSERT platform.TenantFingerprintKey (Id, TenantId, KeyId, WrappedKey, KekId, ActivatedAt, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, @k, @w, N'kek-test', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());
            """;
        await using (var app = await Db.OpenAsync(sql.AppConnectionString, a))
            await Db.ExecAsync(app, insert, ("@t", a), ("@k", "fpk-" + Unique()), ("@w", RandomNumberGenerator.GetBytes(64)));

        await using (var app = await Db.OpenAsync(sql.AppConnectionString, b))
        {
            Assert.Equal(0, (int)(await Db.ScalarAsync(app, "SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", a)))!);
            // Writing another dealership's key is blocked by the tenant predicate (C has none yet, so no unique index answers first).
            var blocked = await Assert.ThrowsAsync<SqlException>(() =>
                Db.ExecAsync(app, insert, ("@t", c), ("@k", "fpk-" + Unique()), ("@w", RandomNumberGenerator.GetBytes(64))));
            Assert.True(Db.IsBlockPredicate(blocked), $"expected a block predicate, got {blocked.Number}: {blocked.Message}");
        }

        await using (var app = await Db.OpenAsync(sql.AppConnectionString, a))
        {
            Assert.Equal(1, (int)(await Db.ScalarAsync(app, "SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", a)))!);
            foreach (var statement in new[]
                     {
                         "UPDATE platform.TenantFingerprintKey SET KekId = KekId WHERE TenantId = @t",
                         "DELETE platform.TenantFingerprintKey WHERE TenantId = @t",
                     })
            {
                var denied = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(app, statement, ("@t", a)));
                Assert.True(Db.IsPermissionDenied(denied), $"{statement}: expected permission denied, got {denied.Number}: {denied.Message}");
            }
        }

        Assert.Equal("ReadInsert", await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'TenantFingerprintKey'"));
        Assert.Equal(4, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM sys.security_predicates WHERE target_object_id = OBJECT_ID(N'platform.TenantFingerprintKey')"))!);
    }

    [Fact]
    public async Task A_second_fingerprint_key_for_one_dealership_is_refused()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Key2 " + Unique());
        const string insert = """
            INSERT platform.TenantFingerprintKey (Id, TenantId, KeyId, WrappedKey, KekId, ActivatedAt, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, @k, @w, N'kek-test', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());
            """;
        await using var app = await Db.OpenAsync(sql.AppConnectionString, a);
        await Db.ExecAsync(app, insert, ("@t", a), ("@k", "fpk-" + Unique()), ("@w", RandomNumberGenerator.GetBytes(64)));
        var e = await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(app, insert, ("@t", a), ("@k", "fpk-" + Unique()), ("@w", RandomNumberGenerator.GetBytes(64))));
        Assert.True(IsDuplicateKey(e), $"expected a duplicate key, got {e.Number}: {e.Message}");
    }

    [Fact]
    public async Task Create_invite_v2_copies_the_address_and_the_fingerprint()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var email = $"inv{Unique()}@example.com";
        var fingerprint = Fingerprint();
        var person = await PersonAsync(a, email, fingerprint);

        var raw = await CreateInviteV2Async(a, person);
        var invite = await InviteOfAsync(a, person);
        Assert.Equal(email, invite.Email);
        Assert.Equal(fingerprint, invite.Fingerprint);
        Assert.Equal(SHA256.HashData(raw), invite.TokenHash);

        // A second invitation replaces the first, as today.
        await CreateInviteV2Async(a, person);
        Assert.Equal(1, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM [identity].Invite WHERE TenantId = @t AND UserId = @u", ("@t", a), ("@u", person)))!);

        // A person not converted yet: the invitation has no fingerprint.
        var plain = await PersonAsync(a, $"plain{Unique()}@example.com", null);
        await CreateInviteV2Async(a, plain);
        Assert.Null((await InviteOfAsync(a, plain)).Fingerprint);

        // The errors of usp_CreateInvite.
        await using (var noTenant = await Db.OpenAsync(sql.AppConnectionString))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(noTenant,
                "DECLARE @raw VARBINARY(32); EXEC [identity].usp_CreateInviteV2 @UserId = @u, @RawToken = @raw OUTPUT;", ("@u", person)));
            Assert.Equal(50040, e.Number);
        }

        var unknown = await Assert.ThrowsAsync<SqlException>(() => CreateInviteV2Async(a, Guid.NewGuid()));
        Assert.Equal(50041, unknown.Number);
        var active = await PersonAsync(a, $"act{Unique()}@example.com", Fingerprint(), status: "Active");
        var notAwaiting = await Assert.ThrowsAsync<SqlException>(() => CreateInviteV2Async(a, active));
        Assert.Equal(50045, notAwaiting.Number);
    }

    /// <summary>The combinations of which side holds a fingerprint (rulings of 14 Dec 2026).</summary>
    public enum Sides
    {
        Both,
        InviteOnly,
        PersonOnly,
        Neither,
    }

    /// <summary>A person, an invitation whose sides hold fingerprints as <paramref name="sides"/> says, and an account.</summary>
    private async Task<(Guid Tenant, Guid Person, Guid Invite, Guid Account, byte[] Fingerprint)> InvitedAsync(Sides sides)
    {
        var (tenant, _) = await TestData.SeedTenantAsync(sql, "Acc " + Unique());
        var fingerprint = Fingerprint();
        var personHasOne = sides is Sides.Both or Sides.PersonOnly;
        var inviteHasOne = sides is Sides.Both or Sides.InviteOnly;
        var person = await PersonAsync(tenant, $"acc{Unique()}@example.com", inviteHasOne ? fingerprint : null);
        if (inviteHasOne)
            await CreateInviteV2Async(tenant, person);
        else
            await CreateInviteV1Async(tenant, person);
        await SetPersonAsync(tenant, person, "EmailFingerprint", personHasOne ? fingerprint : null);
        var invite = await InviteOfAsync(tenant, person);
        Assert.Equal(inviteHasOne, invite.Fingerprint is not null);
        return (tenant, person, invite.Id, await AccountAsync(), fingerprint);
    }

    private async Task AssertAcceptedAsync(Guid tenant, Guid person, Guid inviteId, Guid account, string label)
    {
        var (status, subject) = await PersonStateAsync(tenant, person);
        Assert.True(status == "Active" && subject == account.ToString("D").ToLowerInvariant(), $"{label}: person {status} {subject}");
        Assert.NotNull(await Db.ScalarAsync(sql.AdminConnectionString, "SELECT UsedAt FROM [identity].Invite WHERE Id = @i", ("@i", inviteId)));
    }

    private async Task AssertRefusedAsync(Func<Task> accept, Guid tenant, Guid person, Guid inviteId, string label)
    {
        var e = await Assert.ThrowsAsync<SqlException>(accept);
        Assert.True(e.Number == InvalidInvite, $"{label}: expected 50046, got {e.Number}: {e.Message}");
        var (status, subject) = await PersonStateAsync(tenant, person);
        Assert.True(status == "Invited" && subject is null, $"{label}: person changed to {status} {subject}");
        Assert.True(await Db.ScalarAsync(sql.AdminConnectionString, "SELECT UsedAt FROM [identity].Invite WHERE Id = @i", ("@i", inviteId)) is null,
            $"{label}: the invitation was used");
    }

    [Fact]
    public async Task Accept_invite_v2_matches_on_fingerprint_and_falls_back_to_the_plain_address_only_where_a_fingerprint_is_missing()
    {
        // Every side that holds a fingerprint must equal the parameter; a NULL parameter fails every such check.
        foreach (var sides in new[] { Sides.Both, Sides.InviteOnly, Sides.PersonOnly })
        {
            foreach (var (label, wrong) in new[] { ("wrong", (byte[]?)Fingerprint()), ("null", null) })
            {
                var r = await InvitedAsync(sides);
                await AssertRefusedAsync(() => AcceptV2Async(r.Invite, r.Account, wrong), r.Tenant, r.Person, r.Invite, $"{sides} {label} fingerprint");
            }

            var ok = await InvitedAsync(sides);
            await AcceptV2Async(ok.Invite, ok.Account, ok.Fingerprint);
            await AssertAcceptedAsync(ok.Tenant, ok.Person, ok.Invite, ok.Account, $"{sides} matching fingerprint");
        }

        // Both sides hold a fingerprint: the plain addresses are not compared.
        var both = await InvitedAsync(Sides.Both);
        await SetPersonAsync(both.Tenant, both.Person, "Email", $"moved{Unique()}@example.com");
        await AcceptV2Async(both.Invite, both.Account, both.Fingerprint);
        await AssertAcceptedAsync(both.Tenant, both.Person, both.Invite, both.Account, "Both, plain addresses differ");

        // Where a side has none, the plain addresses must also match, as today.
        foreach (var sides in new[] { Sides.InviteOnly, Sides.PersonOnly, Sides.Neither })
        {
            var moved = await InvitedAsync(sides);
            await SetPersonAsync(moved.Tenant, moved.Person, "Email", $"moved{Unique()}@example.com");
            await AssertRefusedAsync(() => AcceptV2Async(moved.Invite, moved.Account, moved.Fingerprint), moved.Tenant, moved.Person, moved.Invite,
                $"{sides} plain addresses differ");
        }

        // Neither side holds one: the plain addresses decide, whatever the parameter (no fingerprint check applies).
        foreach (var (label, parameter) in new[] { ("any", (byte[]?)Fingerprint()), ("null", null) })
        {
            var neither = await InvitedAsync(Sides.Neither);
            await AcceptV2Async(neither.Invite, neither.Account, parameter);
            await AssertAcceptedAsync(neither.Tenant, neither.Person, neither.Invite, neither.Account, $"Neither, {label} fingerprint");
        }

        // The other errors of usp_AcceptInviteLink: a used invitation, an operator account, a tenant already in SESSION_CONTEXT.
        var used = await InvitedAsync(Sides.Both);
        await AcceptV2Async(used.Invite, used.Account, used.Fingerprint);
        var second = await AccountAsync();
        var again = await Assert.ThrowsAsync<SqlException>(() => AcceptV2Async(used.Invite, second, used.Fingerprint));
        Assert.Equal(InvalidInvite, again.Number);

        var op = await InvitedAsync(Sides.Both);
        await Db.ExecAsync(sql.AdminConnectionString, "UPDATE [identity].Account SET IsPlatformOperator = 1 WHERE Id = @a", ("@a", op.Account));
        await AssertRefusedAsync(() => AcceptV2Async(op.Invite, op.Account, op.Fingerprint), op.Tenant, op.Person, op.Invite, "operator account");

        var pinned = await InvitedAsync(Sides.Both);
        await using (var conn = await Db.OpenAsync(sql.IdentityConnectionString, pinned.Tenant))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn,
                "EXEC platform.usp_AcceptInviteLinkV2 @InviteId = @i, @AccountId = @a, @EmailFingerprint = @f",
                ("@i", pinned.Invite), ("@a", pinned.Account), ("@f", pinned.Fingerprint)));
            Assert.Equal(50047, e.Number);
        }
    }

    private sealed record TenantV2(Guid TenantId, Guid AdminUserId, string Name, byte[] EmailEncrypted, byte[] DisplayNameEncrypted, string KeyId,
        byte[] Fingerprint, string? AdminEmail, string? AdminDisplayName);

    private static TenantV2 NewTenantV2() => new(Guid.NewGuid(), Guid.NewGuid(), "V2 " + Unique(), RandomNumberGenerator.GetBytes(60),
        RandomNumberGenerator.GetBytes(50), "dek-test-" + Unique(), Fingerprint(), $"  admin{Unique()}@example.com ", " Robin Example ");

    private static SqlCommand CreateTenantV2Command(SqlConnection conn, TenantV2 v, out SqlParameter token)
    {
        var cmd = new SqlCommand("platform.usp_CreateTenantV2", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(new SqlParameter("@TenantId", SqlDbType.UniqueIdentifier) { Value = v.TenantId == Guid.Empty ? DBNull.Value : v.TenantId });
        cmd.Parameters.Add(new SqlParameter("@AdminUserId", SqlDbType.UniqueIdentifier) { Value = v.AdminUserId == Guid.Empty ? DBNull.Value : v.AdminUserId });
        cmd.Parameters.AddWithValue("@Name", v.Name);
        cmd.Parameters.AddWithValue("@PlanCode", "crm");
        cmd.Parameters.AddWithValue("@RooftopName", "Main");
        cmd.Parameters.AddWithValue("@DealerCode", "V2");
        cmd.Parameters.AddWithValue("@TimeZone", "UTC");
        cmd.Parameters.Add(new SqlParameter("@AdminEmailEncrypted", SqlDbType.VarBinary, -1) { Value = (object?)v.EmailEncrypted ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@AdminDisplayNameEncrypted", SqlDbType.VarBinary, -1) { Value = (object?)v.DisplayNameEncrypted ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@AdminEncryptionKeyId", SqlDbType.NVarChar, 100) { Value = (object?)v.KeyId ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@AdminEmailFingerprint", SqlDbType.Binary, 32) { Value = (object?)v.Fingerprint ?? DBNull.Value });
        token = cmd.Parameters.Add(new SqlParameter("@InviteToken", SqlDbType.VarBinary, 32) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SqlParameter("@AdminEmail", SqlDbType.NVarChar, 320) { Value = (object?)v.AdminEmail ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@AdminDisplayName", SqlDbType.NVarChar, 100) { Value = (object?)v.AdminDisplayName ?? DBNull.Value });
        return cmd;
    }

    [Fact]
    public async Task Create_tenant_v2_writes_plain_and_encrypted_values_under_the_supplied_ids()
    {
        var v = NewTenantV2();
        byte[] raw;
        await using (var conn = await Db.OpenAsync(sql.PlatformConnectionString))
        {
            await using var cmd = CreateTenantV2Command(conn, v, out var token);
            await cmd.ExecuteNonQueryAsync();
            raw = (byte[])token.Value;
            // The connection is bound to the new tenant.
            Assert.Equal(v.TenantId, await Db.ScalarAsync(conn, "SELECT CAST(SESSION_CONTEXT(N'TenantId') AS uniqueidentifier)"));
        }

        await using var admin = await Db.OpenAsync(sql.AdminConnectionString, v.TenantId);
        Assert.Equal("Trial", await Db.ScalarAsync(admin, "SELECT Status FROM platform.Tenant WHERE Id = @t", ("@t", v.TenantId)));
        var person = (await Db.QueryAsync(admin, """
            SELECT Email, DisplayName, EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, Status, IdentityProviderSubject
            FROM platform.[User] WHERE TenantId = @t
            """, ("@t", v.TenantId))).Single();
        Assert.Equal(v.AdminEmail!.Trim(), person[0]);
        Assert.Equal(v.AdminDisplayName!.Trim(), person[1]);
        Assert.Equal(v.EmailEncrypted, person[2]);
        Assert.Equal(v.DisplayNameEncrypted, person[3]);
        Assert.Equal(v.KeyId, person[4]);
        Assert.Equal(v.Fingerprint, person[5]);
        Assert.Equal("Invited", person[6]);
        Assert.Null(person[7]);
        Assert.Equal(1, (int)(await Db.ScalarAsync(admin,
            "SELECT COUNT(*) FROM platform.[User] WHERE TenantId = @t AND Id = @u", ("@t", v.TenantId), ("@u", v.AdminUserId)))!);
        Assert.Equal(1, (int)(await Db.ScalarAsync(admin, """
            SELECT COUNT(*) FROM platform.UserRooftopRole urr JOIN platform.Role r ON r.TenantId = urr.TenantId AND r.Id = urr.RoleId
            WHERE urr.TenantId = @t AND urr.UserId = @u AND r.TemplateCode = N'GroupAdmin'
            """, ("@t", v.TenantId), ("@u", v.AdminUserId)))!);

        // The invitation came from usp_CreateInviteV2: plain address and fingerprint.
        var invite = await InviteOfAsync(v.TenantId, v.AdminUserId);
        Assert.Equal(v.AdminEmail.Trim(), invite.Email);
        Assert.Equal(v.Fingerprint, invite.Fingerprint);
        Assert.Equal(SHA256.HashData(raw), invite.TokenHash);

        // The audit row names the admin's id, never the address or the name.
        var audit = (string)(await Db.ScalarAsync(admin,
            "SELECT AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:CreateTenant'", ("@t", v.TenantId)))!;
        Assert.Contains(v.AdminUserId.ToString(), audit, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.com", audit, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Robin", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_tenant_v2_refuses_a_missing_value_with_50063()
    {
        var cases = new (string Label, Func<TenantV2, TenantV2> Change)[]
        {
            ("tenant id", v => v with { TenantId = Guid.Empty }),
            ("admin user id", v => v with { AdminUserId = Guid.Empty }),
            ("email ciphertext", v => v with { EmailEncrypted = null! }),
            ("display name ciphertext", v => v with { DisplayNameEncrypted = null! }),
            ("empty email ciphertext", v => v with { EmailEncrypted = [] }),
            ("empty display name ciphertext", v => v with { DisplayNameEncrypted = [] }),
            ("key id", v => v with { KeyId = null! }),
            ("blank key id", v => v with { KeyId = "  " }),
            ("fingerprint", v => v with { Fingerprint = null! }),
            ("plain email", v => v with { AdminEmail = null }),
            ("blank plain email", v => v with { AdminEmail = "  " }),
            ("plain display name", v => v with { AdminDisplayName = null }),
            ("blank plain display name", v => v with { AdminDisplayName = " " }),
        };
        foreach (var (label, change) in cases)
        {
            var v = change(NewTenantV2());
            await using var conn = await Db.OpenAsync(sql.PlatformConnectionString);
            await using var cmd = CreateTenantV2Command(conn, v, out _);
            var e = await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());
            Assert.True(e.Number == 50063, $"{label}: expected 50063, got {e.Number}: {e.Message}");
            Assert.Equal(0, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
                "SELECT COUNT(*) FROM platform.Tenant WHERE Name = @n", ("@n", v.Name)))!);
        }

        // A tenant already in SESSION_CONTEXT: 50060, as usp_CreateTenant.
        var (existing, _) = await TestData.SeedTenantAsync(sql, "Pinned " + Unique());
        await using (var pinned = await Db.OpenAsync(sql.PlatformConnectionString, existing))
        {
            await using var cmd = CreateTenantV2Command(pinned, NewTenantV2(), out _);
            var e = await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal(50060, e.Number);
        }
    }
}
