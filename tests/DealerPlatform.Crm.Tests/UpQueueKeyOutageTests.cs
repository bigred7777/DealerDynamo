using System.Net;
using System.Net.Http.Json;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests;

/// <summary>
/// People data encryption, final review C M4 and M8: a change of the up queue reads the names its answer shows before it commits, so while the
/// key-encryption key cannot be reached (past the key cache) the change is refused (503) and nothing is committed, instead of committing and
/// then answering 503; the queue read answers 503 too. Once the key is back the same change succeeds. Made-up example.com values.
/// </summary>
[Collection("platform")]
public sealed class UpQueueKeyOutageTests : IAsyncLifetime
{
    private static readonly string[] Sales = ["lead.read", "lead.write"];

    private readonly PlatformFixture _platform;
    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private readonly ApiFactory _api;

    public UpQueueKeyOutageTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform) { ConfigureServices = services => services.AddSingleton<IKeyEncryptionKeyProvider>(_kek) };
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    /// <summary>A key-encryption key that can be made unreachable and back.</summary>
    private sealed class SwitchableKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
    {
        public volatile bool Unavailable;

        /// <summary>Called on every unwrap (the key-vault round trip a data key not cached costs).</summary>
        public volatile Action? OnUnwrap;

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) =>
            Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
        {
            OnUnwrap?.Invoke();
            return Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Unwrap(kekId, wrapped, context);
        }
    }

    /// <summary>
    /// Whether another session would have to wait for the rooftop's queue lock right now: the same <c>UPDLOCK, HOLDLOCK</c> seek as
    /// <see cref="DealerPlatform.Crm.Showroom.UpQueueService"/>'s, with <c>LOCK_TIMEOUT 0</c> (error 1222 when the lock is held), rolled back.
    /// </summary>
    private bool QueueLocked(Guid tenantId, Guid rooftopId)
    {
        using var conn = Db.OpenAsync(Sql.AdminConnectionString + ";Pooling=false", tenantId).GetAwaiter().GetResult();
        using var tx = conn.BeginTransaction();
        using var cmd = new SqlCommand("""
            SET LOCK_TIMEOUT 0;
            SELECT COUNT(*) FROM crm.UpQueue WITH (UPDLOCK, HOLDLOCK, FORCESEEK (IX_UpQueue_TenantId_RooftopId (TenantId, RooftopId)))
            WHERE TenantId = @t AND RooftopId = @r;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@t", tenantId);
        cmd.Parameters.AddWithValue("@r", rooftopId);
        try
        {
            cmd.ExecuteScalar();
            return false;
        }
        catch (SqlException e) when (e.Number == 1222)
        {
            return true;
        }
        finally
        {
            if (tx.Connection is not null)
                tx.Rollback();
        }
    }

    /// <summary>Re-encrypts the person under a new data key of the dealership that the API host has never unwrapped (so nothing is cached).</summary>
    private async Task ReencryptUnderAFreshKeyAsync(Guid tenantId, Guid userId, string email, string name)
    {
        using var store = new DataKeyStore(t => TenantScope.Create(Sql, t), TestPeople.KekProvider());
        await store.RotateAsync(tenantId, default);
        var batch = await new AesGcmFieldEncryptor(store).EncryptManyAsync(tenantId, userId,
            [new FieldPlaintext(Purposes.PersonEmail, email), new FieldPlaintext(Purposes.PersonDisplayName, name)], default);
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        await Db.ExecAsync(conn, "UPDATE platform.[User] SET EmailEncrypted = @e, DisplayNameEncrypted = @n, EncryptionKeyId = @k WHERE Id = @id",
            ("@e", batch.Ciphertexts[0]), ("@n", batch.Ciphertexts[1]), ("@k", batch.KeyId), ("@id", userId));
    }

    private async Task<int> MembersAsync(Guid tenantId, Guid rooftopId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<UpQueue>().CountAsync(q => q.RooftopId == rooftopId);
    }

    [Fact]
    public async Task A_queue_change_during_a_key_encryption_key_outage_is_refused_before_it_commits()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "UpQueueKek");
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: "Sal Seller");
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Sales, a);
        await ReencryptUnderAFreshKeyAsync(tenantId, user.UserId, user.Email, "Sal Seller");
        _kek.Unavailable = true;

        var join = await user.Client.PostAsJsonAsync($"/api/showroom/{a}/up-queue/join", new { });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, join.StatusCode);
        Assert.Equal(0, await MembersAsync(tenantId, a)); // nothing committed: a retry is not "already in the queue"

        _kek.Unavailable = false;
        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        var again = await user.Client.PostAsJsonAsync($"/api/showroom/{a}/up-queue/join", new { });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(1, await MembersAsync(tenantId, a));
        Assert.Contains("Sal Seller", await again.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The read answers 503 too while the key cannot be reached (the queue's names need it).
        await ReencryptUnderAFreshKeyAsync(tenantId, user.UserId, user.Email, "Sal Seller");
        _kek.Unavailable = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await user.Client.GetAsync($"/api/showroom/{a}/up-queue")).StatusCode);
    }

    /// <summary>
    /// CRM showroom, Task 2 review m2: the open visits and the board name salespeople, so both answer 503 (not rows without names) while the
    /// key cannot be reached, and the names once it is back.
    /// </summary>
    [Theory]
    [InlineData("open-visits")]
    [InlineData("board")]
    public async Task Showroom_visits_answer_503_during_a_key_encryption_key_outage(string route)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "VisitsKek");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = "Eastern Standard Time" });
            await db.SaveChangesAsync();
        }
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: "Sal Seller");
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Sales, a);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Morgan", "Example");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new ShowroomVisit
            {
                TenantId = tenantId, RooftopId = a, CustomerId = customer, SalespersonId = user.UserId, UpType = UpType.Fresh,
                ArrivedAt = _api.Time.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync();
        }
        await ReencryptUnderAFreshKeyAsync(tenantId, user.UserId, user.Email, "Sal Seller");
        _kek.Unavailable = true;

        var refused = await user.Client.GetAsync($"/api/showroom/{a}/{route}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("https://dealer-platform/errors/service-unavailable", problem.GetProperty("type").GetString());

        _kek.Unavailable = false;
        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        var answered = await user.Client.GetAsync($"/api/showroom/{a}/{route}");
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        Assert.Contains("Sal Seller", await answered.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Final re-review N4: a change reads the names before it opens its transaction, so the key-vault round trip of a data key that is not cached
    /// never happens while the rooftop's queue lock is held (every other change and walk-in at the rooftop would wait behind it).
    /// </summary>
    [Fact]
    public async Task A_queue_change_reads_names_before_it_takes_the_queue_lock()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "UpQueueKekLock");
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: "Sal Seller");
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, Sales, a);
        await ReencryptUnderAFreshKeyAsync(tenantId, user.UserId, user.Email, "Sal Seller");
        var lockedAtUnwrap = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        _kek.OnUnwrap = () => lockedAtUnwrap.Enqueue(QueueLocked(tenantId, a));

        var join = await user.Client.PostAsJsonAsync($"/api/showroom/{a}/up-queue/join", new { });
        _kek.OnUnwrap = null;

        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        Assert.Contains("Sal Seller", await join.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.NotEmpty(lockedAtUnwrap); // the fresh data key was unwrapped during the change
        Assert.DoesNotContain(true, lockedAtUnwrap);
    }
}
