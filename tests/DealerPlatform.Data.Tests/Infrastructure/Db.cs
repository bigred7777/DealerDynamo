using Microsoft.Data.SqlClient;

namespace DealerPlatform.Data.Tests.Infrastructure;

/// <summary>Raw ADO.NET helpers for tests that need exact SQL (catalog queries, other logins, statements EF can't express).</summary>
public static class Db
{
    /// <summary>Opens a connection; when <paramref name="tenantId"/> is set it is written to SESSION_CONTEXT read-only, as the interceptor does.</summary>
    public static async Task<SqlConnection> OpenAsync(string connectionString, Guid? tenantId = null)
    {
        var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        if (tenantId is not null)
        {
            await using var cmd = new SqlCommand("EXEC sp_set_session_context @key=N'TenantId', @value=@t, @read_only=1;", conn);
            cmd.Parameters.AddWithValue("@t", tenantId.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        return conn;
    }

    public static async Task<int> ExecAsync(SqlConnection conn, string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Command(conn, sql, args);
        return await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<int> ExecAsync(string connectionString, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = await OpenAsync(connectionString);
        return await ExecAsync(conn, sql, args);
    }

    public static async Task<object?> ScalarAsync(SqlConnection conn, string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Command(conn, sql, args);
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public static async Task<object?> ScalarAsync(string connectionString, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = await OpenAsync(connectionString);
        return await ScalarAsync(conn, sql, args);
    }

    public static async Task<List<object?[]>> QueryAsync(SqlConnection conn, string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Command(conn, sql, args);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }

        return rows;
    }

    public static async Task<List<object?[]>> QueryAsync(string connectionString, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = await OpenAsync(connectionString);
        return await QueryAsync(conn, sql, args);
    }

    private static SqlCommand Command(SqlConnection conn, string sql, (string Name, object Value)[] args)
    {
        var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    /// <summary>Error 229/230: permission denied on object/column.</summary>
    public static bool IsPermissionDenied(SqlException e) => e.Number is 229 or 230;

    /// <summary>Error 33504: an RLS block predicate rejected the write.</summary>
    public static bool IsBlockPredicate(SqlException e) => e.Number == 33504;
}
