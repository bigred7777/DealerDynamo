using System.Text.RegularExpressions;

namespace DealerPlatform.Data.Sql;

/// <summary>
/// Loads the embedded SQL scripts. Two kinds (see Sql/README.md):
/// <list type="bullet">
/// <item><b>Frozen</b> (<c>Sql/*.sql</c>): tables, types, constraints, manifest rows, schema-bound predicate functions. Applied once,
/// by the migration that introduced them, and never edited after merge (a hash test enforces it).</item>
/// <item><b>Repeatable</b> (<c>Sql/Repeatable/*.sql</c>): procedures and triggers, all <c>CREATE OR ALTER</c>. Re-applied on every
/// deploy by the migrator in <see cref="RepeatableNames"/> order, so the database always runs the HEAD definitions.</item>
/// </list>
/// </summary>
public static partial class SqlScripts
{
    private static readonly string FrozenPrefix = typeof(SqlScripts).Namespace + ".";
    private static readonly string RepeatablePrefix = typeof(SqlScripts).Namespace + ".Repeatable.";

    private static readonly string[] Resources = typeof(SqlScripts).Assembly.GetManifestResourceNames()
        .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) && n.StartsWith(FrozenPrefix, StringComparison.Ordinal))
        .ToArray();

    /// <summary>Repeatable script file names, in apply order (ordinal by name, i.e. by their number prefix).</summary>
    public static IReadOnlyList<string> RepeatableNames { get; } = Resources
        .Where(n => n.StartsWith(RepeatablePrefix, StringComparison.Ordinal))
        .Select(n => n[RepeatablePrefix.Length..])
        .Order(StringComparer.Ordinal)
        .ToArray();

    /// <summary>Frozen script file names (ordinal by name).</summary>
    public static IReadOnlyList<string> FrozenNames { get; } = Resources
        .Where(n => !n.StartsWith(RepeatablePrefix, StringComparison.Ordinal))
        .Select(n => n[FrozenPrefix.Length..])
        .Order(StringComparer.Ordinal)
        .ToArray();

    /// <summary>Returns the script text. <paramref name="name"/> is the file name (frozen or repeatable), with or without the .sql extension.</summary>
    public static string Get(string name)
    {
        var file = name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? name : name + ".sql";
        var resource = Resources.SingleOrDefault(n => string.Equals(n, FrozenPrefix + file, StringComparison.OrdinalIgnoreCase)
                                                      || string.Equals(n, RepeatablePrefix + file, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Embedded SQL script '{file}' not found.", nameof(name));
        using var stream = typeof(SqlScripts).Assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Returns the script split into batches on lines containing only <c>GO</c>, for one <c>migrationBuilder.Sql</c>
    /// call per batch (CREATE FUNCTION/PROCEDURE/SCHEMA must start a batch). Empty batches are dropped.
    /// </summary>
    public static IReadOnlyList<string> GetBatches(string name) =>
        BatchSeparator().Split(Get(name))
            .Select(b => b.Trim())
            .Where(b => b.Length > 0)
            .ToList();

    /// <summary>Every batch of every repeatable script, in apply order.</summary>
    public static IEnumerable<string> RepeatableBatches() => RepeatableNames.SelectMany(GetBatches);

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();
}
