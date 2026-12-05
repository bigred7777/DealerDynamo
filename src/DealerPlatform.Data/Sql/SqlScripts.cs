using System.Text.RegularExpressions;

namespace DealerPlatform.Data.Sql;

/// <summary>Loads the embedded <c>Sql/*.sql</c> scripts that migrations apply via <c>migrationBuilder.Sql</c>.</summary>
public static partial class SqlScripts
{
    /// <summary>Returns the script text. <paramref name="name"/> is the file name, with or without the .sql extension.</summary>
    public static string Get(string name)
    {
        var file = name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? name : name + ".sql";
        var assembly = typeof(SqlScripts).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .SingleOrDefault(n => n.EndsWith("." + file, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Embedded SQL script '{file}' not found.", nameof(name));
        using var stream = assembly.GetManifestResourceStream(resource)!;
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

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();
}
