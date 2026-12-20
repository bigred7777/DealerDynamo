using DealerPlatform.Data;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Reporting;

/// <summary>
/// People's names for CRM list and detail answers (CRM daily work, design 6.3): one read of the people directory per answer, never one per row.
/// </summary>
public interface ICrmPeopleNames
{
    /// <summary>
    /// The names of <paramref name="userIds"/>, read with one <see cref="PeopleDirectory.NamesOfAsync"/> (none for an empty set). Ids that are
    /// not people of the dealership are absent; a name that does not decrypt is <see cref="PeopleDirectory.UnavailableName"/>. While the
    /// key-encryption key cannot be reached (<see cref="KeyEncryptionUnavailableException"/>), every id maps to
    /// <see cref="PeopleDirectory.UnavailableName"/> and one Warning is logged, so the list still answers. That includes ids that are not people
    /// of the dealership (absent otherwise): during an outage a non-null name does not prove the id is a person.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> NamesAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct);
}

/// <summary>
/// The <see cref="ICrmPeopleNames"/> of the API (a singleton). Only an unreachable key-encryption key is turned into
/// <see cref="PeopleDirectory.UnavailableName"/>; every other failure propagates. The Warning carries the dealership id, the count and the
/// exception's type only, never a person's id or name. Readers that keep answering 503 during an outage (the store dashboard, the showroom
/// board and up queue) use the directory directly.
/// </summary>
public sealed partial class CrmPeopleNames(PeopleDirectory directory, ILogger<CrmPeopleNames> log) : ICrmPeopleNames
{
    public async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(userIds);
        var ids = userIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();
        try
        {
            return await directory.NamesOfAsync(db, ids, ct);
        }
        catch (KeyEncryptionUnavailableException e)
        {
            LogNamesUnavailable(log, db.Tenant.TenantId, ids.Count, e.GetType().Name);
            return ids.ToDictionary(id => id, _ => PeopleDirectory.UnavailableName);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "People names of tenant {TenantId}: {Count} name(s) answered as unavailable because the key-encryption key could not be used right now ({ExceptionType}).")]
    private static partial void LogNamesUnavailable(ILogger logger, Guid? tenantId, int count, string exceptionType);
}
