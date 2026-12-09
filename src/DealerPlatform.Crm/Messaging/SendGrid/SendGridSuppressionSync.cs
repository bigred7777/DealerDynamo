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
/// <see cref="OnBounceClearedAsync"/> (user decision 5) deletes from the bounce list only.
/// <para>
/// Plan 5 Task 9: a dealer-owned connection (<see cref="ConnectionOwnership.Dealer"/>) is the dealer's own SendGrid account: its DELETEs go with
/// the connection's own key (read through <see cref="ConnectionSecretReader"/>, the current version) and no <c>on-behalf-of</c> header; the
/// parent key is never used for it (and is only required when the tenant has a platform-owned connection). A dealer connection with no stored
/// key is skipped (logged), as an unusable config is.
/// </para>
/// <para>
/// Fix round 1: no published API-key scope covers deleting a global unsubscribe, so a dealer's key may be refused there (403). That is
/// <see cref="SuppressionForbidden"/>: the bounce DELETE still runs, then <see cref="SendGridSuppressionSyncException"/> is thrown with that
/// code, so the event is neither reported done nor retried for ever: like any provider refusal it gets the consumer host's bounded retries and
/// is then parked for an operator (ids and the code logged only).
/// </para>
/// </summary>
public sealed partial class SendGridSuppressionSync(
    SendGridClient client, Func<Guid, PlatformDbContext> contexts, IConfiguration configuration, ILogger<SendGridSuppressionSync> logger,
    ConnectionSecretReader? secrets = null) : ISuppressionSync
{
    private static readonly SendGridSuppressionList[] Lists = [SendGridSuppressionList.Unsubscribes, SendGridSuppressionList.Bounces];

    /// <summary>Fix round 1: a dealer's own key may not delete a global unsubscribe (SendGrid answered 403).</summary>
    public const string SuppressionForbidden = "sendgrid-suppression-forbidden";

    public async Task OnOptInAsync(Guid tenantId, string emailAddress, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant is required.", nameof(tenantId));
        ArgumentException.ThrowIfNullOrWhiteSpace(emailAddress);
        var accounts = await AccountsAsync(tenantId, ct);
        var parentKey = accounts.Any(a => a.Ownership == ConnectionOwnership.Platform)
            ? ParentKey("to clear SendGrid suppressions after a re-opt-in")
            : null;
        // Review fix round 1: a forbidden global delete on one account blocks neither that account's bounce list nor the tenant's other
        // accounts; it is thrown once, after all of them, so the event is never reported done.
        SendGridSuppressionSyncException? forbidden = null;
        foreach (var account in accounts)
        {
            if (await CredentialsAsync(tenantId, account, parentKey, ct) is not { } credentials)
                continue;
            var cleared = true;
            foreach (var list in Lists)
            {
                try
                {
                    await DeleteAsync(account.Config, credentials.Key, credentials.OnBehalfOf, list, emailAddress, account.ConnectionId, ct);
                }
                catch (SendGridSuppressionSyncException e) when (e.Code == SuppressionForbidden)
                {
                    LogForbidden(logger, tenantId, account.ConnectionId, SuppressionForbidden);
                    forbidden ??= e;
                    cleared = false;
                }
            }
            if (cleared)
                LogCleared(logger, tenantId, account.ConnectionId);
        }
        if (forbidden is not null)
            throw forbidden;
    }

    /// <summary>
    /// User decision 5 (review fix round 1, I2): <c>DELETE /v3/suppression/bounces/{email}</c> only, on-behalf-of each distinct subuser of the
    /// tenant's active SendGrid email connections. Never the global unsubscribe (a customer's own unsubscribe stays) nor spam reports. A tenant
    /// without such a connection (the Logging provider) is skipped quietly, before the parent key is even required.
    /// </summary>
    public async Task OnBounceClearedAsync(Guid tenantId, string emailAddress, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant is required.", nameof(tenantId));
        ArgumentException.ThrowIfNullOrWhiteSpace(emailAddress);
        var accounts = await AccountsAsync(tenantId, ct);
        if (accounts.Count == 0)
        {
            LogNoConnection(logger, tenantId);
            return;
        }

        var parentKey = accounts.Any(a => a.Ownership == ConnectionOwnership.Platform) ? ParentKey("to clear a SendGrid bounce suppression") : null;
        foreach (var account in accounts)
        {
            if (await CredentialsAsync(tenantId, account, parentKey, ct) is not { } credentials)
                continue;
            await DeleteAsync(account.Config, credentials.Key, credentials.OnBehalfOf, SendGridSuppressionList.Bounces, emailAddress, account.ConnectionId, ct);
            LogBounceCleared(logger, tenantId, account.ConnectionId);
        }
    }

    /// <summary>One account to clear: a connection, its parsed config, whose account it is and its secret version.</summary>
    private sealed record Account(Guid ConnectionId, SendGridConnectionConfig Config, ConnectionOwnership Ownership, int SecretVersion);

    /// <summary>
    /// The key and <c>on-behalf-of</c> to call <paramref name="account"/> with: the parent key on-behalf-of the subuser for a platform-owned
    /// connection; the connection's own key and no header for a dealer-owned one (null, logged, when it has no stored key).
    /// </summary>
    private async Task<(string Key, string? OnBehalfOf)?> CredentialsAsync(Guid tenantId, Account account, string? parentKey, CancellationToken ct)
    {
        if (account.Ownership != ConnectionOwnership.Dealer)
            return (parentKey!, account.Config.Subuser!);
        if (account.SecretVersion < 1)
        {
            LogSkipped(logger, tenantId, account.ConnectionId);
            return null;
        }
        if (secrets is null)
            throw new InvalidOperationException("A dealer-owned SendGrid connection needs the connection secret reader.");
        var credentials = await secrets.GetAsync(tenantId, account.ConnectionId, account.SecretVersion, ct);
        if (string.IsNullOrEmpty(credentials.SendGridApiKey))
        {
            LogSkipped(logger, tenantId, account.ConnectionId);
            return null;
        }
        return (credentials.SendGridApiKey, null);
    }

    private string ParentKey(string purpose)
    {
        if (string.IsNullOrWhiteSpace(configuration[MessagingProviders.SendGridParentApiKeyKey]))
            throw new MessagingProviderConfigurationException(ProviderKind.SendGrid, MessagingProviders.SendGridParentApiKeyKey,
                $"Setting '{MessagingProviders.SendGridParentApiKeyKey}' is required {purpose}.");
        return configuration[MessagingProviders.SendGridParentApiKeyKey]!.Trim();
    }

    /// <summary>
    /// The tenant's active SendGrid email connections with a usable config: platform-owned ones one per distinct (subuser, region); dealer-owned
    /// ones (the dealer's own account, no subuser) each by itself.
    /// </summary>
    private async Task<List<Account>> AccountsAsync(Guid tenantId, CancellationToken ct)
    {
        List<(Guid Id, string ConfigJson, ConnectionOwnership Ownership, int SecretVersion)> rows;
        await using (var db = contexts(tenantId))
        {
            rows = (await db.Set<ProviderConnection>().AsNoTracking()
                    .Where(c => c.TenantId == tenantId && c.Provider == ProviderKind.SendGrid && c.Channel == ProviderChannel.Email
                                && c.Status == ProviderConnectionStatus.Active)
                    .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
                    .Select(c => new { c.Id, c.ConfigJson, c.Ownership, c.SecretVersion }).ToListAsync(ct))
                .Select(c => (c.Id, c.ConfigJson, c.Ownership, c.SecretVersion)).ToList();
        }

        var done = new HashSet<(string, SendGridRegion)>();
        var result = new List<Account>();
        foreach (var (connectionId, json, ownership, secretVersion) in rows)
        {
            if (Parse(json, ownership) is not { } config)
            {
                LogSkipped(logger, tenantId, connectionId);
                continue;
            }

            var account = ownership == ConnectionOwnership.Dealer ? "dealer:" + connectionId.ToString("N") : config.Subuser!.ToLowerInvariant();
            if (done.Add((account, config.Region)))
                result.Add(new Account(connectionId, config, ownership, secretVersion));
        }

        return result;
    }

    private async Task DeleteAsync(
        SendGridConnectionConfig config, string apiKey, string? onBehalfOf, SendGridSuppressionList list, string email, Guid connectionId, CancellationToken ct)
    {
        int status;
        try
        {
            using var response = await client.DeleteSuppressionAsync(config.Region, apiKey, onBehalfOf, list, email, ct);
            status = (int)response.StatusCode;
            // Fix round 1: a dealer's own key (no on-behalf-of) refused the global unsubscribe delete: a distinct code.
            if (status == 403 && onBehalfOf is null && list == SendGridSuppressionList.Unsubscribes)
                throw new SendGridSuppressionSyncException(connectionId, SuppressionForbidden);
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

    private static SendGridConnectionConfig? Parse(string? json, ConnectionOwnership ownership)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return SendGridConnectionConfig.TryParse(document.RootElement, ownership);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "SendGrid suppressions (unsubscribes, bounces) cleared for a re-opt-in: tenant {TenantId}, connection {ConnectionId}.")]
    private static partial void LogCleared(ILogger logger, Guid tenantId, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendGrid bounce suppression cleared after a staff clear: tenant {TenantId}, connection {ConnectionId}.")]
    private static partial void LogBounceCleared(ILogger logger, Guid tenantId, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "SendGrid bounce clear: tenant {TenantId} has no active SendGrid email connection; nothing to do.")]
    private static partial void LogNoConnection(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid suppression sync: tenant {TenantId} connection {ConnectionId} has no usable config; skipped.")]
    private static partial void LogSkipped(ILogger logger, Guid tenantId, Guid connectionId);

    /// <summary>
    /// Review fix round 1: the consumer host logs and parks a failed event under the exception's type name only, so the refusal's code is logged
    /// here (ids and the code only).
    /// </summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid suppression sync: tenant {TenantId} connection {ConnectionId} may not delete a global unsubscribe ({Reason}); the other lists and accounts were still cleared, and the event fails (retried within the consumer's limits, then parked).")]
    private static partial void LogForbidden(ILogger logger, Guid tenantId, Guid connectionId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid suppression sync for connection {ConnectionId} ({List}) failed: {Reason}; the event will be retried.")]
    private static partial void LogFailed(ILogger logger, Guid connectionId, SendGridSuppressionList list, string reason);
}
