namespace DealerPlatform.Testing;

/// <summary>One pair of addresses and whether today's unique index on (TenantId, Email) refuses the second once the first exists.</summary>
public sealed record AddressIndexVector(string Name, string First, string Second, bool IndexRefuses);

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

    /// <summary>The collation of <c>platform.User.Email</c>, which the index compares under.</summary>
    public const string EmailColumnCollation = "SQL_Latin1_General_CP1_CI_AS";

    /// <summary>The engine the probe ran on (the pinned test container, <c>SERVERPROPERTY('ProductVersion')</c>), not Azure SQL Database.</summary>
    public const string EngineVersion = "SQL Server 2022 16.0.4315.2 (mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04)";

    public static IReadOnlyList<AddressIndexVector> All { get; } =
    [
        new("letter case", "alex.sample@example.com", "ALEX.SAMPLE@EXAMPLE.COM", IndexRefuses: true),
        new("surrounding spaces", "blair.sample@example.com", " blair.sample@example.com ", IndexRefuses: false),
        new("trailing space only", "casey.sample@example.com", "casey.sample@example.com ", IndexRefuses: true),
        new("composed and decomposed e acute", "ren\u00E9@example.com", "rene\u0301@example.com", IndexRefuses: true),
        new("full-width and ordinary Latin letters", "dana@example.com", "\uFF44\uFF41\uFF4E\uFF41@example.com", IndexRefuses: true),
        new("sharp s and ss", "stra\u00DFe@example.com", "strasse@example.com", IndexRefuses: true),
        new("dotless i and i", "k\u0131m@example.com", "kim@example.com", IndexRefuses: false),
        new("dotted capital I and i", "\u0130van@example.com", "ivan@example.com", IndexRefuses: false),
        new("two different local parts", "erin@example.com", "evan@example.com", IndexRefuses: false),
    ];
}
