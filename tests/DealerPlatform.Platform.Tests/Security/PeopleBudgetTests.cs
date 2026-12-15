using System.Diagnostics;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>
/// People data encryption, Task 5 (spec E11, decision D15): listing 200 people adds under 50 ms of decryption on the test machine.
/// <para>
/// What is measured: the summed time of the decrypt calls of one <see cref="PeopleDirectory.AllAsync"/> (a timing decorator around the field
/// encryptor), never the SQL. Kept steady on a small shared machine without being made meaningless: the data key is unwrapped and the code
/// JIT-compiled by a warm-up read on its own context first; each measured run uses a fresh context (the directory caches per context, so a
/// reused one would decrypt nothing); a full collection runs before each run; the median of five runs is judged, so up to two disturbed runs
/// do not decide; every run must count exactly two decrypts per person. No retry, no skip, no widened limit. Never waits.
/// </para>
/// </summary>
[Collection("platform")]
public sealed class PeopleBudgetTests(PlatformFixture platform, ITestOutputHelper output)
{
    private const int People = 200;
    private const int Runs = 5;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(50);

    /// <summary>Sums the elapsed time of every decrypt and counts them; everything else passes through.</summary>
    internal sealed class TimingEncryptor(IFieldEncryptor inner, int repeat = 1) : IFieldEncryptor
    {
        private long _ticks;
        private int _calls;

        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _ticks));
        public int Calls => Volatile.Read(ref _calls);

        public void Reset()
        {
            Interlocked.Exchange(ref _ticks, 0);
            Interlocked.Exchange(ref _calls, 0);
        }

        public Task<EncryptedValue> EncryptAsync(Guid tenantId, string purpose, Guid rowId, string plaintext, CancellationToken ct) =>
            inner.EncryptAsync(tenantId, purpose, rowId, plaintext, ct);

        public Task<EncryptedBatch> EncryptManyAsync(Guid tenantId, Guid rowId, IReadOnlyList<FieldPlaintext> fields, CancellationToken ct) =>
            inner.EncryptManyAsync(tenantId, rowId, fields, ct);

        public async Task<string> DecryptAsync(Guid tenantId, string purpose, Guid rowId, EncryptedValue value, CancellationToken ct)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                var result = await inner.DecryptAsync(tenantId, purpose, rowId, value, ct);
                // Kill check seam: repeat > 1 does the same work again inside the measured window.
                for (var i = 1; i < repeat; i++)
                    result = await inner.DecryptAsync(tenantId, purpose, rowId, value, ct);
                return result;
            }
            finally
            {
                Interlocked.Add(ref _ticks, Stopwatch.GetTimestamp() - start);
                Interlocked.Increment(ref _calls);
            }
        }
    }

    [Fact]
    public async Task Decrypting_a_list_of_200_people_stays_under_50_ms()
    {
        var sql = platform.Sql;
        var tenantId = (await TestData.SeedTenantAsync(sql, "Budget " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        await using (var db = TenantScope.Create(sql, tenantId))
        {
            for (var i = 0; i < People; i++)
                db.Add(await TestPeople.NewAsync(sql, tenantId, $"person{i:D3}.{Guid.NewGuid():N}@example.com", $"Person {i:D3} Example", UserStatus.Active));
            await db.SaveChangesAsync();
        }

        // A cold data-key store, so the warm-up (not a measured run) pays for the unwrap.
        using var store = new DataKeyStore(t => TenantScope.Create(sql, t), TestPeople.KekProvider());
        var timing = new TimingEncryptor(new AesGcmFieldEncryptor(store));
        var directory = new PeopleDirectory(timing, TestPeople.Fingerprints(sql), NullLogger<PeopleDirectory>.Instance);
        await using (var warm = TenantScope.Create(sql, tenantId))
            Assert.Equal(People, (await directory.AllAsync(warm, default)).Count);

        var runs = new List<TimeSpan>();
        for (var run = 0; run < Runs; run++)
        {
            await using var db = TenantScope.Create(sql, tenantId);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            timing.Reset();
            var people = await directory.AllAsync(db, default);
            Assert.Equal(People, people.Count);
            Assert.All(people, p => Assert.True(p.Readable));
            Assert.Equal(2 * People, timing.Calls); // a name and an address per person: nothing was skipped or served from a cache
            runs.Add(timing.Elapsed);
        }

        var median = runs.Order().ElementAt(Runs / 2);
        output.WriteLine($"Decrypting {People} people (ms): {string.Join(", ", runs.Select(r => r.TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)))}; "
            + $"median {median.TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}");
        Assert.True(median < Budget, $"Median {median.TotalMilliseconds:F2} ms is over the {Budget.TotalMilliseconds} ms budget.");
    }
}
