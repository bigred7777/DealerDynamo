using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>
/// One pair of names and where each order puts them: <see cref="SqlFirstBefore"/>, whether <c>ORDER BY DisplayName, Id</c> on
/// <c>platform.User</c> (what the people lists used until people data encryption Task 4) lists <see cref="First"/> before
/// <see cref="Second"/>; <see cref="NameOrderFirstBefore"/>, whether <see cref="PeopleDirectory.NameOrder"/> (what they use from Task 4) does.
/// <see cref="First"/> is always given the lower id, so a pair the database calls equal is listed First, Second by <c>ORDER BY ..., Id</c>;
/// some pairs put the name that sorts later first, so an order by id alone does not pass.
/// </summary>
public sealed record NameOrderVector(string Name, string First, string Second, bool SqlFirstBefore, bool NameOrderFirstBefore);

/// <summary>
/// People data encryption, Task 4: the people lists are ordered in the application (<see cref="PeopleDirectory.NameOrder"/>: invariant
/// culture ignoring case, then ordinal, then the id) instead of by SQL Server under the column's collation (SQL_Latin1_General_CP1_CI_AS,
/// recorded in <see cref="AddressIndexVectors.EmailColumnCollation"/> for the address; the name column has the same collation). Recorded on
/// 14 Dec 2026 against the pinned test container; every verdict is re-checked on each run (the SQL side while the plain column exists), so
/// a change of either order is noticed. The pairs where the two disagree were accepted by the owner. Non-ASCII letters are written as
/// escapes so the source is unambiguous.
/// </summary>
[Collection("platform")]
public sealed class NameOrderVectorTests(PlatformFixture platform)
{
    /// <summary>When the verdicts were recorded.</summary>
    public const string RecordedOn = "14 Dec 2026";

    public static IReadOnlyList<NameOrderVector> All { get; } =
    [
        // Hyphen and apostrophe: ignored by the database's (Windows) word sort, ordinary punctuation that sorts before letters for NameOrder.
        new("hyphen", "Anna", "Ann-Marie", SqlFirstBefore: true, NameOrderFirstBefore: false),
        new("hyphen, later", "Marya", "Mary-Kate", SqlFirstBefore: true, NameOrderFirstBefore: false),
        new("hyphen in a surname", "Smithers", "Smith-Jones", SqlFirstBefore: true, NameOrderFirstBefore: false),
        new("apostrophe", "Oakley", "O'Brien", SqlFirstBefore: true, NameOrderFirstBefore: false),
        new("apostrophe, later", "Dalton", "D'Angelo", SqlFirstBefore: true, NameOrderFirstBefore: false),
        // Names equal but for case: the database breaks the tie by id, NameOrder by ordinal (upper case first) before the id.
        new("letter case only", "de Vries", "De Vries", SqlFirstBefore: true, NameOrderFirstBefore: false),
        new("space before a letter", "Van Dyke", "Vance", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("e acute against e", "\u00C9mile", "Emily", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("diaeresis is a secondary difference", "Zoe", "Zo\u00EB", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("n tilde", "Nu\u00F1ez", "Nunn", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("AE ligature as ae", "\u00C6sir", "Aesop", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("sharp s against ss", "Strauss", "Strau\u00DF", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("O with stroke", "\u00D8yvind", "Oz", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("L with stroke", "Lucy", "\u0141ukasz", SqlFirstBefore: true, NameOrderFirstBefore: true),
        new("plain letters", "Avery", "Blake", SqlFirstBefore: true, NameOrderFirstBefore: true),
        // First (the lower id) sorts after Second by name: an order by id alone would put First first, so these make the SQL half fail
        // if the query stops ordering by name (Task 4 review I1).
        new("plain letters, lower id last", "Blake", "Avery", SqlFirstBefore: false, NameOrderFirstBefore: false),
        new("hyphen, lower id last", "Ann-Marie", "Anna", SqlFirstBefore: false, NameOrderFirstBefore: true),
        new("apostrophe, lower id last", "O'Brien", "Oakley", SqlFirstBefore: false, NameOrderFirstBefore: true),
    ];

    private SqlServerFixture Sql => platform.Sql;

    [Fact]
    public void The_sources_spell_each_pair_differently()
    {
        foreach (var v in All)
            Assert.False(string.Equals(v.First, v.Second, StringComparison.Ordinal), v.Name);
    }

    [Fact]
    public void NameOrder_verdicts_are_as_recorded()
    {
        var wrong = new List<string>();
        foreach (var v in All)
        {
            // Ids as the database orders them: First the lower one.
            var first = new Person(new Guid("00000000-0000-0000-0000-000000000001"), v.First, "", true);
            var second = new Person(new Guid("00000000-0000-0000-0000-000000000002"), v.Second, "", true);
            var before = PeopleDirectory.NameOrder.Compare(first, second) < 0;
            if (before != v.NameOrderFirstBefore)
                wrong.Add($"{v.Name}: NameOrder puts {(before ? "First" : "Second")} first");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task Sql_verdicts_are_as_recorded_under_the_name_columns_collation()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, "Name order " + Guid.NewGuid().ToString("N")[..10]);
        // Ids in insert order (as SQL Server orders a uniqueidentifier): each pair's First gets the lower id.
        var rows = new List<(int Vector, bool IsFirst, Guid Id)>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            for (var i = 0; i < All.Count; i++)
            {
                foreach (var (name, isFirst) in new[] { (All[i].First, true), (All[i].Second, false) })
                {
                    var id = PeopleWriter.NewId();
                    // Plain-only rows: only the plain column's order is examined here.
                    db.Add(new User { Id = id, TenantId = tenantId, Email = $"order.{Guid.NewGuid():N}@example.com", DisplayName = name, Status = UserStatus.Invited });
                    rows.Add((i, isFirst, id));
                }
            }
            await db.SaveChangesAsync();
        }

        var collation = (string)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID(N'platform.[User]') AND name = N'DisplayName'"))!;
        Assert.Equal(AddressIndexVectors.EmailColumnCollation, collation);

        await using var read = TenantScope.Create(Sql, tenantId);
        var ordered = await read.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId)
            .OrderBy(u => u.DisplayName).ThenBy(u => u.Id).Select(u => u.Id).ToListAsync();
        var position = ordered.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);

        var wrong = new List<string>();
        for (var i = 0; i < All.Count; i++)
        {
            var first = rows.Single(r => r.Vector == i && r.IsFirst).Id;
            var second = rows.Single(r => r.Vector == i && !r.IsFirst).Id;
            var before = position[first] < position[second];
            if (before != All[i].SqlFirstBefore)
                wrong.Add($"{All[i].Name}: ORDER BY puts {(before ? "First" : "Second")} first");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>The pairs whose order changed with Task 4: exactly these were accepted by name.</summary>
    [Fact]
    public void The_accepted_differences_are_exactly_these()
    {
        Assert.Equal(
            ["hyphen", "hyphen, later", "hyphen in a surname", "apostrophe", "apostrophe, later", "letter case only", "hyphen, lower id last",
                "apostrophe, lower id last"],
            All.Where(v => v.SqlFirstBefore != v.NameOrderFirstBefore).Select(v => v.Name));
    }
}
