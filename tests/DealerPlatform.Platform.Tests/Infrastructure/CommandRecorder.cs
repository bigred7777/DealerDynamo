using System.Data.Common;
using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Platform.Tests.Infrastructure;

/// <summary>Records the text of every statement a context runs while started (people data encryption, Task 5: statement counts).</summary>
internal sealed class CommandRecorder : DbCommandInterceptor
{
    private readonly List<string> _commands = [];
    private volatile bool _on;

    public void Start()
    {
        lock (_commands)
            _commands.Clear();
        _on = true;
    }

    /// <summary>Stops and returns the statements recorded since <see cref="Start"/>.</summary>
    public List<string> Stop()
    {
        _on = false;
        lock (_commands)
            return [.. _commands];
    }

    /// <summary>A context of <paramref name="tenantId"/> on the app login with this recorder (no user).</summary>
    public PlatformDbContext Context(SqlServerFixture sql, Guid tenantId) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(sql.AppConnectionString).AddInterceptors(this).Options, new Who(tenantId));

    private void Record(DbCommand command)
    {
        if (_on)
            lock (_commands)
                _commands.Add(command.CommandText);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    private sealed record Who(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
