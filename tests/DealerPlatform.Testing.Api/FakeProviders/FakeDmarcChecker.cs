using System.Collections.Concurrent;
using DealerPlatform.Crm.Onboarding;

namespace DealerPlatform.Testing.Api.FakeProviders;

/// <summary>
/// An in-memory <see cref="IDmarcChecker"/> (Plan 4 Task 13 fix round 1): <see cref="Txt"/> holds each domain's <c>_dmarc</c> TXT records; a
/// domain in <see cref="Unavailable"/> answers <see cref="DmarcStatus.Unavailable"/>. No live DNS lookups.
/// </summary>
public sealed class FakeDmarcChecker : IDmarcChecker
{
    public ConcurrentDictionary<string, List<string>> Txt { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentDictionary<string, bool> Unavailable { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> Lookups { get; } = new();

    public void Publish(string domain, string record = "v=DMARC1; p=quarantine; rua=mailto:dmarc@reports.example") => Txt[domain] = [record];

    public Task<DmarcStatus> CheckAsync(string domain, CancellationToken ct)
    {
        Lookups.Enqueue(domain);
        if (Unavailable.ContainsKey(domain))
            return Task.FromResult(DmarcStatus.Unavailable);
        return Task.FromResult(Txt.TryGetValue(domain, out var records) && DmarcRecord.AnyValid(records) ? DmarcStatus.Present : DmarcStatus.Missing);
    }
}
