using System.Data.Common;
using System.Data.SqlTypes;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Endpoints;
using DealerPlatform.Api.Endpoints.Ops;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Platform.Tests.Security;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// People data encryption, Task 4: the readers of part one read names and addresses through the people directory (decrypted; since Task 7
/// the plain columns are never read) and order lists in the application (<see cref="PeopleDirectory.NameOrder"/>): the dealer's
/// People list and the person in every People answer, <c>/api/me</c>, the staff console's people list and pending administrators, and the
/// invitation and security-notice emails. A person whose values do not decrypt is "Name unavailable" and nothing is sent to them; the rest
/// are intact; the number of statements does not grow with the number of people. Names and addresses are made up (example.com).
/// </summary>
[Collection("platform")]
public sealed class PeopleEncryptionReadTests : IAsyncLifetime
{
    private const string Errors = "https://dealer-platform/errors/";

    private readonly PlatformFixture _platform;
    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private readonly StatementCounter _counter = new();
    private readonly InsertTamper _tamper = new();
    private readonly ApiFactory _api;
    private Operator? _operator;

    public PeopleEncryptionReadTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IKeyEncryptionKeyProvider>(_kek);
                services.ConfigureDbContext<PlatformDbContext>(o => o.AddInterceptors(_counter, _tamper));
            },
        };
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- set-up

    private sealed record Dealership(Guid TenantId, Guid Main, Guid GroupAdmin, Guid Salesperson, SignedInUser Admin);

    private async Task<Dealership> DealershipAsync(string adminName = "Ada Admin")
    {
        var (tenantId, main) = await TestData.SeedTenantAsync(Sql, "Read " + Guid.NewGuid().ToString("N")[..10]);
        Dictionary<string, Guid> roles;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles");
            roles = await db.Set<Role>().AsNoTracking().Where(r => r.TemplateCode != null).ToDictionaryAsync(r => r.TemplateCode!, r => r.Id);
        }

        var admin = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: adminName);
        await AssignAsync(tenantId, admin.UserId, roles["GroupAdmin"], main);
        return new Dealership(tenantId, main, roles["GroupAdmin"], roles["Salesperson"], admin);
    }

    private async Task AssignAsync(Guid tenantId, Guid userId, Guid roleId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftopId, RoleId = roleId });
        await db.SaveChangesAsync();
    }

    private async Task<Operator> OperatorAsync() => _operator ??= await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static string NewAddress(string who) => $"{who}.{Guid.NewGuid():N}@example.com";

    /// <summary>A converted person (all four columns), Invited, a pending administrator (Group Admin at the one store).</summary>
    private async Task<Guid> ConvertedAsync(Dealership d, string name, UserStatus status = UserStatus.Invited)
    {
        var id = await TestPeople.AddAsync(Sql, d.TenantId, NewAddress("conv"), name, status);
        await AssignAsync(d.TenantId, id, d.GroupAdmin, d.Main);
        return id;
    }

    /// <summary>A person with the given address, Invited, a pending administrator.</summary>
    private async Task<Guid> WithAddressAsync(Dealership d, string name, string email)
    {
        var id = await TestPeople.AddAsync(Sql, d.TenantId, email, name);
        await AssignAsync(d.TenantId, id, d.GroupAdmin, d.Main);
        return id;
    }

    private async Task ExecAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        await Db.ExecAsync(conn, sql, args);
    }

    /// <summary>Makes a person unreadable: their key id is one the dealership does not have (<see cref="TestPeople.BreakAsync"/>).</summary>
    private Task BreakAsync(Guid tenantId, Guid userId) => TestPeople.BreakAsync(Sql, tenantId, userId);

    /// <summary>
    /// A mix of names whose order differs between comparers: letter case, a hyphen, an apostrophe, accents, numbers (the plain name column is
    /// gone since rollout step (d): only the encrypted name can be read).
    /// </summary>
    private async Task<Dictionary<Guid, string>> SeedNamesAsync(Dealership d, int count)
    {
        string[] stems = ["alex", "Alex", "ALEX", "Ann-Marie", "Anna", "O'Brien", "Oakley", "\u00C9mile", "Emily", "de Vries", "De Vries", "zoe", "Zo\u00EB"];
        var names = new Dictionary<Guid, string>();
        for (var i = 0; i < count; i++)
        {
            var name = $"{stems[i % stems.Length]} {i % 7}";
            var id = await ConvertedAsync(d, name);
            names[id] = name;
        }
        return names;
    }

    /// <summary>The expected order, written out independently of <see cref="PeopleDirectory.NameOrder"/>.</summary>
    private static List<Guid> Expected(IEnumerable<KeyValuePair<Guid, string>> people) =>
        [.. people.Order(Comparer<KeyValuePair<Guid, string>>.Create((a, b) =>
        {
            var c = StringComparer.InvariantCultureIgnoreCase.Compare(a.Value, b.Value);
            if (c == 0) c = string.CompareOrdinal(a.Value, b.Value);
            return c != 0 ? c : new SqlGuid(a.Key).CompareTo(new SqlGuid(b.Key));
        })).Select(p => p.Key)];

    private sealed record Answer(HttpStatusCode Status, JsonElement Body)
    {
        public string? Type => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var t) ? t.GetString() : null;
    }

    private static async Task<Answer> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null || method != HttpMethod.Get)
            request.Content = JsonContent.Create(body ?? new { });
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Answer(response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<JsonElement> ExpectAsync(HttpStatusCode expected, Task<Answer> call, string? type = null)
    {
        var answer = await call;
        Assert.True(expected == answer.Status, $"expected {(int)expected}, got {(int)answer.Status}: {answer.Body}");
        if (type is not null)
            Assert.Equal(Errors + type, answer.Type);
        return answer.Body;
    }

    private static Task<JsonElement> GetAsync(HttpClient client, string path) => ExpectAsync(HttpStatusCode.OK, SendAsync(client, HttpMethod.Get, path));

    private async Task<JsonElement> StaffGetAsync(string path) => await GetAsync((await OperatorAsync()).Client, path);

    private static List<(Guid Id, string Name)> Rows(JsonElement list, string idProperty) =>
        [.. list.EnumerateArray().Select(p => (p.GetProperty(idProperty).GetGuid(), p.GetProperty("displayName").GetString()!))];

    private PlatformDbContext Counted(Guid tenantId, StatementCounter counter) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).AddInterceptors(counter).Options, new Who(tenantId));

    private sealed record Who(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }

    private string LogText => string.Join("\n", _api.Logs.Entries.Select(e => e.AllText));

    private async Task<List<string>> PeopleActionsAsync(Guid tenantId, Guid userId)
    {
        // The audit log is visible only to a session of the dealership (row-level security).
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return [.. (await Db.QueryAsync(conn,
            "SELECT Action FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'User' AND EntityId = @u AND Action LIKE N'People:%' ORDER BY At, CreatedAt",
            ("@t", tenantId), ("@u", userId))).Select(r => (string)r[0]!)];
    }

    // ---------------------------------------------------------------- name order

    [Fact]
    public async Task Names_come_back_in_name_order_on_the_People_list()
    {
        var d = await DealershipAsync();
        var names = await SeedNamesAsync(d, 200);
        names[d.Admin.UserId] = "Ada Admin";

        var list = await GetAsync(d.Admin.Client, "/api/admin/people");
        Assert.Equal(Expected(names), Rows(list, "id").Select(r => r.Id));
        Assert.All(Rows(list, "id"), r => Assert.Equal(names[r.Id], r.Name));
    }

    [Fact]
    public async Task Names_come_back_in_name_order_on_the_staff_list()
    {
        var d = await DealershipAsync();
        var names = await SeedNamesAsync(d, 200);
        names[d.Admin.UserId] = "Ada Admin";

        var list = await StaffGetAsync($"/ops/tenants/{d.TenantId}/people");
        Assert.Equal(Expected(names), Rows(list, "userId").Select(r => r.Id));
        Assert.All(Rows(list, "userId"), r => Assert.Equal(names[r.Id], r.Name));
    }

    [Fact]
    public async Task Names_come_back_in_name_order_among_pending_administrators()
    {
        var d = await DealershipAsync();
        var names = await SeedNamesAsync(d, 200);

        var detail = await StaffGetAsync($"/ops/tenants/{d.TenantId}");
        var pending = Rows(detail.GetProperty("pendingAdministrators"), "userId");
        Assert.Equal(Expected(names), pending.Select(r => r.Id));
        Assert.All(pending, r => Assert.Equal(names[r.Id], r.Name));
    }

    // ---------------------------------------------------------------- a fixed number of statements

    [Fact]
    public async Task The_People_list_issues_a_fixed_number_of_statements_whatever_the_number_of_people()
    {
        var small = await DealershipAsync();
        await SeedNamesAsync(small, 2);
        var large = await DealershipAsync("Bea Admin");
        await SeedNamesAsync(large, 200);

        async Task<int> CountAsync(Dealership d)
        {
            // Warmed up first: the session, permission and data-key caches are filled by the first reads.
            await GetAsync(d.Admin.Client, "/api/admin/people");
            await GetAsync(d.Admin.Client, "/api/admin/people");
            _counter.Start();
            await GetAsync(d.Admin.Client, "/api/admin/people");
            return _counter.Stop();
        }

        var forTwo = await CountAsync(small);
        var forTwoHundred = await CountAsync(large);
        Assert.True(forTwo > 0);
        Assert.Equal(forTwo, forTwoHundred);
    }

    [Fact]
    public async Task The_staff_list_and_the_pending_administrators_issue_a_fixed_number_of_statements_whatever_the_number_of_people()
    {
        var small = await DealershipAsync();
        await SeedNamesAsync(small, 2);
        var large = await DealershipAsync("Bea Admin");
        await SeedNamesAsync(large, 200);
        var directory = TestPeople.Directory(Sql);

        async Task<(int List, int Pending, int ListCount, int PendingCount)> CountAsync(Dealership d)
        {
            // Warm the directory's data-key cache (its own contexts, not counted) on a context of its own.
            await using (var warm = TenantScope.Create(Sql, d.TenantId))
                await directory.AllAsync(warm, default);
            var list = new StatementCounter();
            int listCount;
            await using (var db = Counted(d.TenantId, list))
            {
                list.Start();
                listCount = (await OpsPeopleEndpoints.PeopleOfAsync(db, directory, d.TenantId, default)).Count;
            }
            var pending = new StatementCounter();
            int pendingCount;
            await using (var db = Counted(d.TenantId, pending))
            {
                pending.Start();
                pendingCount = (await OpsTenantListEndpoints.PendingAdministratorsAsync(db, directory, d.TenantId, default)).Count;
            }
            return (list.Stop(), pending.Stop(), listCount, pendingCount);
        }

        var forTwo = await CountAsync(small);
        var forTwoHundred = await CountAsync(large);
        Assert.Equal((3, 2), (forTwo.ListCount, forTwo.PendingCount));
        Assert.Equal((201, 200), (forTwoHundred.ListCount, forTwoHundred.PendingCount));
        Assert.Equal((forTwo.List, forTwo.Pending), (forTwoHundred.List, forTwoHundred.Pending));
        Assert.Equal((2, 2), (forTwo.List, forTwo.Pending));
    }

    // ---------------------------------------------------------------- a person whose values do not decrypt

    [Fact]
    public async Task A_person_whose_name_does_not_decrypt_is_listed_as_Name_unavailable_and_the_rest_are_intact_on_the_People_list()
    {
        var d = await DealershipAsync();
        var broken = await ConvertedAsync(d, "Bri Broken");
        var fine = await ConvertedAsync(d, "Fay Fine");
        var readableAddress = NewAddress("pat");
        var readable = await WithAddressAsync(d, "Pat Readable", readableAddress);
        await BreakAsync(d.TenantId, broken);

        var list = (await GetAsync(d.Admin.Client, "/api/admin/people")).EnumerateArray().ToDictionary(p => p.GetProperty("id").GetGuid());
        Assert.Equal(4, list.Count);
        Assert.Equal(("Name unavailable", ""), (list[broken].GetProperty("displayName").GetString(), list[broken].GetProperty("email").GetString()));
        Assert.Equal("Fay Fine", list[fine].GetProperty("displayName").GetString());
        Assert.Equal(("Pat Readable", readableAddress), (list[readable].GetProperty("displayName").GetString(), list[readable].GetProperty("email").GetString()));
        Assert.Equal("Invited", list[broken].GetProperty("state").GetString());
        Assert.True(list[broken].GetProperty("isAdministrator").GetBoolean());
        Assert.DoesNotContain("example.com", LogText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_person_whose_name_does_not_decrypt_is_listed_as_Name_unavailable_and_the_rest_are_intact_on_the_staff_list()
    {
        var d = await DealershipAsync();
        var broken = await ConvertedAsync(d, "Bri Broken");
        var fine = await ConvertedAsync(d, "Fay Fine");
        await BreakAsync(d.TenantId, broken);

        var list = await StaffGetAsync($"/ops/tenants/{d.TenantId}/people");
        var rows = Rows(list, "userId").ToDictionary(r => r.Id, r => r.Name);
        Assert.Equal(("Name unavailable", "Fay Fine"), (rows[broken], rows[fine]));
        var pending = Rows((await StaffGetAsync($"/ops/tenants/{d.TenantId}")).GetProperty("pendingAdministrators"), "userId").ToDictionary(r => r.Id, r => r.Name);
        Assert.Equal(("Name unavailable", "Fay Fine"), (pending[broken], pending[fine]));
    }

    [Fact]
    public async Task The_staff_list_still_never_contains_an_address()
    {
        var d = await DealershipAsync();
        var convertedAddress = NewAddress("cora");
        await AssignAsync(d.TenantId, await TestPeople.AddAsync(Sql, d.TenantId, convertedAddress, "Cora Converted"), d.Salesperson, d.Main);
        var otherAddress = NewAddress("pia");
        await WithAddressAsync(d, "Pia Other", otherAddress);

        var list = await StaffGetAsync($"/ops/tenants/{d.TenantId}/people");
        Assert.All(list.EnumerateArray(), p => Assert.Equal(["displayName", "isAdministrator", "joined", "state", "userId"],
            p.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));
        var text = list.GetRawText();
        foreach (var address in new[] { convertedAddress, otherAddress, d.Admin.Email, "example" })
            Assert.DoesNotContain(address, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Me_reads_the_encrypted_name_and_an_unreadable_self_is_Name_unavailable()
    {
        var d = await DealershipAsync();
        var me = await GetAsync(d.Admin.Client, "/api/me");
        Assert.Equal(("Ada Admin", d.Admin.Email), (me.GetProperty("displayName").GetString(), me.GetProperty("email").GetString()));

        await BreakAsync(d.TenantId, d.Admin.UserId);
        me = await GetAsync(d.Admin.Client, "/api/me");
        Assert.Equal(("Name unavailable", ""), (me.GetProperty("displayName").GetString(), me.GetProperty("email").GetString()));
        Assert.Equal(d.Admin.UserId, me.GetProperty("userId").GetGuid());
        Assert.True(me.GetProperty("isTenantAdmin").GetBoolean());
    }

    // ---------------------------------------------------------------- the key-encryption key cannot be reached

    /// <summary>Re-encrypts the person under a new data key of the dealership that this API host has never unwrapped (so nothing is cached).</summary>
    private async Task ReencryptUnderAFreshKeyAsync(Guid tenantId, Guid userId, string email, string name)
    {
        using var store = new DataKeyStore(t => TenantScope.Create(Sql, t), TestPeople.KekProvider());
        await store.RotateAsync(tenantId, default);
        var batch = await new AesGcmFieldEncryptor(store).EncryptManyAsync(tenantId, userId,
            [new FieldPlaintext(Purposes.PersonEmail, email), new FieldPlaintext(Purposes.PersonDisplayName, name)], default);
        await ExecAsync(tenantId, "UPDATE platform.[User] SET EmailEncrypted = @e, DisplayNameEncrypted = @n, EncryptionKeyId = @k WHERE Id = @id",
            ("@e", batch.Ciphertexts[0]), ("@n", batch.Ciphertexts[1]), ("@k", batch.KeyId), ("@id", userId));
    }

    [Fact]
    public async Task Me_answers_200_with_the_placeholder_when_the_key_encryption_key_cannot_be_reached_while_People_answers_503()
    {
        var d = await DealershipAsync();
        await ReencryptUnderAFreshKeyAsync(d.TenantId, d.Admin.UserId, d.Admin.Email, "Ada Admin");
        _kek.Unavailable = true;

        var me = await GetAsync(d.Admin.Client, "/api/me");
        Assert.Equal(("Name unavailable", ""), (me.GetProperty("displayName").GetString(), me.GetProperty("email").GetString()));
        Assert.Equal(d.TenantId, me.GetProperty("tenantId").GetGuid());
        var warning = Assert.Single(_api.Logs.Entries, e => e.Category == typeof(MeEndpoints).FullName && e.Level == LogLevel.Warning);
        Assert.Equal($"The name of user {d.Admin.UserId} in tenant {d.TenantId} could not be read (KeyEncryptionUnavailableException); /api/me answered with the placeholder",
            warning.Message);
        Assert.Null(warning.Exception);

        await ExpectAsync(HttpStatusCode.ServiceUnavailable, SendAsync(d.Admin.Client, HttpMethod.Get, "/api/admin/people"), "service-unavailable");
        Assert.DoesNotContain("example.com", LogText, StringComparison.OrdinalIgnoreCase);

        _kek.Unavailable = false;
        // The data-key store remembers an unreachable key-encryption key for DataKeyStore.UnavailableWindow (Task 5): let the window pass.
        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        me = await GetAsync(d.Admin.Client, "/api/me");
        Assert.Equal(("Ada Admin", d.Admin.Email), (me.GetProperty("displayName").GetString(), me.GetProperty("email").GetString()));
    }

    /// <summary>
    /// Final review C I1: the staff console's dealer page (<c>GET /ops/tenants/{id}</c>, which every page of the dealer area loads) does not fail
    /// during a key-encryption key outage: the pending administrators come back by id with "Name unavailable", and one Warning says so.
    /// </summary>
    [Fact]
    public async Task The_staff_dealer_page_answers_pending_administrators_with_the_placeholder_when_the_key_encryption_key_cannot_be_reached()
    {
        var d = await DealershipAsync();
        var pending = await ConvertedAsync(d, "Cy Pending");
        await ReencryptUnderAFreshKeyAsync(d.TenantId, pending, NewAddress("cy"), "Cy Pending");
        await OperatorAsync();
        _kek.Unavailable = true;

        var detail = await StaffGetAsync($"/ops/tenants/{d.TenantId}");

        Assert.Equal([(pending, "Name unavailable")], Rows(detail.GetProperty("pendingAdministrators"), "userId"));
        var warning = Assert.Single(_api.Logs.Entries, e => e.Category == typeof(OpsTenantListEndpoints).FullName && e.Level == LogLevel.Warning
                                                           && e.Message.Contains("pending administrator", StringComparison.Ordinal));
        Assert.Equal($"The names of 1 pending administrator(s) of tenant {d.TenantId} could not be read (KeyEncryptionUnavailableException); the dealer page answered with the placeholder",
            warning.Message);
        Assert.DoesNotContain("example.com", LogText, StringComparison.OrdinalIgnoreCase);

        _kek.Unavailable = false;
        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        detail = await StaffGetAsync($"/ops/tenants/{d.TenantId}");
        Assert.Equal([(pending, "Cy Pending")], Rows(detail.GetProperty("pendingAdministrators"), "userId"));
    }

    /// <summary>
    /// Final review C M8: the reads that show names answer 503 while the key-encryption key cannot be reached (past the key cache): the chat
    /// colleague list, History, the staff console's people list. (<c>/api/me</c> and the dealer page degrade instead: tests above.)
    /// </summary>
    [Theory]
    [InlineData("/api/chat/colleagues")]
    [InlineData("/api/admin/history")]
    [InlineData("staff people")]
    public async Task Reads_that_show_names_answer_503_while_the_key_encryption_key_cannot_be_reached(string path)
    {
        var d = await DealershipAsync();
        var colleague = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: "Lou Colleague");
        await AssignAsync(d.TenantId, colleague.UserId, d.Salesperson, d.Main);
        // A history row whose actor is the administrator: a rename through the API.
        await ExpectAsync(HttpStatusCode.OK, SendAsync(d.Admin.Client, HttpMethod.Put, $"/api/admin/people/{colleague.UserId}",
            new { displayName = "Lou Renamed", administrator = false, assignments = new[] { new { rooftopId = d.Main, roleIds = new[] { d.Salesperson } } } }));
        await ReencryptUnderAFreshKeyAsync(d.TenantId, d.Admin.UserId, d.Admin.Email, "Ada Admin");
        await ReencryptUnderAFreshKeyAsync(d.TenantId, colleague.UserId, colleague.Email, "Lou Renamed");
        var op = await OperatorAsync();
        _kek.Unavailable = true;

        var (client, url) = path == "staff people" ? (op.Client, $"/ops/tenants/{d.TenantId}/people") : (d.Admin.Client, path);
        await ExpectAsync(HttpStatusCode.ServiceUnavailable, SendAsync(client, HttpMethod.Get, url), "service-unavailable");
        Assert.DoesNotContain("example.com", LogText, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Final review C M1: "send again" to a person whose address does not decrypt is reported as not sent and uses up no hourly invitation, so
    /// following the advice to send it again later never exhausts the dealership's invitations.
    /// </summary>
    [Fact]
    public async Task Sending_again_to_an_unreadable_address_uses_up_no_hourly_invitation()
    {
        var d = await DealershipAsync();
        var unreadable = await ConvertedAsync(d, "Una Unreadable");
        await BreakAsync(d.TenantId, unreadable);

        for (var i = 0; i <= DealerPlatform.Api.Endpoints.Admin.PeopleInvitationLimit.Limit; i++)
            await ExpectAsync(HttpStatusCode.BadGateway, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{unreadable}/invitation"), "invite-email-failed");

        var readable = await ConvertedAsync(d, "Rae Readable");
        await ExpectAsync(HttpStatusCode.NoContent, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{readable}/invitation"));
    }

    /// <summary>
    /// Final review C M2: screens that show names decrypt the name only. A person whose address alone is damaged keeps their name on the staff
    /// list, among the pending administrators and among the chat colleagues; the dealer's People page, which shows addresses, shows them as
    /// "Name unavailable".
    /// </summary>
    [Fact]
    public async Task A_person_whose_address_alone_does_not_decrypt_keeps_their_name_where_only_names_are_shown()
    {
        var d = await DealershipAsync();
        var damaged = await ConvertedAsync(d, "Dee Damaged", UserStatus.Active);
        var pending = await ConvertedAsync(d, "Pip Pending");
        foreach (var id in new[] { damaged, pending })
            await ExecAsync(d.TenantId,
                "UPDATE platform.[User] SET EmailEncrypted = CAST(STUFF(EmailEncrypted, 20, 1, IIF(SUBSTRING(EmailEncrypted, 20, 1) = 0xFF, 0x00, 0xFF)) AS varbinary(max)) WHERE Id = @id",
                ("@id", id));

        var staff = Rows(await StaffGetAsync($"/ops/tenants/{d.TenantId}/people"), "userId").ToDictionary(r => r.Id, r => r.Name);
        Assert.Equal(("Dee Damaged", "Pip Pending"), (staff[damaged], staff[pending]));
        var pendingRows = Rows((await StaffGetAsync($"/ops/tenants/{d.TenantId}")).GetProperty("pendingAdministrators"), "userId").ToDictionary(r => r.Id, r => r.Name);
        Assert.Equal("Pip Pending", pendingRows[pending]);
        var colleagues = Rows(await GetAsync(d.Admin.Client, "/api/chat/colleagues"), "userId").ToDictionary(r => r.Id, r => r.Name);
        Assert.Equal("Dee Damaged", colleagues[damaged]);

        var people = (await GetAsync(d.Admin.Client, "/api/admin/people")).EnumerateArray().ToDictionary(p => p.GetProperty("id").GetGuid());
        Assert.Equal(("Name unavailable", ""), (people[damaged].GetProperty("displayName").GetString(), people[damaged].GetProperty("email").GetString()));
    }

    /// <summary>
    /// Final review C M3, A m4: an unreadable person is logged once per dealership and kind of read per interval in a process, not on every
    /// read (each chat client re-reads the colleague list on every presence change).
    /// </summary>
    [Fact]
    public async Task An_unreadable_person_is_logged_once_for_many_reads()
    {
        var d = await DealershipAsync();
        var broken = await ConvertedAsync(d, "Bri Broken", UserStatus.Active);
        await BreakAsync(d.TenantId, broken);

        for (var i = 0; i < 3; i++)
        {
            await StaffGetAsync($"/ops/tenants/{d.TenantId}/people");
            await GetAsync(d.Admin.Client, "/api/chat/colleagues");
        }

        Assert.Single(_api.Logs.Entries, e => e.Category == typeof(PeopleDirectory).FullName && e.Level == LogLevel.Error
                                              && e.Message.Contains(broken.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The address is read before the hourly count (ruling on Phase 1, item 5): a key-encryption key that cannot be reached answers 503 every
    /// time and uses up nothing, so once it is back the next send is not refused as over the limit. The staff reset shares the dealership's
    /// reset allowance and reads its recipient before the count too (Task 4 review m1): more staff resets than the limit, all 503, leave it whole.
    /// </summary>
    [Fact]
    public async Task An_unreachable_key_encryption_key_uses_up_neither_the_hourly_invitations_nor_the_resets()
    {
        var d = await DealershipAsync();
        var invitee = await TestPeople.AddAsync(Sql, d.TenantId, NewAddress("kim"), "Kim Invitee");
        await AssignAsync(d.TenantId, invitee, d.Salesperson, d.Main);
        var colleague = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: "Lou Colleague");
        await AssignAsync(d.TenantId, colleague.UserId, d.Salesperson, d.Main);
        // Both under a data key this host has never unwrapped, so every read needs the key-encryption key.
        await ReencryptUnderAFreshKeyAsync(d.TenantId, invitee, NewAddress("kim"), "Kim Invitee");
        await ReencryptUnderAFreshKeyAsync(d.TenantId, colleague.UserId, colleague.Email, "Lou Colleague");
        var op = await OperatorAsync();
        _kek.Unavailable = true;

        for (var i = 0; i < DealerPlatform.Api.Endpoints.Admin.PeopleInvitationLimit.Limit; i++)
            await ExpectAsync(HttpStatusCode.ServiceUnavailable, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{invitee}/invitation"), "service-unavailable");
        for (var i = 0; i < DealerPlatform.Api.Endpoints.Admin.PeopleResetLimit.Limit; i++)
            await ExpectAsync(HttpStatusCode.ServiceUnavailable, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{colleague.UserId}/two-factor-reset"),
                "service-unavailable");
        for (var i = 0; i < DealerPlatform.Api.Endpoints.Admin.PeopleResetLimit.Limit + 2; i++)
            await ExpectAsync(HttpStatusCode.ServiceUnavailable, SendAsync(op.Client, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/people/{colleague.UserId}/two-factor-reset",
                new { reason = "Ticket 4521: lost phone" }), "service-unavailable");
        Assert.Empty(await PeopleActionsAsync(d.TenantId, invitee));
        Assert.Empty(await PeopleActionsAsync(d.TenantId, colleague.UserId));

        _kek.Unavailable = false;
        // The data-key store remembers an unreachable key-encryption key for DataKeyStore.UnavailableWindow (Task 5): let the window pass.
        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        await ExpectAsync(HttpStatusCode.NoContent, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{invitee}/invitation"));
        var reset = await ExpectAsync(HttpStatusCode.OK, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{colleague.UserId}/two-factor-reset"));
        Assert.True(reset.GetProperty("noticeSent").GetBoolean());
        var staffReset = await ExpectAsync(HttpStatusCode.OK, SendAsync(op.Client, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/people/{colleague.UserId}/two-factor-reset",
            new { reason = "Ticket 4521: lost phone" }));
        Assert.True(staffReset.GetProperty("noticeSent").GetBoolean());
    }

    /// <summary>
    /// Task 4 review m3: a person whose address does not decrypt but whose name does shows the placeholder; posting their real (stored) name
    /// back differs from what was shown but renames nothing, so no People:NameChanged history is written.
    /// </summary>
    [Fact]
    public async Task Posting_the_stored_name_of_a_person_whose_address_does_not_decrypt_writes_no_rename_history()
    {
        var d = await DealershipAsync();
        var id = await TestPeople.AddAsync(Sql, d.TenantId, NewAddress("ana"), "Ana Address");
        await AssignAsync(d.TenantId, id, d.Salesperson, d.Main);
        // Alter one bit of the encrypted address only: the name still decrypts, the person as a whole is unreadable.
        await ExecAsync(d.TenantId, """
            UPDATE platform.[User] SET EmailEncrypted = SUBSTRING(EmailEncrypted, 1, 20)
                + CAST(CAST(SUBSTRING(EmailEncrypted, 21, 1) AS tinyint) ^ 1 AS binary(1)) + SUBSTRING(EmailEncrypted, 22, 8000)
            WHERE Id = @id
            """, ("@id", id));
        var list = await GetAsync(d.Admin.Client, "/api/admin/people");
        Assert.Equal("Name unavailable", list.EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == id).GetProperty("displayName").GetString());

        await ExpectAsync(HttpStatusCode.OK, SendAsync(d.Admin.Client, HttpMethod.Put, $"/api/admin/people/{id}",
            new { displayName = "Ana Address", administrator = false, assignments = new[] { new { rooftopId = d.Main, roleIds = new[] { d.Salesperson } } } }));
        Assert.Empty(await PeopleActionsAsync(d.TenantId, id));
    }

    // ---------------------------------------------------------------- nothing is sent to an unreadable address

    [Fact]
    public async Task Sending_an_invitation_to_a_person_whose_address_does_not_decrypt_reports_the_email_as_not_sent()
    {
        var d = await DealershipAsync();
        var id = await ConvertedAsync(d, "Una Unreadable");
        await BreakAsync(d.TenantId, id);
        var sent = _api.Emails.Sent.Count;

        await ExpectAsync(HttpStatusCode.BadGateway, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{id}/invitation"), "invite-email-failed");
        Assert.Equal(sent, _api.Emails.Sent.Count);
        // The invitation stands: the People list shows when it expires.
        var row = (await GetAsync(d.Admin.Client, "/api/admin/people")).EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == id);
        Assert.Equal(JsonValueKind.String, row.GetProperty("invitationExpiresAt").ValueKind);
        Assert.Equal(["People:InvitationSent"], await PeopleActionsAsync(d.TenantId, id));
        Assert.Contains(_api.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("(PersonUnreadable)", StringComparison.Ordinal)
                                                && e.Message.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("example.com", LogText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Inviting_a_person_whose_stored_address_turns_out_unreadable_answers_invitationSent_false_and_the_invitation_stands()
    {
        var d = await DealershipAsync();
        var sent = _api.Emails.Sent.Count;
        _tamper.Armed = true; // the new person's key id is replaced as it is inserted: stored, but not readable

        var body = await ExpectAsync(HttpStatusCode.Created, SendAsync(d.Admin.Client, HttpMethod.Post, "/api/admin/people", new
        {
            email = NewAddress("ivo"), displayName = "Ivo Invited", administrator = false,
            assignments = new[] { new { rooftopId = d.Main, roleIds = new[] { d.Salesperson } } },
        }));
        Assert.False(body.GetProperty("invitationSent").GetBoolean());
        var person = body.GetProperty("person");
        Assert.Equal(("Name unavailable", ""), (person.GetProperty("displayName").GetString(), person.GetProperty("email").GetString()));
        Assert.Equal(JsonValueKind.String, person.GetProperty("invitationExpiresAt").ValueKind);
        Assert.Equal(sent, _api.Emails.Sent.Count);
        var id = person.GetProperty("id").GetGuid();
        Assert.Equal(["People:Invited"], await PeopleActionsAsync(d.TenantId, id));
        // Not sent because the address could not be read (nothing was tried), not because a send failed.
        Assert.Contains(_api.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("(PersonUnreadable)", StringComparison.Ordinal)
                                                && e.Message.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_notice_to_an_unreadable_address_answers_noticeSent_false_and_the_change_stands()
    {
        var d = await DealershipAsync();
        var colleague = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: "Nia Notice");
        await AssignAsync(d.TenantId, colleague.UserId, d.Salesperson, d.Main);
        await BreakAsync(d.TenantId, colleague.UserId);
        var sent = _api.Emails.Sent.Count;

        // The dealer's two-factor reset.
        var reset = await ExpectAsync(HttpStatusCode.OK, SendAsync(d.Admin.Client, HttpMethod.Post, $"/api/admin/people/{colleague.UserId}/two-factor-reset"));
        Assert.False(reset.GetProperty("noticeSent").GetBoolean());
        Assert.Equal(["People:TwoFactorReset"], await PeopleActionsAsync(d.TenantId, colleague.UserId));

        // Staff making the same person an administrator.
        var op = await OperatorAsync();
        var made = await ExpectAsync(HttpStatusCode.OK, SendAsync(op.Client, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/people/{colleague.UserId}/administrator",
            new { reason = "Dealer asked us to make them an administrator" }));
        Assert.Equal((false, false), (made.GetProperty("noticeSent").GetBoolean(), made.GetProperty("alreadyAdministrator").GetBoolean()));
        Assert.Equal(["People:TwoFactorReset", "People:MadeAdministrator"], await PeopleActionsAsync(d.TenantId, colleague.UserId));

        Assert.Equal(sent, _api.Emails.Sent.Count);
        Assert.Equal(2, _api.Logs.Entries.Count(e => e.Level == LogLevel.Error && e.Message.Contains("(PersonUnreadable)", StringComparison.Ordinal)));
        Assert.DoesNotContain("example.com", LogText, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- the rename compares the name the page shows

    [Fact]
    public async Task A_rename_to_the_same_name_changes_nothing_and_writes_no_history()
    {
        var d = await DealershipAsync();
        var id = await TestPeople.AddAsync(Sql, d.TenantId, NewAddress("sam"), "Sam Same");
        await AssignAsync(d.TenantId, id, d.Salesperson, d.Main);

        var body = await ExpectAsync(HttpStatusCode.OK, SendAsync(d.Admin.Client, HttpMethod.Put, $"/api/admin/people/{id}",
            new { displayName = "Sam Same", administrator = false, assignments = new[] { new { rooftopId = d.Main, roleIds = new[] { d.Salesperson } } } }));
        Assert.Equal("Sam Same", body.GetProperty("displayName").GetString());
        Assert.Empty(await PeopleActionsAsync(d.TenantId, id));
    }

    [Fact]
    public async Task A_roles_only_change_of_an_unreadable_person_succeeds_and_renames_nothing()
    {
        var d = await DealershipAsync();
        var id = await TestPeople.AddAsync(Sql, d.TenantId, NewAddress("uri"), "Uri Unread");
        await AssignAsync(d.TenantId, id, d.Salesperson, d.Main);
        await BreakAsync(d.TenantId, id);
        var storedName = await StoredNameAsync(d.TenantId, id);

        // The edit form posts back the name it shows.
        var body = await ExpectAsync(HttpStatusCode.OK, SendAsync(d.Admin.Client, HttpMethod.Put, $"/api/admin/people/{id}",
            new { displayName = "Name unavailable", administrator = true, assignments = Array.Empty<object>() }));
        Assert.Equal(("Name unavailable", true), (body.GetProperty("displayName").GetString(), body.GetProperty("isAdministrator").GetBoolean()));
        Assert.Equal(["People:MadeAdministrator", "People:RolesChanged"], (await PeopleActionsAsync(d.TenantId, id)).Order(StringComparer.Ordinal));
        Assert.Equal(storedName, await StoredNameAsync(d.TenantId, id)); // the encrypted name was not written again
    }

    private async Task<byte[]> StoredNameAsync(Guid tenantId, Guid id)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<User>().Where(u => u.Id == id).Select(u => u.DisplayNameEncrypted).SingleAsync();
    }

    // ---------------------------------------------------------------- interceptors

    /// <summary>Counts the statements of every context of the host (or of one context) while started.</summary>
    private sealed class StatementCounter : DbCommandInterceptor
    {
        private int _count;
        private volatile bool _on;

        public void Start()
        {
            Interlocked.Exchange(ref _count, 0);
            _on = true;
        }

        public int Stop()
        {
            _on = false;
            return Volatile.Read(ref _count);
        }

        private void Hit()
        {
            if (_on)
                Interlocked.Increment(ref _count);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Hit();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Hit();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Hit();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>When armed, replaces the key id of the next person inserted with one the dealership does not have (once).</summary>
    private sealed class InsertTamper : DbCommandInterceptor
    {
        public volatile bool Armed;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Tamper(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Tamper(command);
            return ValueTask.FromResult(result);
        }

        private void Tamper(DbCommand command)
        {
            if (!Armed || !command.CommandText.Contains("INSERT INTO [platform].[User]", StringComparison.Ordinal))
                return;
            foreach (DbParameter parameter in command.Parameters)
            {
                if (parameter.Value is string value && value.StartsWith("dek-", StringComparison.Ordinal))
                {
                    parameter.Value = TestPeople.UnknownKeyId;
                    Armed = false;
                }
            }
        }
    }
}
