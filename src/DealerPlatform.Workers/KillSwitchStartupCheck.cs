using DealerPlatform.Crm.Messaging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Workers;

/// <summary>
/// Final fix wave (F9): at Workers startup, outside the Development and Test environments, the third-party consent kill switch login must be
/// able to end an entitlement (<see cref="ThirdPartyConsentKillSwitchJobHandler.CanEndEntitlementsAsync"/>: it connects and holds the UPDATE of
/// <c>platform.TenantEntitlement.EffectiveTo</c>), or the host refuses to start: a kill switch that can only fail when it trips is found at
/// deploy time, not at the first trip. The message names the setting, never a value. Development and Test skip it.
/// </summary>
public sealed partial class KillSwitchStartupCheck(KillSwitchContexts contexts, IHostEnvironment environment, ILogger<KillSwitchStartupCheck> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment.IsDevelopment() || environment.IsEnvironment("Test"))
            return;
        if (!await ThirdPartyConsentKillSwitchJobHandler.CanEndEntitlementsAsync(contexts, Guid.Empty, cancellationToken))
            throw new InvalidOperationException(
                $"The login of 'ConnectionStrings:{WorkersConnectionStrings.KillSwitchName}' cannot end an entitlement (it cannot connect, or lacks UPDATE of " +
                "platform.TenantEntitlement.EffectiveTo through the dp_killswitch role): the third-party consent kill switch would fail when it trips.");
        LogVerified(logger);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "The third-party consent kill switch login can end entitlements.")]
    private static partial void LogVerified(ILogger logger);
}
