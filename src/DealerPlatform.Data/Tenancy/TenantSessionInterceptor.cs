using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Data.Tenancy;

/// <summary>
/// Sets read-only SESSION_CONTEXT keys TenantId/UserId every time a connection is opened. This fires on each
/// logical open, including when the physical connection comes from the pool: SqlClient runs sp_reset_connection
/// on pool reuse, which clears session context, so a pooled connection never carries the previous tenant.
/// </summary>
public sealed class TenantSessionInterceptor(ITenantContext tenant) : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var cmd = BuildCommand(connection);
        cmd?.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var cmd = BuildCommand(connection);
        if (cmd is not null)
            await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private DbCommand? BuildCommand(DbConnection connection)
    {
        var cmd = connection.CreateCommand();
        var text = new System.Text.StringBuilder();
        Add(cmd, text, "TenantId", "@t", tenant.TenantId);
        Add(cmd, text, "UserId", "@u", tenant.UserId);
        if (text.Length == 0)
        {
            cmd.Dispose();
            return null;
        }

        cmd.CommandText = text.ToString();
        return cmd;
    }

    private static void Add(DbCommand cmd, System.Text.StringBuilder text, string key, string parameter, Guid? value)
    {
        if (value is null)
            return;
        var p = cmd.CreateParameter();
        p.ParameterName = parameter;
        p.Value = value.Value;
        cmd.Parameters.Add(p);
        text.Append($"EXEC sp_set_session_context @key=N'{key}', @value={parameter}, @read_only=1;");
    }
}
