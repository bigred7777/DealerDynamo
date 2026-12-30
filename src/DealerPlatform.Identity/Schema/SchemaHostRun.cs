using DealerPlatform.Security.People;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Identity.Schema;

public static class SchemaHostRun
{
    /// <summary>
    /// Runs <paramref name="host"/> to its end and returns the process's exit code: 1 when the schema or people check refused the database, at
    /// the start or later (what is wrong is in the log already, so nothing is thrown); 0 after a normal stop, also one asked for while the start
    /// still waited for the database. Every other failure is thrown as before. The host must have <c>AddSchemaStartupCheck</c>.
    /// </summary>
    public static async Task<int> RunWithSchemaCheckAsync(this IHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        // Read before the run: the host is disposed when it ends.
        var gate = host.Services.GetRequiredService<SchemaGate>();
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        try
        {
            await host.RunAsync();
        }
        catch (InvalidOperationException) when (gate.State == SchemaState.Refused)
        {
            // SchemaStartupCheck or PeopleSchemaStartupCheck refused.
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Told to stop before the start had finished.
        }

        return gate.State == SchemaState.Refused ? 1 : 0;
    }
}
