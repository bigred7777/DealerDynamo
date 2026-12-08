using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// Email slugs (Plan 4 Task 13, spec 7.8, ruling 3): the dealer group's names its sending subdomain <c>{tenantSlug}.{parent}</c>, a rooftop's
/// the local part of its From address <c>{rooftopSlug}@...</c>.
/// <list type="bullet">
/// <item><b>Derived</b> deterministically from the name (<see cref="Derive"/>): accents and ligatures transliterated to ASCII, anything else
/// that is not a letter or digit stripped to a hyphen, lower case, runs of hyphens collapsed, hyphens trimmed, at most <see cref="MaxLength"/>
/// characters (cut at the limit, trailing hyphen trimmed again); nothing left gives the fallback (<c>dealer</c> / <c>store</c>).</item>
/// <item><b>Reserved</b> names (<see cref="IsReserved"/>: infrastructure labels such as <c>www</c>, <c>mail</c>, <c>api</c>, <c>admin</c>,
/// SendGrid's own <c>em{digits}</c>, <c>url{digits}</c>, <c>s1</c>, <c>s2</c>, purely numeric labels, and mailbox roles such as <c>postmaster</c>) are never used
/// as they are: they get a numeric suffix, as a collision does.</item>
/// <item><b>Stored once</b> (<see cref="MessagingSlug"/>, manifest ReadInsert) at first use, then always read back: renaming the tenant or
/// rooftop never moves its addresses or DNS names.</item>
/// <item><b>Unique</b>: a tenant slug platform-wide, a rooftop slug within its tenant (unique indexes). The first free candidate of
/// <c>slug</c>, <c>slug-2</c>, <c>slug-3</c>... is taken; a tenant slug collision is seen only as the index's unique violation (RLS hides other
/// tenants' rows), so each candidate is tried in its own statement.</item>
/// </list>
/// </summary>
public static partial class EmailSlugs
{
    public const int MaxLength = MessagingSlug.MaxSlugLength;

    /// <summary>The most numeric suffixes tried before giving up.</summary>
    public const int MaxAttempts = 100;

    public const string TenantFallback = "dealer";
    public const string RooftopFallback = "store";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
    {
        "www", "mail", "email", "smtp", "imap", "pop", "pop3", "mx", "ns", "ns1", "ns2", "dns", "api", "admin", "administrator", "app", "apps",
        "s1", "s2", "dkim", "spf", "dmarc", "bounce", "bounces", "return", "link", "links", "click", "track", "tracking", "url", "ftp",
        "webmail", "autodiscover", "autoconfig", "root", "postmaster", "hostmaster", "webmaster", "abuse", "noreply", "no-reply", "support",
        "security", "info", "test", "dealerdynamo", "dd",
    };

    /// <summary>Whether <paramref name="slug"/> may not be used as it is (it then gets a numeric suffix).</summary>
    public static bool IsReserved(string slug) => ReservedNames.Contains(slug) || SendGridLabel().IsMatch(slug);

    /// <summary>A stored slug's shape: <c>[a-z0-9-]</c>, 1 to <see cref="MaxLength"/>, no leading or trailing hyphen.</summary>
    public static bool IsValid(string? slug) => slug is { Length: > 0 and <= MaxLength } && Shape().IsMatch(slug);

    /// <summary>The slug derived from <paramref name="name"/> (pure; see the class summary), or <paramref name="fallback"/> when nothing is left.</summary>
    public static string Derive(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.Normalize(NormalizationForm.FormKD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                continue;
            var lower = char.ToLowerInvariant(c);
            builder.Append(lower switch
            {
                >= 'a' and <= 'z' or >= '0' and <= '9' => lower.ToString(),
                'ß' => "ss",
                'æ' => "ae",
                'œ' => "oe",
                'ø' => "o",
                'đ' or 'ð' => "d",
                'ł' => "l",
                'þ' => "th",
                'ı' => "i",
                '&' => "-and-",
                _ => "-",
            });
        }

        var slug = Hyphens().Replace(builder.ToString(), "-").Trim('-');
        if (slug.Length > MaxLength)
            slug = slug[..MaxLength].TrimEnd('-');
        return slug.Length == 0 ? fallback : slug;
    }

    /// <summary>The <paramref name="n"/>-th candidate of <paramref name="slug"/> (n ≥ 2: <c>slug-n</c>, the base cut so the whole fits).</summary>
    public static string Candidate(string slug, int n)
    {
        if (n <= 1)
            return slug;
        var suffix = "-" + n.ToString(CultureInfo.InvariantCulture);
        var head = slug.Length + suffix.Length > MaxLength ? slug[..(MaxLength - suffix.Length)].TrimEnd('-') : slug;
        return head + suffix;
    }

    /// <summary>The first candidates of <paramref name="baseSlug"/> that are not reserved, in order.</summary>
    public static IEnumerable<string> Candidates(string baseSlug) =>
        Enumerable.Range(1, MaxAttempts).Select(n => Candidate(baseSlug, n)).Where(c => !IsReserved(c));

    /// <summary>The tenant's slug: read back, or derived from its name and stored. Needs no open transaction (each candidate is its own statement).</summary>
    public static async Task<string> EnsureTenantSlugAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (await StoredAsync(db, null, ct) is { } stored)
            return stored;
        var name = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name).SingleAsync(ct);
        return await StoreAsync(db, tenantId, null, Derive(name, TenantFallback), ct);
    }

    /// <summary>The rooftop's slug: read back, or derived from its name and stored (unique within the tenant). As <see cref="EnsureTenantSlugAsync"/>.</summary>
    public static async Task<string> EnsureRooftopSlugAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (await StoredAsync(db, rooftopId, ct) is { } stored)
            return stored;
        var name = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == rooftopId).Select(r => r.Name).SingleAsync(ct);
        return await StoreAsync(db, tenantId, rooftopId, Derive(name, RooftopFallback), ct);
    }

    /// <summary>The stored slug of the unit, or null.</summary>
    public static Task<string?> StoredAsync(PlatformDbContext db, Guid? rooftopId, CancellationToken ct) =>
        db.Set<MessagingSlug>().AsNoTracking().Where(s => s.RooftopId == rooftopId).Select(s => s.Slug).SingleOrDefaultAsync(ct);

    private static async Task<string> StoreAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string baseSlug, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Slugs are stored outside a transaction: a unique violation would doom the caller's transaction.");
        foreach (var candidate in Candidates(baseSlug))
        {
            // A rooftop slug taken within the tenant is visible: skipped without a write. A tenant slug of another tenant is not (RLS).
            if (rooftopId is not null && await db.Set<MessagingSlug>().AnyAsync(s => s.RooftopId != null && s.Slug == candidate, ct))
                continue;
            var row = new MessagingSlug { TenantId = tenantId, RooftopId = rooftopId, Slug = candidate };
            db.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
                db.Entry(row).State = EntityState.Detached;
                return candidate;
            }
            catch (DbUpdateException e) when (UniqueIndex(e) is { } index)
            {
                db.Entry(row).State = EntityState.Detached;
                // The unit got its slug concurrently: that one stands.
                if (index == "UX_MessagingSlug_Unit" && await StoredAsync(db, rooftopId, ct) is { } stored)
                    return stored;
            }
        }

        throw new InvalidOperationException("No free email slug was found for the unit.");
    }

    /// <summary>The name of the unique index a save violated (2601/2627), or null for any other failure.</summary>
    private static string? UniqueIndex(DbUpdateException e) =>
        e.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } sql
            ? new[] { "UX_MessagingSlug_Unit", "UX_MessagingSlug_TenantSlug", "UX_MessagingSlug_RooftopSlug" }.FirstOrDefault(i => sql.Message.Contains(i, StringComparison.Ordinal)) ?? "unknown"
            : null;

    // SendGrid's own label shapes, and (fix round 1, M6) purely numeric labels.
    [GeneratedRegex("^(?:(?:em|url|s|o)[0-9]+|[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SendGridLabel();

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    [GeneratedRegex("-{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Hyphens();
}
