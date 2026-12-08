using System.Collections.Concurrent;
using DealerPlatform.Crm.Onboarding;

namespace DealerPlatform.Testing.Api.FakeProviders;

/// <summary>
/// An in-memory <see cref="IDnsZoneClient"/> (Plan 4 Task 13): the platform zone as Azure DNS would hold it, with every write recorded. No live
/// calls. <see cref="Fail"/> injects a failure (thrown before the write). Zone names are reserved test domains (<c>.example</c>).
/// </summary>
public sealed class FakeDnsZone(string zoneName = FakeDnsZone.DefaultZone) : IDnsZoneClient
{
    public const string DefaultZone = "send.dealer.example";

    public sealed record Write(string Operation, string RelativeName, string? Target);

    public string ZoneName { get; } = zoneName;

    /// <summary>The CNAME record sets: relative name → target.</summary>
    public ConcurrentDictionary<string, string> Cnames { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<Write> Writes { get; } = new();

    /// <summary>An exception to throw instead of writing (null: write).</summary>
    public Func<Write, Exception?>? Fail { get; set; }

    /// <summary>The record set holding <paramref name="fqdn"/> in this zone, if any (for the fake SendGrid's validation).</summary>
    public string? Lookup(string fqdn)
    {
        var name = fqdn.TrimEnd('.').ToLowerInvariant();
        if (!name.EndsWith("." + ZoneName, StringComparison.Ordinal))
            return null;
        return Cnames.TryGetValue(name[..^(ZoneName.Length + 1)], out var target) ? target : null;
    }

    public Task UpsertCnameAsync(string relativeName, string target, CancellationToken ct)
    {
        var write = new Write("upsert", relativeName, target);
        if (Fail?.Invoke(write) is { } e)
            throw e;
        Writes.Enqueue(write);
        Cnames[relativeName] = target;
        return Task.CompletedTask;
    }

    public Task DeleteRecordAsync(string relativeName, CancellationToken ct)
    {
        var write = new Write("delete", relativeName, null);
        if (Fail?.Invoke(write) is { } e)
            throw e;
        Writes.Enqueue(write);
        Cnames.TryRemove(relativeName, out _);
        return Task.CompletedTask;
    }
}
