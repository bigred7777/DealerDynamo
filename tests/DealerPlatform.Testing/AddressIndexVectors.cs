namespace DealerPlatform.Testing;

/// <summary>
/// One pair of addresses and the two layers of the rule before people data encryption Task 3: whether the unique index on
/// (TenantId, Email) refuses the second once the first exists (<see cref="IndexRefuses"/>), and whether the application's address lookup of
/// that time (<c>AdminEndpoints.PersonWithAddressAsync</c> at 6ab4a1d: the trimmed address upper-cased with <c>ToUpperInvariant</c>, compared
/// with <c>UPPER(Email)</c> under the column's collation) finds the first when the second is typed (<see cref="LookupSameBeforeTask3"/>).
/// From Task 3 that lookup goes through the fingerprint (with the plain index's comparison as a fallback while the index exists).
/// </summary>
public sealed record AddressIndexVector(string Name, string First, string Second, bool IndexRefuses, bool LookupSameBeforeTask3);

/// <summary>
/// People data encryption, Task 1: today's rule for "the same address" in one dealership, characterised before the plain index
/// <c>IX_User_TenantId_Email</c> goes away (Task 7). Recorded on 14 Dec 2026 by inserting each pair as two people of one dealership
/// under that index; <c>PeopleColumnsTests</c> re-checks every verdict while the index exists. The fingerprint (Task 2) must agree
/// with these verdicts or name the pair as an accepted difference. Non-ASCII characters are written as escapes so the source is
/// unambiguous (a composed and a decomposed letter look identical).
/// </summary>
public static class AddressIndexVectors
{
    /// <summary>When the verdicts were recorded.</summary>
    public const string RecordedOn = "14 Dec 2026";

    /// <summary>The database's default collation in the probe (<c>DATABASEPROPERTYEX(DB_NAME(), 'Collation')</c>).</summary>
    public const string DatabaseCollation = "SQL_Latin1_General_CP1_CI_AS";

    /// <summary>The collation <c>platform.User.Email</c> had (dropped by people data encryption Task 8), which the index compared under.</summary>
    public const string EmailColumnCollation = "SQL_Latin1_General_CP1_CI_AS";

    /// <summary>The engine the probe ran on (the pinned test container, <c>SERVERPROPERTY('ProductVersion')</c>), not Azure SQL Database.</summary>
    public const string EngineVersion = "SQL Server 2022 16.0.4315.2 (mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04)";

    public static IReadOnlyList<AddressIndexVector> All { get; } =
    [
        new("letter case", "alex.sample@example.com", "ALEX.SAMPLE@EXAMPLE.COM", IndexRefuses: true, LookupSameBeforeTask3: true),
        new("surrounding spaces", "blair.sample@example.com", " blair.sample@example.com ", IndexRefuses: false, LookupSameBeforeTask3: true),
        new("trailing space only", "casey.sample@example.com", "casey.sample@example.com ", IndexRefuses: true, LookupSameBeforeTask3: true),
        new("composed and decomposed e acute", "ren\u00E9@example.com", "rene\u0301@example.com", IndexRefuses: true, LookupSameBeforeTask3: true),
        new("full-width and ordinary Latin letters", "dana@example.com", "\uFF44\uFF41\uFF4E\uFF41@example.com", IndexRefuses: true, LookupSameBeforeTask3: true),
        new("sharp s and ss", "stra\u00DFe@example.com", "strasse@example.com", IndexRefuses: true, LookupSameBeforeTask3: true),
        new("dotless i and i", "k\u0131m@example.com", "kim@example.com", IndexRefuses: false, LookupSameBeforeTask3: true),
        new("dotted capital I and i", "\u0130van@example.com", "ivan@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
        new("two different local parts", "erin@example.com", "evan@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
        // Added after the Task 2 review (recorded 14 Dec 2026 the same way). The first two pass AdminEndpoints.ValidEmail; the last four are
        // refused by it (the framework's parser composes them) but other paths that check with MailAddress alone could store them.
        new("micro sign and Greek mu", "\u00B5u@example.com", "\u03BCu@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
        new("long s and s", "\u017Fam@example.com", "sam@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
        new("Kelvin sign and K", "\u212Aai@example.com", "kai@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
        new("Ohm sign and Greek capital omega", "\u2126mar@example.com", "\u03A9mar@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
        new("CJK compatibility ideograph and its unified ideograph", "\uF900@example.com", "\u8C48@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
        new("Greek ano teleia and middle dot", "a\u0387b@example.com", "a\u00B7b@example.com", IndexRefuses: false, LookupSameBeforeTask3: false),
    ];
}
