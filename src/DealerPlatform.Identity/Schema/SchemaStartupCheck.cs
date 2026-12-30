using System.Data.Common;
using System.Diagnostics;
using DealerPlatform.Data;
using DealerPlatform.Security.People;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Identity.Schema;

/// <summary>How <see cref="SchemaStartupCheck"/> asks and waits. Not configuration: the hosts use the defaults, tests shorter ones.</summary>
public sealed record SchemaCheckOptions(string ConnectionString)
{
    /// <summary>
    /// What to do while the database cannot be reached. True (the Workers): hold the whole start until it answers, so nothing is relayed,
    /// consumed or claimed. False (the API): after <see cref="StartAttempts"/> let the host start, serve nothing, and keep asking.
    /// </summary>
    public bool HoldStart { get; init; }

    public int StartAttempts { get; init; } = 3;

    /// <summary>The longest one attempt may take.</summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Between the first attempts of a host that does not hold its start.</summary>
    public TimeSpan StartPause { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How often a host that waits says so again.</summary>
    public TimeSpan WarningInterval { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>The database is out of date for this build. The message is fixed text; the errors logged before it name the migrations.</summary>
public sealed class SchemaNotCurrentException() : InvalidOperationException(
    "The database's schema does not match this build: see the error logged before this one. Run the migrator before starting this build.")
{
    /// <summary>The message without a stack trace: the host logs this exception, and where it was thrown helps nobody.</summary>
    public override string ToString() => $"{nameof(SchemaNotCurrentException)}: {Message}";
}

/// <summary>
/// The API and the Workers run only against a database that has every migration of their build, of both chains (<see cref="PlatformDbContext"/>
/// and <see cref="AccountsDbContext"/>). Compared in <see cref="StartingAsync"/>, which the host runs for every service before it starts any,
/// so before the API listens and before the Workers relay, consume or claim anything.
/// <list type="bullet">
/// <item><b>Migrations missing:</b> one Error per chain with their ids, and the process ends with exit code 1 (<see cref="SchemaHostRun"/>).</item>
/// <item><b>Migrations this build does not know</b> (an older build on a newer database): one Warning, and the host starts. Migrations are
/// additive, and rolling the application back must stay possible.</item>
/// <item><b>The database cannot be reached</b> (time-outs and refused logins included): nothing is said about migrations. The process keeps
/// running and asks again until it knows (<see cref="SchemaCheckOptions.HoldStart"/>). Once it knows, an API that waited also applies
/// <see cref="PeopleSchemaStartupCheck"/>'s test before it serves.</item>
/// <item><b>The database answers but the history cannot be read</b> (no reader, or no permission): refused, with a message of its own.</item>
/// </list>
/// Log lines carry migration ids, counts, SQL error numbers and exception types only. Runs in every environment; only the build-time OpenAPI
/// generator, which has no database and serves nothing, is exempt.
/// </summary>
public sealed partial class SchemaStartupCheck(SchemaCheckOptions options, SchemaGate gate, Func<Guid, PlatformDbContext> contexts,
    IHostEnvironment environment, IHostApplicationLifetime lifetime, ILogger<SchemaStartupCheck> logger) : IHostedLifecycleService, IDisposable
{
    /// <summary>The health check's name (the API's <c>/health/ready</c>, the Workers' periodic report).</summary>
    public const string HealthCheckName = "schema";

    /// <summary>The account chain's half of rollout step (d) of people data encryption; the platform half is <see cref="StepDPlatform"/>.</summary>
    private const string StepDAccounts = "_IdentityInvitePlaintextRemoved";

    private const string StepDPlatform = "_PeoplePlaintextRemoved";

    /// <summary>Added when a missing migration waits for rollout step (d): running the migrator again without its switch changes nothing.</summary>
    public const string HeldBackHint =
        " The migrator holds step (d) of people data encryption (PeoplePlaintextRemoved, IdentityInvitePlaintextRemoved) and every later migration "
        + "back until it is run with --remove-plain-people: see docs/operations/people-data-encryption.md, section 5.4.";

    private readonly CancellationTokenSource _stopping = new();
    private Task _asking = Task.CompletedTask;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(System.Reflection.Assembly.GetEntryAssembly()))
            return;
        var reason = options.HoldStart ? await HoldAsync(cancellationToken) : await TryAsync(cancellationToken);
        if (gate.State == SchemaState.Refused)
            throw new SchemaNotCurrentException();
        if (reason is null)
            return;
        LogServingNothing(logger, reason);
        _asking = Task.Run(() => KeepAskingAsync(_stopping.Token), CancellationToken.None);
    }

    /// <summary>A few attempts; null once the answer is known, else why the last one failed.</summary>
    private async Task<string?> TryAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var reason = await CompareAsync(ct);
            if (reason is null || attempt >= options.StartAttempts)
                return reason;
            await Task.Delay(options.StartPause, ct);
        }
    }

    /// <summary>Attempts until the answer is known, with a warning at first and then at every <see cref="SchemaCheckOptions.WarningInterval"/>.</summary>
    private async Task<string?> HoldAsync(CancellationToken ct)
    {
        long? warned = null;
        while (await CompareAsync(ct) is { } reason)
        {
            if (warned is null || Stopwatch.GetElapsedTime(warned.Value) >= options.WarningInterval)
            {
                LogHolding(logger, reason);
                warned = Stopwatch.GetTimestamp();
            }

            await Task.Delay(options.RetryInterval, ct);
        }

        return null;
    }

    private async Task KeepAskingAsync(CancellationToken ct)
    {
        try
        {
            var said = Stopwatch.GetTimestamp(); // the Error of the start
            while (true)
            {
                await Task.Delay(options.RetryInterval, ct);
                if (await CompareAsync(ct, withPeople: true) is not { } reason)
                    break;
                if (Stopwatch.GetElapsedTime(said) < options.WarningInterval)
                    continue;
                LogStillServingNothing(logger, reason);
                said = Stopwatch.GetTimestamp();
            }

            if (gate.State == SchemaState.Refused)
                lifetime.StopApplication();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The host is stopping.
        }
        catch (Exception e)
        {
            // Nothing expected: never leave the host running unverified with nobody asking.
            LogFailed(logger, SchemaHistory.Describe(e));
            gate.State = SchemaState.Refused;
            lifetime.StopApplication();
        }
    }

    /// <summary>One attempt. Null when the answer is known (the gate is Current or Refused), else why the database could not be asked.</summary>
    private async Task<string?> CompareAsync(CancellationToken ct, bool withPeople = false)
    {
        var history = await SchemaHistory.ReadAsync(options.ConnectionString, options.AttemptTimeout, ct);
        if (history.Unreadable)
        {
            LogUnreadable(logger, history.Reason!);
            gate.State = SchemaState.Refused;
            return null;
        }

        if (history.Applied is not { } applied)
            return history.Reason;

        var build = SchemaMigrations.OfThisBuild;
        var missing = build.Except(applied);
        var unknown = applied.Except(build);
        if (missing.Count > 0)
        {
            LogMissingOf("platform", missing.Platform);
            LogMissingOf("account", missing.Accounts);
            gate.State = SchemaState.Refused;
            return null;
        }

        if (withPeople)
        {
            // A host that started before the database answered: PeopleSchemaStartupCheck stepped aside then, so its test runs here.
            try
            {
                if (await PeopleSchemaStartupCheck.ProblemAsync(contexts, environment, ct) is { } problem)
                {
                    LogPeople(logger, problem);
                    gate.State = SchemaState.Refused;
                    return null;
                }
            }
            catch (Exception e) when (e is DbException or InvalidOperationException or TimeoutException)
            {
                return SchemaHistory.Describe(e);
            }
        }

        if (unknown.Count > 0)
            LogNewer(logger, unknown.Count, string.Join(", ", unknown.Platform.Concat(unknown.Accounts)));
        gate.State = SchemaState.Current;
        LogCurrent(logger, build.Count);
        return null;
    }

    private void LogMissingOf(string chain, IReadOnlyList<string> missing)
    {
        if (missing.Count == 0)
            return;
        var held = missing.Any(m => m.EndsWith(StepDPlatform, StringComparison.Ordinal) || m.EndsWith(StepDAccounts, StringComparison.Ordinal));
        LogMissing(logger, missing.Count, chain, string.Join(", ", missing), held ? HeldBackHint : "");
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _asking.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        // A host whose start failed is disposed without being stopped, and one that stopped itself may be told to stop once more after it was
        // disposed: so the source is cancelled, never disposed (it holds no timer and no handle).
        _stopping.Cancel();
    }

    [LoggerMessage(Level = LogLevel.Error, Message =
        "The database is missing {Count} {Chain} migration(s) of this build: {Migrations}. Run the migrator before starting this build.{Hint}")]
    private static partial void LogMissing(ILogger logger, int count, string chain, string migrations, string hint);

    [LoggerMessage(Level = LogLevel.Error, Message =
        "The database answers, but its migration history cannot be read by the application's login ({Reason}): the migrator of this build has not "
        + "completed on it, or a permission was removed. Run the migrator before starting this build.")]
    private static partial void LogUnreadable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Problem}")]
    private static partial void LogPeople(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Error, Message =
        "The database cannot be reached ({Reason}), so its schema is not verified. Until it is, every request but the health checks is answered 503.")]
    private static partial void LogServingNothing(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "The database still cannot be reached ({Reason}), so its schema is not verified. Every request but the health checks is answered 503.")]
    private static partial void LogStillServingNothing(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "The database cannot be reached ({Reason}), so its schema is not verified. Waiting: no message is relayed or consumed and no job runs until it is.")]
    private static partial void LogHolding(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The check of the database's schema failed ({Reason}): stopping.")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "The database has {Count} migration(s) that this build does not know: {Migrations}. It was migrated by a newer build; starting.")]
    private static partial void LogNewer(ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Information, Message = "The database has all {Count} migrations of this build.")]
    private static partial void LogCurrent(ILogger logger, int count);
}
