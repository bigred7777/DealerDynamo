using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// Plan 4 Task 6 fix round 1 (M8): when the kill switch (<see cref="MessagingProviderOptions.ForceLogging"/>) is on outside Development, logs
/// one Warning at startup: every send then goes to the Logging stub and reaches no customer. Does nothing else.
/// </summary>
public sealed partial class MessagingProviderStartupWarning(MessagingProviderOptions options, ILogger<MessagingProviderStartupWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.ForceLogging && !options.Development)
            LogForceLogging(logger, MessagingProviderOptions.ForceLoggingKey);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Setting '{Setting}' is on outside Development: every text and email goes to the Logging provider and reaches no customer.")]
    private static partial void LogForceLogging(ILogger logger, string setting);
}
