using System.Buffers.Text;
using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Platform.Tests.Security;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// People data encryption, Task 3 as Task 7 (rollout step (c)) left it: every writer stores a new or renamed person encrypted, with the
/// address's fingerprint, and nothing in the plain columns: the dealer's invite and rename, the staff console's invite of an administrator
/// and its creation of a dealership, and invitations created and accepted through the successor procedures. Uniqueness is the fingerprint's;
/// a key that cannot be used answers 503, never 500, and costs nothing. Names and addresses are made up (example.com).
/// </summary>
[Collection("platform")]
public sealed class PeopleEncryptionWriteTests : IAsyncLifetime
{
    private const string Errors = "https://dealer-platform/errors/";

    private readonly PlatformFixture _platform;
    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private readonly UserInsertDeadlock _deadlock = new();
    private readonly ApiFactory _api;
    private Operator? _operator;

    public PeopleEncryptionWriteTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IKeyEncryptionKeyProvider>(_kek);
                services.ConfigureDbContext<PlatformDbContext>(o => o.AddInterceptors(_deadlock));
            },
        };
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- set-up

    private sealed record Dealership(Guid TenantId, Guid Main, Guid Salesperson, SignedInUser Admin);

    private async Task<Dealership> DealershipAsync()
    {
        var (tenantId, main) = await TestData.SeedTenantAsync(Sql, "Enc " + Guid.NewGuid().ToString("N")[..10]);
        Dictionary<string, Guid> roles;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles");
            roles = await db.Set<Role>().AsNoTracking().Where(r => r.TemplateCode != null).ToDictionaryAsync(r => r.TemplateCode!, r => r.Id);
        }

        var admin = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: "Ada Admin");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = admin.UserId, RooftopId = main, RoleId = roles["GroupAdmin"] });
            await db.SaveChangesAsync();
        }

        return new Dealership(tenantId, main, roles["Salesperson"], admin);
    }

    private async Task<Operator> OperatorAsync() => _operator ??= await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static string NewAddress(string who) => $"{who}.{Guid.NewGuid():N}@example.com";

    private static object InviteBody(Dealership d, string email, string displayName = "Ivy Example") =>
        new { email, displayName, administrator = false, assignments = new[] { new { rooftopId = d.Main, roleIds = new[] { d.Salesperson } } } };

    private sealed record Answer(HttpStatusCode Status, JsonElement Body)
    {
        public string? Type => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var t) ? t.GetString() : null;
    }

    private static async Task<Answer> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null || method != HttpMethod.Get)
            request.Content = body as HttpContent ?? JsonContent.Create(body ?? new { });
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Answer(response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<Answer> ExpectAsync(HttpStatusCode expected, Task<Answer> call, string? type = null)
    {
        var answer = await call;
        Assert.True(expected == answer.Status, $"expected {(int)expected}, got {(int)answer.Status}: {answer.Body}");
        if (type is not null)
            Assert.Equal(Errors + type, answer.Type);
        return answer;
    }

    private static Task<Answer> InviteAsync(Dealership d, object body) => SendAsync(d.Admin.Client, HttpMethod.Post, "/api/admin/people", body);

    private async Task<Answer> StaffInviteAsync(Guid tenantId, string email, string displayName = "Sid Staffpick") =>
        await SendAsync((await OperatorAsync()).Client, HttpMethod.Post, $"/ops/tenants/{tenantId}/administrators",
            new { email, displayName, reason = "Dealer asked us to add their new manager" });

    private static Task<Answer> UpdateAsync(Dealership d, Guid id, string displayName) =>
        SendAsync(d.Admin.Client, HttpMethod.Put, $"/api/admin/people/{id}",
            new { displayName, administrator = false, assignments = new[] { new { rooftopId = d.Main, roleIds = new[] { d.Salesperson } } } });

    private async Task<Answer> AcceptAsync(string token)
    {
        var invitee = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(invitee);
        return await SendAsync(invitee, HttpMethod.Post, "/api/account/invites/accept", new { token, password = TestSignIn.Password });
    }

    private static string TokenOf(string link) => QueryHelpers.ParseQuery(new Uri(link).Query)["token"].ToString();

    private async Task<User?> UserAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<User>().AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId);
    }

    private async Task<int> UserCountAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<User>().CountAsync();
    }

    private async Task<Person> DecryptedAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var person = await TestPeople.Directory(Sql).PersonOfAsync(db, userId, default);
        Assert.NotNull(person);
        return person;
    }

    /// <summary>Runs <paramref name="sql"/> as the admin login with the dealership pinned (row-level security applies to it too).</summary>
    private async Task<int> ExecAsTenantAsync(Guid tenantId, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.ExecAsync(conn, sql, args);
    }

    private static void AssertStoredEncrypted(User user)
    {
        Assert.NotNull(user.EmailEncrypted);
        Assert.NotNull(user.DisplayNameEncrypted);
        Assert.False(string.IsNullOrEmpty(user.EncryptionKeyId));
        Assert.NotNull(user.EmailFingerprint);
        Assert.Equal(PeopleFingerprints.Size, user.EmailFingerprint.Length);
    }

    private async Task<byte[]?> InviteFingerprintAsync(Guid userId) => await Db.ScalarAsync(Sql.AdminConnectionString,
        "SELECT EmailFingerprint FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", userId)) as byte[];

    /// <summary>Lets the API's cached dealership keys expire (<see cref="DataKeyStore.CacheLifetime"/>): its next use reads and unwraps them again.</summary>
    private void ExpireCachedKeys() => _api.Time.Advance(DataKeyStore.CacheLifetime + TimeSpan.FromMinutes(1));

    private void AssertNoServerError() =>
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Level >= LogLevel.Error && e.Category.Contains("ExceptionHandler", StringComparison.Ordinal)
            && !e.Category.Contains(nameof(KeyUnavailableExceptionHandler), StringComparison.Ordinal));

    // ---------------------------------------------------------------- stored encrypted only

    [Fact]
    public async Task An_invited_person_is_stored_encrypted_only_and_decrypts_to_what_was_typed()
    {
        var d = await DealershipAsync();
        var address = "Ivy.\u00d6lund." + Guid.NewGuid().ToString("N")[..8] + "@example.com";
        const string name = "Ivy \u00d6lund-Str\u00f6m";

        var id = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, "  " + address + " ", "  " + name + "  "))))
            .Body.GetProperty("person").GetProperty("id").GetGuid();

        var user = (await UserAsync(d.TenantId, id))!;
        AssertStoredEncrypted(user);
        var person = await DecryptedAsync(d.TenantId, id);
        Assert.Equal((address, name, true), (person.Email, person.DisplayName, person.Readable));
        var fingerprint = await TestPeople.Fingerprints(Sql).OfAsync(d.TenantId, address, default);
        Assert.Equal(fingerprint, user.EmailFingerprint);
        // The invitation (usp_CreateInviteV2) carries the person's fingerprint.
        Assert.Equal(fingerprint, await InviteFingerprintAsync(id));
        // The ciphertext does not hold the address's bytes.
        Assert.True(user.EmailEncrypted!.AsSpan().IndexOf(Encoding.UTF8.GetBytes(address)) < 0);
    }

    [Fact]
    public async Task A_staff_invited_administrator_is_stored_encrypted_only()
    {
        var d = await DealershipAsync();
        var address = NewAddress("sid");
        var id = (await ExpectAsync(HttpStatusCode.Created, StaffInviteAsync(d.TenantId, address))).Body.GetProperty("userId").GetGuid();

        var user = (await UserAsync(d.TenantId, id))!;
        AssertStoredEncrypted(user);
        var person = await DecryptedAsync(d.TenantId, id);
        Assert.Equal((address, "Sid Staffpick"), (person.Email, person.DisplayName));
        Assert.Equal(user.EmailFingerprint, await InviteFingerprintAsync(id));
    }

    [Fact]
    public async Task A_rename_re_encrypts_and_keeps_the_address()
    {
        var d = await DealershipAsync();
        var address = NewAddress("ren");
        var id = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, address, "Ren Before")))).Body.GetProperty("person").GetProperty("id").GetGuid();
        var before = (await UserAsync(d.TenantId, id))!;

        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(d, id, "Ren After"));

        var after = (await UserAsync(d.TenantId, id))!;
        AssertStoredEncrypted(after);
        Assert.NotEqual(before.DisplayNameEncrypted, after.DisplayNameEncrypted);
        Assert.Equal(before.EmailFingerprint, after.EmailFingerprint);
        var person = await DecryptedAsync(d.TenantId, id);
        Assert.Equal((address, "Ren After"), (person.Email, person.DisplayName));
    }

    // ---------------------------------------------------------------- one address, one person

    [Fact]
    public async Task An_address_already_used_is_refused_whatever_its_case_spaces_or_composition()
    {
        var d = await DealershipAsync();
        var local = "zo\u00eb." + Guid.NewGuid().ToString("N")[..8]; // composed e with diaeresis
        var address = local + "@example.com";
        var taken = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, address, "Zoe First")))).Body.GetProperty("person").GetProperty("id").GetGuid();
        var decomposed = address.Normalize(NormalizationForm.FormD);
        Assert.NotEqual(address, decomposed);
        var people = await UserCountAsync(d.TenantId);

        foreach (var variant in new[] { address, address.ToUpperInvariant(), "  " + address + "\t", "\u00a0" + address.ToUpperInvariant() })
        {
            var answer = await ExpectAsync(HttpStatusCode.Conflict, InviteAsync(d, InviteBody(d, variant, "Zoe Second")), "person-address-in-use");
            Assert.Equal(taken, answer.Body.GetProperty("personId").GetGuid());
            await ExpectAsync(HttpStatusCode.Conflict, StaffInviteAsync(d.TenantId, variant), "person-address-in-use");
        }
        // Another composition of the same letters never reaches a write: the address rule takes only what the framework's parser reads back
        // unchanged, and it composes (form C), so a decomposed spelling is refused as it is today. The fingerprint (form C too) would agree.
        foreach (var variant in new[] { decomposed, decomposed.ToUpperInvariant() })
        {
            await ExpectAsync(HttpStatusCode.BadRequest, InviteAsync(d, InviteBody(d, variant, "Zoe Second")), "validation-failed");
            await ExpectAsync(HttpStatusCode.BadRequest, StaffInviteAsync(d.TenantId, variant), "validation-failed");
            Assert.Equal(await TestPeople.Fingerprints(Sql).OfAsync(d.TenantId, address, default),
                await TestPeople.Fingerprints(Sql).OfAsync(d.TenantId, variant, default));
        }
        Assert.Equal(people, await UserCountAsync(d.TenantId));
        AssertNoServerError();
    }

    /// <summary>
    /// People data encryption Task 7 (ruling Q13, a behaviour change accepted by the owner): the fingerprint calls these two addresses different,
    /// the plain unique index (dropped by Task 7) called them the same. With the index and the plain fallback gone, the second spelling is a new
    /// person on both paths. Its acceptance is recorded too: the account store keeps its address unique on a protected (encrypted) form of
    /// the upper-cased address, which calls the two different as well, so both people get an account of their own, and each address signs
    /// in to its own account (recorded 17 Dec 2026: not "address in use").
    /// </summary>
    [Theory]
    [InlineData("sharp s")]
    [InlineData("full-width")]
    public async Task An_address_only_the_dropped_plain_index_called_the_same_is_now_a_new_person(string pair)
    {
        var d = await DealershipAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (stored, typed) = pair == "sharp s"
            ? ($"strasse.{tag}@example.com", $"stra\u00dfe.{tag}@example.com")
            : ($"ana.{tag}@example.com", $"\uff41\uff4e\uff41.{tag}@example.com");
        var taken = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, stored, "Ana First")))).Body.GetProperty("person").GetProperty("id").GetGuid();
        Assert.NotEqual(await TestPeople.Fingerprints(Sql).OfAsync(d.TenantId, stored, default),
            await TestPeople.Fingerprints(Sql).OfAsync(d.TenantId, typed, default));

        var second = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, typed, "Ana Second")))).Body.GetProperty("person").GetProperty("id").GetGuid();
        Assert.NotEqual(taken, second);
        // The staff path finds the person the typed spelling now belongs to.
        await ExpectAsync(HttpStatusCode.Conflict, StaffInviteAsync(d.TenantId, typed), "person-address-in-use");

        // Acceptance: both people get an account of their own, and each address finds its own account (what sign-in uses).
        await ExpectAsync(HttpStatusCode.NoContent, AcceptAsync(TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, stored))));
        await ExpectAsync(HttpStatusCode.NoContent, AcceptAsync(TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, typed))));
        await using (var scope = _api.Services.CreateAsyncScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<IdentityAccount>>();
            var first = await accounts.FindByEmailAsync(stored);
            var other = await accounts.FindByEmailAsync(typed);
            Assert.NotNull(first);
            Assert.NotNull(other);
            Assert.NotEqual(first.Id, other.Id);
            Assert.Equal((first.Id.ToString("D"), other.Id.ToString("D")),
                ((await UserAsync(d.TenantId, taken))!.IdentityProviderSubject, (await UserAsync(d.TenantId, second))!.IdentityProviderSubject));
        }
        AssertNoServerError();
    }

    [Fact]
    public async Task What_the_address_lookup_now_answers_for_a_dotless_i()
    {
        // Task 2 review I1: before Task 3 the lookup (ToUpperInvariant against SQL's UPPER) called "k\u0131m" and "kim" the same, while the
        // unique index and the fingerprint call them different. The fingerprint alone decides (Task 7): the second address is a new person.
        var d = await DealershipAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (stored, typed) = ($"k\u0131m.{tag}@example.com", $"kim.{tag}@example.com");
        await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, stored, "Kim Dotless")));

        await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, typed, "Kim Dotted")));
        Assert.Equal(2, (await DealershipPeopleWithAsync(d.TenantId, stored)).Count + (await DealershipPeopleWithAsync(d.TenantId, typed)).Count);
        AssertNoServerError();
    }

    [Theory]
    [InlineData("long s")]
    [InlineData("micro sign")]
    public async Task A_pair_only_the_fingerprint_calls_the_same_is_now_refused(string pair)
    {
        // The direction that changed with Task 3: against a converted person stored with a long s or a micro sign, inviting the ordinary
        // spelling (s, Greek mu) is now refused where before it was allowed (the index and the lookup before Task 3, which compared
        // ToUpperInvariant of the typed address with UPPER of the stored one, called them different; the fingerprint calls them the same).
        // The reverse direction (ordinary stored, long s or micro sign typed) was refused before and still is.
        var d = await DealershipAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (stored, typed) = pair == "long s" ? ($"\u017Fam.{tag}@example.com", $"sam.{tag}@example.com") : ($"\u00B5u.{tag}@example.com", $"\u03BCu.{tag}@example.com");
        var taken = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, stored, "Sam Stored")))).Body.GetProperty("person").GetProperty("id").GetGuid();

        var answer = await ExpectAsync(HttpStatusCode.Conflict, InviteAsync(d, InviteBody(d, typed, "Sam Typed")), "person-address-in-use");
        Assert.Equal(taken, answer.Body.GetProperty("personId").GetGuid());
        await ExpectAsync(HttpStatusCode.Conflict, StaffInviteAsync(d.TenantId, typed), "person-address-in-use");
        AssertNoServerError();
    }

    [Fact]
    public async Task Dealer_and_staff_inviting_one_address_at_once_in_different_spellings_leave_one_person()
    {
        await OperatorAsync();
        var spellings = new Func<string, (string Dealer, string Staff)>[]
        {
            a => (a, a.ToUpperInvariant()),
            a => (" " + a.ToUpperInvariant(), a + " "),
            a => (a.ToUpperInvariant(), a),
            a => ("\t" + a, "\u00a0" + a.ToUpperInvariant()),
            a => (a, a),
            a => (a.ToUpperInvariant() + "  ", " " + a),
        };
        for (var i = 0; i < spellings.Length; i++)
        {
            var d = await DealershipAsync();
            var address = $"ren\u00e9e.{Guid.NewGuid():N}@example.com";
            var (dealerSpelling, staffSpelling) = spellings[i](address);
            var people = await UserCountAsync(d.TenantId);

            Answer[] race;
            await using (var holder = await PeopleLock.HoldAsync(Sql, d.TenantId))
            {
                var dealer = InviteAsync(d, InviteBody(d, dealerSpelling, "Renee Dealer"));
                var staff = StaffInviteAsync(d.TenantId, staffSpelling, "Renee Staff");
                await PeopleLock.WaitForWaitersAsync(Sql, 2);
                await holder.DisposeAsync();
                race = await Task.WhenAll(dealer, staff);
            }

            Assert.True(race.Count(a => a.Status == HttpStatusCode.Created) == 1, $"spelling {i}: {string.Join(", ", race.Select(a => (int)a.Status))}");
            var refused = Assert.Single(race, a => a.Status != HttpStatusCode.Created);
            Assert.Equal((HttpStatusCode.Conflict, Errors + "person-address-in-use"), (refused.Status, refused.Type));
            Assert.Equal(people + 1, await UserCountAsync(d.TenantId));
        }
        AssertNoServerError();
    }

    // ---------------------------------------------------------------- retry and keys

    [Fact]
    public async Task A_deadlock_retry_inserts_the_same_person_once_with_the_same_id()
    {
        var d = await DealershipAsync();
        var address = NewAddress("dee");
        _deadlock.Arm(await CaptureDeadlockAsync(d.TenantId));

        var answer = await InviteAsync(d, InviteBody(d, address, "Dee Retry"));
        Assert.True(answer.Status == HttpStatusCode.Created, string.Join("\n", _api.Logs.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.AllText)));
        var id = answer.Body.GetProperty("person").GetProperty("id").GetGuid();

        // The first attempt was made the deadlock victim at its insert of the person; the second inserted the same id.
        Assert.Equal(2, _deadlock.Inserts.Count);
        Assert.All(_deadlock.Inserts, ids => Assert.Contains(id, ids));
        Assert.Single(await DealershipPeopleWithAsync(d.TenantId, address));
        AssertStoredEncrypted((await UserAsync(d.TenantId, id))!);
        Assert.Equal(1, Convert.ToInt32(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT COUNT(*) FROM [identity].Invite WHERE UserId = @u", ("@u", id))));
        // The retried row decrypts to what was typed (the ciphertext is bound to the id it was inserted with).
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            Assert.Equal(new Person(id, "Dee Retry", address, true), await TestPeople.Directory(Sql).PersonOfAsync(db, id, default));

        // The hourly invitation count was taken once for the two attempts: 19 more invitations fit in the limit of 20, the next is refused.
        for (var i = 1; i < PeopleInvitationLimit.Limit; i++)
            await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, NewAddress("more" + i), $"More Invitee {i}")));
        await ExpectAsync(HttpStatusCode.TooManyRequests, InviteAsync(d, InviteBody(d, NewAddress("over"), "Over Limit")));
    }

    /// <summary>The people of the dealership whose address is <paramref name="address"/> exactly (as the directory reads it).</summary>
    private async Task<List<Guid>> DealershipPeopleWithAsync(Guid tenantId, string address)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return [.. (await TestPeople.Directory(Sql).AllAsync(db, default)).Where(p => p.Email == address).Select(p => p.Id)];
    }

    /// <summary>A real SqlException 1205 (they cannot be constructed): two sessions deadlocking on two people of the dealership.</summary>
    private async Task<SqlException> CaptureDeadlockAsync(Guid tenantId)
    {
        var x = await TestPeople.AddAsync(Sql, tenantId, NewAddress("x"), "Xan Lock");
        var y = await TestPeople.AddAsync(Sql, tenantId, NewAddress("y"), "Yul Lock");
        await using var c1 = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        await using var c2 = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        await Db.ExecAsync(c1, "SET DEADLOCK_PRIORITY LOW; BEGIN TRAN;");
        await Db.ExecAsync(c1, "UPDATE platform.[User] SET Status = Status WHERE Id = @id", ("@id", x));
        await Db.ExecAsync(c2, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRAN;");
        await Db.ExecAsync(c2, "UPDATE platform.[User] SET Status = Status WHERE Id = @id", ("@id", y));
        var t2 = Task.Run(async () =>
        {
            await Db.ExecAsync(c2, "UPDATE platform.[User] SET Status = Status WHERE Id = @id", ("@id", x));
            await Db.ExecAsync(c2, "ROLLBACK");
        });
        await PeopleLock.WaitForBlockedAsync(Sql, c1);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(c1, "UPDATE platform.[User] SET Status = Status WHERE Id = @id", ("@id", y)));
        await t2;
        Assert.Equal(1205, e.Number);
        return e;
    }

    /// <summary>Throws a captured deadlock at the request context's first insert of a person, once, and records the ids of every insert.</summary>
    private sealed class UserInsertDeadlock : DbCommandInterceptor
    {
        private SqlException? _armed;

        public List<Guid[]> Inserts { get; } = [];

        public void Arm(SqlException deadlock)
        {
            Inserts.Clear();
            _armed = deadlock;
        }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [platform].[User]", StringComparison.Ordinal) && (_armed is not null || Inserts.Count > 0))
            {
                lock (Inserts)
                    Inserts.Add([.. command.Parameters.Cast<System.Data.Common.DbParameter>().Select(p => p.Value).OfType<Guid>()]);
                if (Interlocked.Exchange(ref _armed, null) is { } deadlock)
                    throw deadlock;
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Final review C M8: an invitation accepted while the key-encryption key cannot be reached answers 503 (the person is read before anything
    /// is written), no account is created and the person is not linked; once the key is back the same link works.
    /// </summary>
    [Fact]
    public async Task An_acceptance_while_the_key_encryption_key_cannot_be_reached_answers_503_and_the_invitation_stays_usable()
    {
        var d = await DealershipAsync();
        var address = NewAddress("ace");
        var id = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, address, "Ace Accepting")))).Body
            .GetProperty("person").GetProperty("id").GetGuid();
        var token = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        ExpireCachedKeys();
        _kek.Unavailable = true;
        try
        {
            await ExpectAsync(HttpStatusCode.ServiceUnavailable, AcceptAsync(token), "service-unavailable");
        }
        finally
        {
            _kek.Unavailable = false;
        }

        Assert.Null((await UserAsync(d.TenantId, id))!.IdentityProviderSubject);
        await using (var scope = _api.Services.CreateAsyncScope())
            Assert.Null(await scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<IdentityAccount>>().FindByEmailAsync(address));

        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        await ExpectAsync(HttpStatusCode.NoContent, AcceptAsync(token));
        Assert.NotNull((await UserAsync(d.TenantId, id))!.IdentityProviderSubject);
    }

    [Fact]
    public async Task An_unreachable_key_answers_503_before_the_hourly_count_and_changes_nothing()
    {
        var d = await DealershipAsync();
        var people = await UserCountAsync(d.TenantId);
        ExpireCachedKeys(); // the admin's acceptance (at sign-in) had the API unwrap the dealership's keys
        // An address in use: answered by the lookup alone, so the API unwraps (and caches) only the fingerprint key again. The data key is
        // then the one key left to unwrap: the failures below happen at the encryption, after every quick check and before the lock.
        await ExpectAsync(HttpStatusCode.Conflict, InviteAsync(d, InviteBody(d, d.Admin.Email, "Ada Again")), "person-address-in-use");
        _kek.Unavailable = true;
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var answer = await ExpectAsync(HttpStatusCode.ServiceUnavailable, InviteAsync(d, InviteBody(d, NewAddress("kek"), $"Kek Down {i}")), "service-unavailable");
                Assert.Equal(KeyUnavailableExceptionHandler.Title, answer.Body.GetProperty("title").GetString());
            }
        }
        finally
        {
            _kek.Unavailable = false;
        }
        Assert.Equal(people, await UserCountAsync(d.TenantId));
        // The data-key store remembers an unreachable key-encryption key for DataKeyStore.UnavailableWindow (Task 5): let the window pass.
        _api.Time.Advance(DataKeyStore.UnavailableWindow);

        // None of them was counted: the dealership still has its whole hourly allowance (20), and the 21st is refused.
        for (var i = 0; i < 20; i++)
            await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, NewAddress("kok"), $"Kek Back {i}")));
        await ExpectAsync(HttpStatusCode.TooManyRequests, InviteAsync(d, InviteBody(d, NewAddress("late"), "Kek Late")), "rate-limited");
    }

    [Fact]
    public async Task A_fingerprint_key_that_does_not_unwrap_answers_503_on_both_invites_never_500()
    {
        var d = await DealershipAsync();
        Assert.Equal(1, await ExecAsTenantAsync(d.TenantId,
            "UPDATE platform.TenantFingerprintKey SET WrappedKey = CAST(REVERSE(WrappedKey) AS varbinary(512)) WHERE TenantId = @t", ("@t", d.TenantId)));
        var people = await UserCountAsync(d.TenantId);
        ExpireCachedKeys();
        var address = NewAddress("unw");

        var dealer = await ExpectAsync(HttpStatusCode.ServiceUnavailable, InviteAsync(d, InviteBody(d, address)), "service-unavailable");
        Assert.Equal(KeyUnavailableExceptionHandler.Detail, dealer.Body.GetProperty("detail").GetString());
        await ExpectAsync(HttpStatusCode.ServiceUnavailable, StaffInviteAsync(d.TenantId, address), "service-unavailable");

        Assert.Equal(people, await UserCountAsync(d.TenantId));
        var lines = _api.Logs.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains(d.TenantId.ToString(), StringComparison.Ordinal)
            && e.Message.Contains(nameof(CryptographicException), StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.DoesNotContain("unw.", l.AllText, StringComparison.Ordinal));
        AssertNoServerError();
    }

    /// <summary>
    /// Task 7 review m4 (ruling Q9 of Task 7): a dealership with people and no fingerprint key (a lost key row) answers 503 on the dealer's and
    /// the staff invite, of a new address and of an existing one, and neither creates a key: a new key would silently end address uniqueness.
    /// </summary>
    [Fact]
    public async Task A_dealership_with_people_and_no_fingerprint_key_answers_503_on_both_invites_and_creates_no_key()
    {
        var d = await DealershipAsync();
        Assert.Equal(1, await ExecAsTenantAsync(d.TenantId, "DELETE platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", d.TenantId)));
        var people = await UserCountAsync(d.TenantId);
        ExpireCachedKeys();
        var existing = d.Admin.Email;

        foreach (var address in new[] { NewAddress("nok"), existing })
        {
            await ExpectAsync(HttpStatusCode.ServiceUnavailable, InviteAsync(d, InviteBody(d, address)), "service-unavailable");
            await ExpectAsync(HttpStatusCode.ServiceUnavailable, StaffInviteAsync(d.TenantId, address), "service-unavailable");
        }

        Assert.Equal(people, await UserCountAsync(d.TenantId));
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, d.TenantId))
            Assert.Equal(0, (int)(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", d.TenantId)))!);
        AssertNoServerError();
    }

    [Fact]
    public async Task A_rename_of_a_person_whose_address_does_not_decrypt_answers_503_and_a_role_only_change_still_works()
    {
        var d = await DealershipAsync();
        var id = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(d, InviteBody(d, NewAddress("bro"), "Bro Ken")))).Body.GetProperty("person").GetProperty("id").GetGuid();
        // Both values altered: neither the address nor the name decrypts, so a call of the writer on any update would fail.
        Assert.Equal(1, await ExecAsTenantAsync(d.TenantId,
            """
            UPDATE platform.[User] SET EmailEncrypted = SUBSTRING(EmailEncrypted, 1, 20)
                    + CAST(CAST(SUBSTRING(EmailEncrypted, 21, 1) AS tinyint) ^ 1 AS binary(1)) + SUBSTRING(EmailEncrypted, 22, 8000),
                DisplayNameEncrypted = SUBSTRING(DisplayNameEncrypted, 1, 20)
                    + CAST(CAST(SUBSTRING(DisplayNameEncrypted, 21, 1) AS tinyint) ^ 1 AS binary(1)) + SUBSTRING(DisplayNameEncrypted, 22, 8000)
            WHERE Id = @u
            """, ("@u", id)));

        var storedName = (await UserAsync(d.TenantId, id))!.DisplayNameEncrypted;
        await ExpectAsync(HttpStatusCode.ServiceUnavailable, UpdateAsync(d, id, "Bro Renamed"), "service-unavailable");
        Assert.Equal(storedName, (await UserAsync(d.TenantId, id))!.DisplayNameEncrypted);
        // A roles-only change: the edit form posts back the name the page shows (Task 4: the directory's, here the placeholder), so the
        // name is not changed and the stored values are not needed: the change goes through.
        var answer = await ExpectAsync(HttpStatusCode.OK, UpdateAsync(d, id, PeopleDirectory.UnavailableName));
        Assert.Equal(PeopleDirectory.UnavailableName, answer.Body.GetProperty("displayName").GetString());
        Assert.Equal(storedName, (await UserAsync(d.TenantId, id))!.DisplayNameEncrypted);
        AssertNoServerError();
    }

    // ---------------------------------------------------------------- creating a dealership

    private static object NewTenantBody(string name, string adminEmail, string timeZone = "Eastern Standard Time") => new
    {
        name,
        planCode = "crm",
        rooftopName = "Main Street Motors",
        dealerCode = "ENC-" + Guid.NewGuid().ToString("N")[..6],
        timeZone,
        adminEmail,
        adminDisplayName = "Pat \u00d6mer",
    };

    private async Task<int> TenantsNamedAsync(string name) =>
        Convert.ToInt32(await Db.ScalarAsync(Sql.PlatformConnectionString, "SELECT COUNT(*) FROM platform.Tenant WHERE Name = @n", ("@n", name)));

    /// <summary>Every invitation of every dealership (they no longer hold an address to search by).</summary>
    private async Task<int> InvitationsAsync() =>
        Convert.ToInt32(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT COUNT(*) FROM [identity].Invite"));

    [Fact]
    public async Task A_new_dealerships_first_administrator_is_encrypted_at_birth_and_its_keys_exist_before_the_dealership_row()
    {
        var op = await OperatorAsync();
        var address = NewAddress("pat");
        var name = "Born Encrypted " + Guid.NewGuid().ToString("N")[..8];
        var invitations = await InvitationsAsync();

        // The key-encryption key unreachable: 503, and nothing exists afterwards: the keys come first, before any dealership row.
        _kek.Unavailable = true;
        try
        {
            await ExpectAsync(HttpStatusCode.ServiceUnavailable, SendAsync(op.Client, HttpMethod.Post, "/ops/tenants", NewTenantBody(name, address)), "service-unavailable");
        }
        finally
        {
            _kek.Unavailable = false;
        }
        Assert.Equal(0, await TenantsNamedAsync(name));
        Assert.Equal(invitations, await InvitationsAsync());

        var created = await ExpectAsync(HttpStatusCode.Created, SendAsync(op.Client, HttpMethod.Post, "/ops/tenants", NewTenantBody(name, " " + address + " ")));
        var tenantId = created.Body.GetProperty("tenantId").GetGuid();
        var adminId = created.Body.GetProperty("adminUserId").GetGuid();

        var user = (await UserAsync(tenantId, adminId))!;
        Assert.Equal(UserStatus.Invited, user.Status);
        AssertStoredEncrypted(user);
        var person = await DecryptedAsync(tenantId, adminId);
        Assert.Equal((address, "Pat \u00d6mer"), (person.Email, person.DisplayName));
        Assert.Equal(await TestPeople.Fingerprints(Sql).OfAsync(tenantId, address, default), user.EmailFingerprint);
        Assert.Equal(user.EmailFingerprint, await InviteFingerprintAsync(adminId));

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var tenantCreated = (DateTime)(await Db.ScalarAsync(admin, "SELECT CreatedAt FROM platform.Tenant WHERE Id = @t", ("@t", tenantId)))!;
        var dataKey = (DateTime)(await Db.ScalarAsync(admin, "SELECT MIN(CreatedAt) FROM platform.TenantDataKey WHERE TenantId = @t", ("@t", tenantId)))!;
        var fingerprintKey = (DateTime)(await Db.ScalarAsync(admin, "SELECT CreatedAt FROM platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", tenantId)))!;
        Assert.True(dataKey <= tenantCreated && fingerprintKey <= tenantCreated, $"keys {dataKey:O} {fingerprintKey:O}, dealership {tenantCreated:O}");
        Assert.Equal(user.EncryptionKeyId, await Db.ScalarAsync(admin, "SELECT KeyId FROM platform.TenantDataKey WHERE TenantId = @t AND RetiredAt IS NULL", ("@t", tenantId)));
        // The audit row of the creation names no address and no name of the administrator.
        var audit = (string)(await Db.ScalarAsync(admin, "SELECT AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:CreateTenant'", ("@t", tenantId)))!;
        Assert.DoesNotContain("pat.", audit, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\u00d6mer", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_dealership_creation_leaves_no_dealership_and_no_person()
    {
        var op = await OperatorAsync();
        var address = NewAddress("nob");
        var name = "Never Born " + Guid.NewGuid().ToString("N")[..8];
        var invitations = await InvitationsAsync();

        // usp_CreateTenantV2 refuses the unknown time zone (50062) after the keys were made: 400, one transaction rolled back.
        await ExpectAsync(HttpStatusCode.BadRequest, SendAsync(op.Client, HttpMethod.Post, "/ops/tenants", NewTenantBody(name, address, "Not A Zone")), "validation-failed");

        Assert.Equal(0, await TenantsNamedAsync(name));
        Assert.Equal(invitations, await InvitationsAsync());
    }

    /// <summary>
    /// Final review C M9: "create dealer" checks the first administrator's address with the invitations' rule: an address the invitations refuse
    /// (the Kelvin sign the fingerprint folds, a display-name form, inner spaces, longer than the sign-in limit) is refused with the same 400,
    /// before anything is encrypted or created.
    /// </summary>
    [Theory]
    [InlineData("\u212Aim.{0}@example.com")]
    [InlineData("Kim Sample <kim.{0}@example.com>")]
    [InlineData("kim {0}@example.com")]
    [InlineData("long")]
    public async Task Create_dealer_refuses_a_first_administrator_address_the_invitations_refuse(string pattern)
    {
        var op = await OperatorAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var address = pattern == "long" ? new string('k', 250) + $".{tag}@example.com" : string.Format(System.Globalization.CultureInfo.InvariantCulture, pattern, tag);
        var name = "Never Valid " + tag;
        var invitations = await InvitationsAsync();

        await ExpectAsync(HttpStatusCode.BadRequest, SendAsync(op.Client, HttpMethod.Post, "/ops/tenants", NewTenantBody(name, address)), "validation-failed");

        Assert.Equal(0, await TenantsNamedAsync(name));
        Assert.Equal(invitations, await InvitationsAsync());
    }

    // ---------------------------------------------------------------- validation

    [Fact]
    public async Task A_body_carrying_a_lone_surrogate_is_refused_with_400_validation_failed()
    {
        var d = await DealershipAsync();
        var people = await UserCountAsync(d.TenantId);
        foreach (var json in new[]
                 {
                     $$"""{"email":"a\ud800b@example.com","displayName":"Lone Address","administrator":false,"assignments":[{"rooftopId":"{{d.Main}}","roleIds":["{{d.Salesperson}}"]}]}""",
                     $$"""{"email":"{{NewAddress("lone")}}","displayName":"Lone \udc00 Name","administrator":false,"assignments":[{"rooftopId":"{{d.Main}}","roleIds":["{{d.Salesperson}}"]}]}""",
                 })
        {
            await ExpectAsync(HttpStatusCode.BadRequest,
                SendAsync(d.Admin.Client, HttpMethod.Post, "/api/admin/people", new StringContent(json, Encoding.UTF8, "application/json")), "validation-failed");
        }
        Assert.Equal(people, await UserCountAsync(d.TenantId));
    }

    // Built at run time: an attribute argument is stored as UTF-8, which cannot carry a lone surrogate.
    private static string Lone(int unit) => ((char)unit).ToString();

    [Theory]
    [InlineData("a", 0xD800, "@example.com")]
    [InlineData("a", 0xDC00, "@example.com")]
    [InlineData("a@example.com", 0xD83D, "")]
    public void An_ill_formed_address_is_refused_by_the_address_rule(string before, int unit, string after)
    {
        var address = before + Lone(unit) + after;
        Assert.False(AdminEndpoints.IsWellFormed(address));
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        AdminEndpoints.ValidEmail(address, errors);
        Assert.Equal("Enter a valid email address, like name@example.com.", errors["email"]);
    }

    [Theory]
    [InlineData("Lone ", 0xD800, " Name")]
    [InlineData("Lone ", 0xDC00, "")]
    public void An_ill_formed_name_is_refused_by_the_name_rule(string before, int unit, string after)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        AdminEndpoints.ValidName(before + Lone(unit) + after, errors);
        Assert.Equal("A name cannot contain hidden or control characters.", errors["displayName"]);
    }

    [Fact]
    public void A_well_formed_pair_outside_the_basic_plane_is_still_accepted()
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        AdminEndpoints.ValidName("Ana " + char.ConvertFromUtf32(0x1F600) + " Example", errors);
        AdminEndpoints.ValidEmail("ana" + char.ConvertFromUtf32(0x10437) + "@example.com", errors);
        Assert.Empty(errors);
    }
}

/// <summary>The dealership's People lock, held from a test, and waits on the lock manager (bounded polling, never a fixed sleep).</summary>
internal static class PeopleLock
{
    public sealed class Holder(SqlConnection connection, SqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    public static async Task<Holder> HoldAsync(SqlServerFixture sql, Guid tenantId)
    {
        var connection = new SqlConnection(sql.AppConnectionString);
        await connection.OpenAsync();
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "EXEC sys.sp_getapplock @Resource = @r, @LockMode = N'Exclusive', @LockOwner = N'Transaction';";
        command.Parameters.AddWithValue("@r", AdminEndpoints.PeopleLockResource(tenantId));
        await command.ExecuteNonQueryAsync();
        return new Holder(connection, transaction);
    }

    public static async Task WaitForWaitersAsync(SqlServerFixture sql, int count)
    {
        await using var admin = await Db.OpenAsync(sql.AdminConnectionString);
        for (var i = 0; i < 600; i++)
        {
            var waiting = (int)(await Db.ScalarAsync(admin,
                "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_database_id = DB_ID()"))!;
            if (waiting >= count)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Fewer than {count} requests waited for the People lock.");
    }

    /// <summary>Waits until some request is blocked by <paramref name="blocker"/>'s session (at most 30 s).</summary>
    public static async Task WaitForBlockedAsync(SqlServerFixture sql, SqlConnection blocker)
    {
        var spid = Convert.ToInt32(await Db.ScalarAsync(blocker, "SELECT @@SPID"), System.Globalization.CultureInfo.InvariantCulture);
        await using var watcher = await Db.OpenAsync(sql.AdminConnectionString);
        for (var i = 0; i < 600; i++)
        {
            if ((int)(await Db.ScalarAsync(watcher, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @s", ("@s", spid)))! > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Nothing waited for the session.");
    }
}
