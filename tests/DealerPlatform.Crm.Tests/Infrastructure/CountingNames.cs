using DealerPlatform.Crm.Reporting;
using DealerPlatform.Data;

namespace DealerPlatform.Crm.Tests.Infrastructure;

/// <summary>The real reader, counting its calls and the ids of each.</summary>
public sealed class CountingNames : ICrmPeopleNames
{
    private readonly List<Guid[]> _calls = [];
    private ICrmPeopleNames? _inner;

    public CountingNames Wrap(ICrmPeopleNames inner)
    {
        _inner = inner;
        return this;
    }

    public IReadOnlyList<Guid[]> Calls
    {
        get { lock (_calls) return [.. _calls]; }
    }

    public void Reset()
    {
        lock (_calls)
            _calls.Clear();
    }

    public Task<IReadOnlyDictionary<Guid, string>> NamesAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        lock (_calls)
            _calls.Add([.. userIds.Distinct()]);
        return (_inner ?? throw new InvalidOperationException("The host has not built the names reader.")).NamesAsync(db, userIds, ct);
    }
}
