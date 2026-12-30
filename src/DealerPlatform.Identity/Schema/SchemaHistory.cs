using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Identity.Schema;

/// <summary>The migrations of one build, or those applied to one database: ids by chain, in order.</summary>
public sealed record SchemaMigrations(IReadOnlyList<string> Platform, IReadOnlyList<string> Accounts)
{
    private static readonly Lazy<SchemaMigrations> Compiled = new(ReadCompiled);

    /// <summary>The migrations compiled into this build (<see cref="PlatformDbContext"/>, <see cref="AccountsDbContext"/>). No connection.</summary>
    public static SchemaMigrations OfThisBuild => Compiled.Value;

    /// <summary>The ids of this set, chain by chain, that <paramref name="other"/> does not have.</summary>
    public SchemaMigrations Except(SchemaMigrations other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new([.. Platform.Except(other.Platform, StringComparer.Ordinal)], [.. Accounts.Except(other.Accounts, StringComparer.Ordinal)]);
    }

    public int Count => Platform.Count + Accounts.Count;

    private static SchemaMigrations ReadCompiled()
    {
        using var platform = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer().Options, new NullTenantContext());
        using var accounts = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer().Options);
        return new([.. platform.Database.GetMigrations()], [.. accounts.Database.GetMigrations()]);
    }
}

/// <summary>
/// What a database answered: its applied migrations, or why they are not known. <see cref="Reason"/> is safe to log: a SQL error number, a
/// time-out or an exception type, never a message (which can name the server or the login).
/// </summary>
public sealed record SchemaHistory(SchemaMigrations? Applied, bool Unreadable, string? Reason)
{
    /// <summary>
    /// Errors of a database that answers, but whose reader is not there for this login: no such procedure (2812), no permission (229), or no
    /// account history table (208: the migrator never reached that chain). They do not pass by waiting, unlike an unreachable database.
    /// </summary>
    private static readonly int[] UnreadableErrors = [208, 229, 2812];

    /// <summary>
    /// Asks <c>platform.usp_ListAppliedMigrations</c> on <paramref name="connectionString"/> (the dp_app login), in at most
    /// <paramref name="timeout"/>. Not EF Core's <c>GetAppliedMigrationsAsync</c>: a login that may not see the history table gets an empty list
    /// from it, as if nothing were applied; and EF Core logs the server's name when a connection fails.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled (the host is stopping).</exception>
    public static async Task<SchemaHistory> ReadAsync(string connectionString, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            // One plain attempt, whose error is the answer: no retry inside the driver (it waits 10 s before one, longer than the time limit, so
            // the reason would only ever read "time-out"), no pool (which replays an earlier failure for some seconds), and the attempt's own
            // limit instead of the connection string's, for a server that takes the connection and hangs.
            var seconds = Math.Max(1, (int)timeout.TotalSeconds);
            await using var connection = new SqlConnection(
                new SqlConnectionStringBuilder(connectionString) { ConnectRetryCount = 0, Pooling = false, ConnectTimeout = seconds }.ConnectionString);
            await connection.OpenAsync(limit.Token);
            await using var command = new SqlCommand("platform.usp_ListAppliedMigrations", connection)
            {
                CommandType = System.Data.CommandType.StoredProcedure,
                CommandTimeout = seconds,
            };
            await using var reader = await command.ExecuteReaderAsync(limit.Token);
            List<string> platform = [], accounts = [];
            while (await reader.ReadAsync(limit.Token))
                (reader.GetString(0) == "Platform" ? platform : accounts).Add(reader.GetString(1));
            return new(new SchemaMigrations(platform, accounts), Unreadable: false, Reason: null);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception) when (limit.IsCancellationRequested)
        {
            return new(null, Unreadable: false, "time-out");
        }
        catch (SqlException e)
        {
            return new(null, UnreadableErrors.Contains(e.Number), Describe(e));
        }
        catch (InvalidOperationException e)
        {
            // The connection pool gave no connection in time, or the connection broke between two calls.
            return new(null, Unreadable: false, Describe(e));
        }
    }

    /// <summary>An exception by its SQL error number or its type, never by its message.</summary>
    internal static string Describe(Exception e) => e is SqlException sql
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SQL error {sql.Number}")
        : e.GetType().Name;
}
