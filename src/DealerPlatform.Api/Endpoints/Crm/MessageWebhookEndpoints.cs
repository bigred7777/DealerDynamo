using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Webhooks;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data.Crm;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using InboundAddressKind = DealerPlatform.Data.Integration.InboundAddressKind;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Inbound SMS and delivery receipts from the SMS provider (Plan 3 Task 12). Both routes are <see cref="TenantResolutionExtensions.PublicIngress"/>
/// (anonymous, no antiforgery, ambient cookies ignored) and signed: <c>X-DP-Signature</c> = hex HMAC-SHA256 of the raw body with
/// <c>Crm:Webhooks:SigningKey</c> (<see cref="WebhookSignature"/>, no prefix). Checks before the body is read: the client IP's failure
/// bucket (R29: <see cref="PerIpFailureLimit"/> failures per minute, peeked; 429) and exactly one well-formed signature header (else 401).
/// Then the body is read bounded to <see cref="MaxBodyBytes"/> (413) and the signature verified (401). Each 401 counts one failure against
/// the client IP; a request that passes the HMAC check never does. The tenant comes only from <c>integration.usp_ResolveInbound('Sms', n)</c>
/// over our own number (<c>to</c> for an inbound message, <c>from</c> for a receipt), normalised to E.164; logs carry ids, statuses and reason
/// codes only, never a number or a body.
/// <list type="bullet">
/// <item><b><c>POST /webhooks/sms/inbound</c></b> <c>{from, to, body, providerMessageId}</c>: unknown <c>to</c> (or an address whose purpose is
/// not <c>crm</c>) → 202, ignored. Otherwise <see cref="InboundMessageService.HandleSmsAsync"/> as that tenant → 202. A body that is not
/// that JSON shape → 202, counted (no tenant to store it under). A deterministic failure (an unusable sender, a handler bug) → stored in
/// <c>crm.InboundFailure</c>, counted, 202; a transient one (SQL transient errors, timeouts) → 503 with <c>Retry-After</c>.</item>
/// <item><b><c>POST /webhooks/sms/status</c></b> <c>{providerMessageId, status, from}</c> (R5: <c>from</c> is our sending number):
/// <c>delivered</c> → <c>Delivered</c>, <c>failed</c>/<c>undelivered</c> → <c>Failed</c>
/// (<see cref="InboundMessageService.UpdateDeliveryStatusAsync"/>); 204 in every handled case, including an unknown tenant or message id and
/// an ignored status. Malformed → 204, counted. Transient failure → 503.</item>
/// </list>
/// </summary>
public static partial class MessageWebhookEndpoints
{
    /// <summary>Largest webhook body accepted (an SMS is at most a few KiB of JSON).</summary>
    public const int MaxBodyBytes = 64 * 1024;

    /// <summary>Failed (unauthenticated) requests per client IP per minute (R29).</summary>
    public const int PerIpFailureLimit = 120;

    public const string InboundPath = "/webhooks/sms/inbound";
    public const string StatusPath = "/webhooks/sms/status";

    public static IEndpointRouteBuilder MapMessageWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(InboundPath, PostInboundAsync).PublicIngress();
        app.MapPost(StatusPath, PostStatusAsync).PublicIngress();
        return app;
    }

    /// <summary>The API side of Task 12: replaces the Task 8 placeholder <see cref="IInboundEmailHandler"/> with <see cref="CrmInboundEmailHandler"/>.</summary>
    public static IServiceCollection AddInboundMessaging(this IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Scoped<IInboundEmailHandler, CrmInboundEmailHandler>());
        return services;
    }

    private sealed record InboundBody(string? From, string? To, string? Body, string? ProviderMessageId);

    private sealed record StatusBody(string? ProviderMessageId, string? Status, string? From);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static async Task<IResult> PostInboundAsync(
        HttpContext context, InboundRouting routing, InboundMessageService inbound, IRateLimiter limiter, RedisKeys keys,
        IOptions<WebhookOptions> webhooks, RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(MessageWebhookEndpoints).FullName!);
        var ct = context.RequestAborted;
        var (body, refused) = await ReadSignedAsync(context, limiter, keys, webhooks, "inbound", logger);
        if (body is null)
            return refused!;

        var parsed = Parse<InboundBody>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.To) || string.IsNullOrWhiteSpace(parsed.ProviderMessageId))
        {
            InboundFailures.Count(InboundFailures.SmsChannel, InboundFailures.Malformed);
            LogMalformed(logger, "inbound");
            return TypedResults.Accepted((string?)null);
        }

        try
        {
            var route = await ResolveCrmSmsAsync(routing, request, parsed.To, ct);
            if (route is null)
            {
                LogUnrouted(logger, "inbound");
                return TypedResults.Accepted((string?)null);
            }

            using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId });
            try
            {
                await using var db = routing.ForTenant(route.TenantId, request);
                // Not the request's token: once the provider's message is here, handling it is not abandoned half-way.
                await inbound.HandleSmsAsync(db, route.RooftopId, new InboundSms(parsed.From, parsed.To, parsed.Body, parsed.ProviderMessageId), CancellationToken.None);
            }
            catch (InboundMessageRejectedException rejected)
            {
                return await InboundFailures.StoreAsync(routing, request, logger, route.TenantId, ContactChannel.Sms, rejected.Reason, body);
            }
            catch (Exception ex) when (!InboundFailures.IsTransient(ex))
            {
                LogHandlerFailed(logger, "inbound", ex.GetType().Name);
                return await InboundFailures.StoreAsync(routing, request, logger, route.TenantId, ContactChannel.Sms, InboundFailures.HandlerError, body);
            }

            return TypedResults.Accepted((string?)null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogUnavailable(logger, "inbound", ex.GetType().Name);
            return IntakeEndpoints.Unavailable(context, "The message could not be accepted right now. Retry later.");
        }
    }

    private static async Task<IResult> PostStatusAsync(
        HttpContext context, InboundRouting routing, IRateLimiter limiter, RedisKeys keys, IOptions<WebhookOptions> webhooks,
        RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(MessageWebhookEndpoints).FullName!);
        var ct = context.RequestAborted;
        var (body, refused) = await ReadSignedAsync(context, limiter, keys, webhooks, "status", logger);
        if (body is null)
            return refused!;

        var parsed = Parse<StatusBody>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.From) || string.IsNullOrWhiteSpace(parsed.ProviderMessageId))
        {
            InboundFailures.Count(InboundFailures.SmsStatusChannel, InboundFailures.Malformed);
            LogMalformed(logger, "status");
            return TypedResults.NoContent();
        }

        try
        {
            var route = await ResolveCrmSmsAsync(routing, request, parsed.From, ct);
            if (route is null)
            {
                LogUnrouted(logger, "status");
                return TypedResults.NoContent();
            }

            await using var db = routing.ForTenant(route.TenantId, request);
            DeliveryUpdate update;
            try
            {
                update = await InboundMessageService.UpdateDeliveryStatusAsync(db, parsed.ProviderMessageId, parsed.Status, CancellationToken.None);
            }
            catch (Exception ex) when (!InboundFailures.IsTransient(ex))
            {
                LogHandlerFailed(logger, "status", ex.GetType().Name);
                InboundFailures.Count(InboundFailures.SmsStatusChannel, InboundFailures.HandlerError);
                return TypedResults.NoContent();
            }

            LogStatus(logger, route.TenantId, update.ToString());
            return TypedResults.NoContent();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogUnavailable(logger, "status", ex.GetType().Name);
            return IntakeEndpoints.Unavailable(context, "The receipt could not be accepted right now. Retry later.");
        }
    }

    /// <summary>
    /// The R29 checks and the signed body: null with the answer to give (429, 401, 413, 400) when the request is refused. A 401 counts
    /// against the client IP's failure bucket.
    /// </summary>
    private static async Task<(byte[]? Body, IResult? Refused)> ReadSignedAsync(
        HttpContext context, IRateLimiter limiter, RedisKeys keys, IOptions<WebhookOptions> webhooks, string route, ILogger logger)
    {
        var ipKey = keys.Global($"rl:intake:sms:ip:{IntakeEndpoints.ClientIpKey(context.Connection.RemoteIpAddress)}");
        var byIp = await limiter.PeekAsync(ipKey, PerIpFailureLimit, context.RequestAborted);
        if (!byIp.Allowed)
            return (null, IntakeEndpoints.RateLimited(context, byIp.RetryAfter));
        var signatures = context.Request.Headers[WebhookSignature.HeaderName];
        if (signatures.Count != 1 || !WebhookSignature.IsWellFormed(signatures[0]))
            return (null, await IntakeEndpoints.FailedAsync(limiter, ipKey, IntakeEndpoints.InvalidSignature(), PerIpFailureLimit));

        var (body, failure) = await IntakeEndpoints.ReadBoundedAsync(context, MaxBodyBytes);
        if (body is null)
            return (null, IntakeEndpoints.BodyFailure(failure, MaxBodyBytes));
        var key = webhooks.Value.SigningKey;
        if (!WebhookSignature.IsUsableKey(key))
            LogNoSigningKey(logger, route);
        if (!WebhookSignature.Verify(webhooks.Value, null, body, signatures[0]))
            return (null, await IntakeEndpoints.FailedAsync(limiter, ipKey, IntakeEndpoints.InvalidSignature(), PerIpFailureLimit));
        return (body, null);
    }

    private static T? Parse<T>(byte[] body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The route of one of our numbers whose address purpose is <c>crm</c>, or null.</summary>
    internal static async Task<InboundRoute?> ResolveCrmSmsAsync(InboundRouting routing, RequestTenantContext request, string number, CancellationToken ct)
    {
        if (ContactPoints.NormalizePhone(number) is not { } e164)
            return null;
        var route = await routing.ResolveAsync(InboundAddressKind.Sms, e164, ct);
        if (route is null)
            return null;
        await using var db = routing.ForTenant(route.TenantId, request);
        return InboundPurposes.IsCrm(await InboundRouting.PurposeAsync(db, route.InboundAddressId, ct)) ? route : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMS webhook ({Route}): the body is not the expected JSON; ignored")]
    private static partial void LogMalformed(ILogger logger, string route);

    [LoggerMessage(Level = LogLevel.Information, Message = "SMS webhook ({Route}): our number matched no crm inbound address; ignored")]
    private static partial void LogUnrouted(ILogger logger, string route);

    [LoggerMessage(Level = LogLevel.Error, Message = "SMS webhook ({Route}): the handler failed ({ErrorType}); stored as an inbound failure")]
    private static partial void LogHandlerFailed(ILogger logger, string route, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "SMS webhook ({Route}) failed transiently ({ErrorType}); answered 503")]
    private static partial void LogUnavailable(ILogger logger, string route, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "SMS delivery receipt for tenant {TenantId}: {Update}")]
    private static partial void LogStatus(ILogger logger, Guid tenantId, string update);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Crm:Webhooks:SigningKey is not configured (or too short); signed SMS webhooks ({Route}) are refused")]
    private static partial void LogNoSigningKey(ILogger logger, string route);
}

/// <summary>
/// The API's <see cref="IInboundEmailHandler"/> (Task 12, replacing Task 8's placeholder): opens the routed tenant's context
/// (<see cref="InboundRouting.ForTenant"/>, carrying the request's correlation id and client IP) and hands the reply to
/// <see cref="InboundMessageService.HandleEmailAsync"/>. Exceptions propagate to the email route, which stores deterministic failures
/// (<see cref="InboundFailures"/>) and answers 503 only for transient ones. Scoped.
/// </summary>
public sealed class CrmInboundEmailHandler(InboundRouting routing, RequestTenantContext request, InboundMessageService inbound) : IInboundEmailHandler
{
    public async Task HandleAsync(InboundEmail email, InboundRouteResult route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(route);
        await using var db = routing.ForTenant(route.TenantId, request);
        // Not the request's token: once the relay's message is here, handling it is not abandoned half-way.
        await inbound.HandleEmailAsync(db, route.RooftopId, route.Address, email, CancellationToken.None);
    }
}

/// <summary>
/// The crm inbound failure store (Task 12, R35): a signed, routed inbound SMS or crm email that failed for a deterministic reason is kept
/// in <c>crm.InboundFailure</c> (raw payload as lossless text, capped at 1 MiB with a marker) and counted in
/// <c>dp.crm.inbound_failed{channel, reason}</c>, and the sender gets 202, so it never retries forever. If storing fails too (database
/// down), the exception propagates and the route answers 503: then the sender's retry is what we want.
/// </summary>
public static partial class InboundFailures
{
    public const string SmsChannel = "sms";
    public const string SmsStatusChannel = "sms-status";
    public const string EmailChannel = "email";

    /// <summary>The handler threw something that is neither a rejection nor transient (a bug, bad data).</summary>
    public const string HandlerError = "handler-error";

    /// <summary>A signed body that is not the expected JSON (no tenant to store it under: counted only).</summary>
    public const string Malformed = "malformed";

    private static readonly Meter InboundMeter = new(IntakeEndpoints.MeterName);
    private static readonly Counter<long> Failed = InboundMeter.CreateCounter<long>(
        "dp.crm.inbound_failed", unit: "{message}",
        description: "Signed inbound SMS/crm email (and SMS receipts) that could not be handled for a deterministic reason; answered 2xx, never retried.");

    public static void Count(string channel, string reason) =>
        Failed.Add(1, new KeyValuePair<string, object?>("channel", channel), new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Stores the failure as <paramref name="tenantId"/>, counts it and answers 202.</summary>
    public static async Task<IResult> StoreAsync(
        InboundRouting routing, RequestTenantContext request, ILogger logger, Guid tenantId, ContactChannel channel, string reason, byte[] raw)
    {
        await using (var db = routing.ForTenant(tenantId, request))
        {
            var failure = new InboundFailure
            {
                TenantId = tenantId, Channel = channel, Reason = reason.Length > 100 ? reason[..100] : reason,
                Raw = InboundFailure.Cap(LeadIntake.EncodePayload(raw)), ReceivedAt = DateTime.UtcNow,
            };
            db.Add(failure);
            await db.SaveChangesAsync(CancellationToken.None);
            LogStored(logger, failure.Id, channel, failure.Reason);
        }

        Count(channel == ContactChannel.Email ? EmailChannel : SmsChannel, reason);
        return TypedResults.Accepted((string?)null);
    }

    /// <summary>
    /// Whether retrying later could succeed: a timeout, a SQL Server deadlock/lock timeout/connection/throttling error (or any
    /// <see cref="DbException"/> that says it is transient), or a Redis failure (settings cache), anywhere in the exception chain.
    /// </summary>
    public static bool IsTransient(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case TimeoutException:
                case StackExchange.Redis.RedisException:
                    return true;
                case SqlException sql when sql.Number is -2 or 2 or 53 or 64 or 233 or 1205 or 1222 or 4060 or 10053 or 10054 or 10060 or 10928
                    or 10929 or 18456 or 40143 or 40197 or 40501 or 40613 or 49918 or 49919 or 49920 or 50120 || sql.Class >= 20:
                    return true;
                case DbException { IsTransient: true }:
                    return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Inbound {Channel} message stored as inbound failure {FailureId} ({Reason}); answered 202")]
    private static partial void LogStored(ILogger logger, Guid failureId, ContactChannel channel, string reason);
}
