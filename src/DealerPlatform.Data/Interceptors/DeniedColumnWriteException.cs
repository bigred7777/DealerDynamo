namespace DealerPlatform.Data.Interceptors;

/// <summary>EF was asked to change a column that dp_app may not update (security.ColumnDeny). <see cref="Table"/> is schema-qualified.</summary>
public sealed class DeniedColumnWriteException(string table, string column)
    : InvalidOperationException($"{table}.{column} may not be written by the application; it changes only through its privileged procedure or trigger.")
{
    public string Table { get; } = table;
    public string Column { get; } = column;
}
