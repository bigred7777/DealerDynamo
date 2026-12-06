using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Data.Common;

/// <summary>
/// EF Core logs a failed save, a failed command and a failed query at Error with the exception attached. SQL Server's message can
/// carry row values (a unique violation, 2601/2627, ends with "The duplicate key value is (…, bob@x.com)"; a conversion error quotes
/// the value), and logs must never carry PII. Every context applies this in <c>OnConfiguring</c>, so it holds whoever built the
/// options (DI, tests, the migrator) and does not depend on logging configuration. The exception still propagates: callers log
/// type chains only.
/// </summary>
public static class EfFailureLogging
{
    public static DbContextOptionsBuilder SuppressFailureEvents(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        return optionsBuilder.ConfigureWarnings(w => w.Ignore(
            CoreEventId.SaveChangesFailed, CoreEventId.QueryIterationFailed, RelationalEventId.CommandError));
    }
}
