using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Crm.Reporting;

/// <summary>
/// Write block for <see cref="ReportingDbContext"/> (Task 17 fix round 1): every command the context runs must be a read, or it throws
/// <see cref="InvalidOperationException"/> before it reaches SQL Server. This covers what bypasses SaveChanges: <c>ExecuteUpdate</c>,
/// <c>ExecuteDelete</c>, raw SQL.
/// <para>
/// A read is a batch whose every statement is a <c>SELECT</c>, or a <c>WITH … SELECT</c>, and holds none of the keywords that write or
/// change the session (<see cref="Forbidden"/>; <c>INTO</c> catches <c>SELECT … INTO</c>). The tenant's
/// <c>EXEC sp_set_session_context</c> is also allowed. <see cref="Data.Tenancy.TenantSessionInterceptor"/> runs it straight on the
/// connection, outside EF's command pipeline, so in practice it never arrives here; the exception is only a safeguard. Comments, string
/// literals and quoted or bracketed identifiers are blanked before the keywords are checked. So a column named <c>[Delete]</c>, or a
/// value such as <c>N'DROP'</c>, is not a write, and a write hidden after a comment is still caught. T-SQL does not need <c>;</c>
/// between statements, so the keyword check runs over the whole batch, not only the first word. Stateless.
/// </para>
/// </summary>
internal sealed partial class ReadOnlyCommandInterceptor : DbCommandInterceptor
{
    public static readonly ReadOnlyCommandInterceptor Instance = new();

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Check(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Check(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Check(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    // The message never carries the command text (it could hold customer data).
    private static void Check(DbCommand command)
    {
        if (!IsRead(command.CommandText))
            throw new InvalidOperationException("ReportingDbContext is read-only: only SELECT queries may run on it.");
    }

    /// <summary>Whether <paramref name="sql"/> is a read, as described on the class.</summary>
    internal static bool IsRead(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return false;
        var statements = Blank(sql).Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        if (statements.Count == 0)
            return false;
        foreach (var statement in statements)
        {
            if (SessionContext().Match(statement) is { Success: true } exec)
            {
                if (!Parameters().IsMatch(exec.Groups["rest"].Value) || ForbiddenInArguments().IsMatch(exec.Groups["rest"].Value))
                    return false;
                continue;
            }

            if (!ReadStart().IsMatch(statement) || Forbidden().IsMatch(statement))
                return false;
        }

        return true;
    }

    /// <summary>Replaces comments and string literals with a space, and quoted or bracketed identifiers with <c>x</c>.</summary>
    private static string Blank(string sql)
    {
        var text = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var ch = sql[i];
            if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                    i++;
                text.Append(' ');
            }
            else if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                // T-SQL block comments nest.
                var depth = 0;
                do
                {
                    if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*') { depth++; i += 2; }
                    else if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/') { depth--; i += 2; }
                    else i++;
                }
                while (depth > 0 && i < sql.Length);
                text.Append(' ');
            }
            else if (ch is '\'' or '"' or '[')
            {
                var close = ch == '[' ? ']' : ch;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == close)
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == close) { i += 2; continue; } // doubled = escaped
                        i++;
                        break;
                    }

                    i++;
                }

                text.Append(ch == '\'' ? " " : " x ");
            }
            else
            {
                text.Append(ch);
                i++;
            }
        }

        return text.ToString();
    }

    [GeneratedRegex(@"^(SELECT|WITH)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReadStart();

    [GeneratedRegex(@"^EXEC(?:UTE)?\s+(?:sys\s*\.\s*)?sp_set_session_context\b(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex SessionContext();

    // After blanking, the session-context call's arguments are only @names, = signs, commas, N prefixes and numbers.
    [GeneratedRegex(@"^[\s@\w=,.]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Parameters();

    [GeneratedRegex(
        @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|DENY|INTO|SET|DECLARE|BULK|OPENROWSET|"
        + @"OPENQUERY|OPENDATASOURCE|WAITFOR|BACKUP|RESTORE|DBCC|KILL|SHUTDOWN|RECONFIGURE|USE|SELECT)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenInArguments();

    [GeneratedRegex(
        @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|DENY|INTO|SET|DECLARE|BULK|OPENROWSET|"
        + @"OPENQUERY|OPENDATASOURCE|WAITFOR|BACKUP|RESTORE|DBCC|KILL|SHUTDOWN|RECONFIGURE|USE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Forbidden();
}
