using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DealerPlatform.Data.Sql;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// The script rule (src/DealerPlatform.Data/Sql/README.md): frozen scripts never change once merged, because applied migrations
/// read them at HEAD; procedures and triggers live in repeatable scripts, re-applied on every deploy, written as CREATE OR ALTER.
/// </summary>
public partial class ScriptRuleTests
{
    private static string ManifestPath => Path.Combine(AppContext.BaseDirectory, "frozen-hashes.json");

    /// <summary>SHA-256 of the script text with a BOM and carriage returns removed, so checkout line endings don't matter.</summary>
    public static string Hash(string text)
    {
        var normalised = text.TrimStart('﻿').Replace("\r", "", StringComparison.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalised)));
    }

    [Fact]
    public void Frozen_scripts_match_checked_in_hashes()
    {
        var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ManifestPath))!;
        var actual = SqlScripts.FrozenNames.ToDictionary(n => n, n => Hash(SqlScripts.Get(n)));

        var problems = new List<string>();
        foreach (var (name, hash) in actual)
        {
            if (!expected.TryGetValue(name, out var want))
                problems.Add($"{name}: new frozen script with no entry in Sql/frozen-hashes.json; add \"{name}\": \"{hash}\".");
            else if (want != hash)
                problems.Add($"{name}: content changed (hash {hash}, expected {want}). Frozen scripts never change after merge: " +
                             "applied migrations read them at HEAD, so an edit would silently diverge fresh and existing databases. " +
                             "Ship a new migration (and, if needed, a new frozen script) instead.");
        }

        foreach (var name in expected.Keys.Except(actual.Keys))
            problems.Add($"{name}: listed in Sql/frozen-hashes.json but no longer embedded. Frozen scripts are never deleted or renamed; ship a new migration instead.");

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Repeatable_scripts_contain_only_create_or_alter_routines_grants_and_trigger_order()
    {
        Assert.NotEmpty(SqlScripts.RepeatableNames);
        var problems = new List<string>();
        foreach (var name in SqlScripts.RepeatableNames)
        foreach (var batch in SqlScripts.GetBatches(name))
        {
            var code = StripComments(batch).Trim();
            if (!RepeatableBatch().IsMatch(code))
                problems.Add($"{name}: batch is not CREATE OR ALTER PROCEDURE/TRIGGER/FUNCTION/VIEW, a GRANT or sp_settriggerorder: {code[..Math.Min(80, code.Length)]}");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Frozen_scripts_define_no_procedures_or_triggers()
    {
        Assert.NotEmpty(SqlScripts.FrozenNames);
        var offenders = SqlScripts.FrozenNames
            .Where(n => RoutineDefinition().IsMatch(StripComments(SqlScripts.Get(n))))
            .ToList();
        Assert.True(offenders.Count == 0, "Procedures and triggers belong in Sql/Repeatable/: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Repeatables_are_enumerated_in_ordinal_name_order_and_are_disjoint_from_frozen()
    {
        Assert.Equal(SqlScripts.RepeatableNames.Order(StringComparer.Ordinal), SqlScripts.RepeatableNames);
        Assert.Empty(SqlScripts.RepeatableNames.Intersect(SqlScripts.FrozenNames, StringComparer.OrdinalIgnoreCase));
        Assert.Contains("005_usp_apply_grants.sql", SqlScripts.RepeatableNames);
        Assert.Contains("003_rebuild_tenant_policies.sql", SqlScripts.RepeatableNames);
    }

    private static string StripComments(string sql) => LineComment().Replace(BlockComment().Replace(sql, ""), "");

    [GeneratedRegex(@"--[^\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment();

    [GeneratedRegex(@"^(CREATE\s+OR\s+ALTER\s+(PROCEDURE|PROC|TRIGGER|FUNCTION|VIEW)\b|GRANT\s|EXEC\s+sys\.sp_settriggerorder\s)", RegexOptions.IgnoreCase)]
    private static partial Regex RepeatableBatch();

    [GeneratedRegex(@"\b(CREATE|ALTER)\s+(OR\s+ALTER\s+)?(PROCEDURE|PROC|TRIGGER)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RoutineDefinition();
}
