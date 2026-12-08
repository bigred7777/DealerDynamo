using System.Globalization;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>A suppression call SendGrid refused or did not answer (a status or transport failure); carries ids and codes only.</summary>
public sealed class SendGridSuppressionSyncException(Guid connectionId, string code, Exception? inner = null)
    : Exception($"Clearing a SendGrid suppression for connection {connectionId} failed ({code}).", inner)
{
    public Guid ConnectionId { get; } = connectionId;

    public string Code { get; } = code;
}

/// <summary>
/// The SendGrid <see cref="ISuppressionSync"/> (Plan 4 Task 11, spec 7.4). For each Active SendGrid email connection of the tenant (read on a
/// new dp_app context bound to the tenant; distinct subuser and region), <c>DELETE /v3/asm/suppressions/global/{email}</c> (the global
/// unsubscribe; fix round 1, I1) then
/// <c>DELETE /v3/suppression/bounces/{email}</c>, with the platform parent key (<see cref="MessagingProviders.SendGridParentApiKeyKey"/>, Key
/// Vault or environment) <c>on-behalf-of</c> the subuser. It never calls the spam report list. A 2xx or a 404 (not on the list) is done; any
/// other answer or a transport failure throws <see cref="SendGridSuppressionSyncException"/>, so the consumer host retries (the DELETEs are
/// idempotent). A connection whose config does not parse is skipped (logged). Logs ids and statuses only, never the address or the key.
/// </summary>
public sealed partial class SendGridSuppressionSync(
    SendGridClient client, Func<Guid, PlatformDbContext> contexts, IConfiguration configuration, ILogger<SendGridSuppressionSync> logger) : ISuppressionSync
{
    private static readonly SendGridSuppressionList[] Lists = [SendGridSuppressionList.Unsubscribes, SendGridSuppressionList.Bounces];

    public async Task OnOptInAsync(Guid tenantId, string emailAddress, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant is required.", nameof(tenantId));
        ArgumentException.ThrowIfNullOrWhiteSpace(emailAddress);
        if (string.IsNullOrWhiteSpace(configuration[MessagingProviders.SendGridParentApiKeyKey]))
            throw new MessagingProviderConfigurationException(ProviderKind.SendGrid, MessagingProviders.SendGridParentApiKeyKey,
                $"Setting '{MessagingProviders.SendGridParentApiKeyKey}' is required to clear SendGrid suppressions after a re-opt-in.");
        var parentKey = configuration[MessagingProviders.SendGridParentApiKeyKey]!.Trim();

        List<(Guid Id, string ConfigJson)> rows;
        await using (var db = contexts(tenantId))
        {
            rows = (await db.Set<ProviderConnection>().AsNoTracking()
                    .Where(c => c.TenantId == tenantId && c.Provider == ProviderKind.SendGrid && c.Channel == ProviderChannel.Email
                                && c.Status == ProviderConnectionStatus.Active)
                    .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
                    .Select(c => new { c.Id, c.ConfigJson }).ToListAsync(ct))
                .Select(c => (c.Id, c.ConfigJson)).ToList();
        }

        var done = new HashSet<(string, SendGridRegion)>();
        foreach (var (connectionId, json) in rows)
        {
            if (Parse(json) is not { } config)
            {
                LogSkipped(logger, tenantId, connectionId);
                continue;
            }

            if (!done.Add((config.Subuser.ToLowerInvariant(), config.Region)))
                continue;
            foreach (var list in Lists)
                await DeleteAsync(config, parentKey, list, emailAddress, connectionId, ct);
            LogCleared(logger, tenantId, connectionId);
        }
    }

    private async Task DeleteAsync(
        SendGridConnectionConfig config, string parentKey, SendGridSuppressionList list, string email, Guid connectionId, CancellationToken ct)
    {
        int status;
        try
        {
            using var response = await client.DeleteSuppressionAsync(config.Region, parentKey, config.Subuser, list, email, ct);
            status = (int)response.StatusCode;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            LogFailed(logger, connectionId, list, e.GetType().Name);
            throw new SendGridSuppressionSyncException(connectionId, "sendgrid-suppression-" + e.GetType().Name, e);
        }

        if (status is >= 200 and < 300 or 404)
            return;
        var code = "sendgrid-http-" + status.ToString(CultureInfo.InvariantCulture);
        LogFailed(logger, connectionId, list, code);
        throw new SendGridSuppressionSyncException(connectionId, code);
    }

    private static SendGridConnectionConfig? Parse(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return SendGridConnectionConfig.TryParse(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "SendGrid suppressions (unsubscribes, bounces) cleared for a re-opt-in: tenant {TenantId}, connection {ConnectionId}.")]
    private static partial void LogCleared(ILogger logger, Guid tenantId, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid suppression sync: tenant {TenantId} connection {ConnectionId} has no usable config; skipped.")]
    private static partial void LogSkipped(ILogger logger, Guid tenantId, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid suppression sync for connection {ConnectionId} ({List}) failed: {Reason}; the event will be retried.")]
    private static partial void LogFailed(ILogger logger, Guid connectionId, SendGridSuppressionList list, string reason);
}
