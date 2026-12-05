using System.Reflection;

namespace DealerPlatform.Data.Sql;

/// <summary>Loads the embedded <c>Sql/*.sql</c> scripts that migrations apply via <c>migrationBuilder.Sql</c>.</summary>
public static class SqlScripts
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
}
