using System.Text;
using DealerPlatform.Api.Auth;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Provider webhooks (Plan 4 Task 9, spec 7.4): Twilio's status callbacks and inbound texts for one connection, addressed by its route key.
/// Both routes are <see cref="TenantResolutionExtensions.PublicIngress"/> (anonymous, no antiforgery, ambient cookies ignored) and accept only
/// <c>application/x-www-form-urlencoded</c> posts. In order:
/// <list type="number">
/// <item>The route key → tenant and connection (<c>integration.usp_ResolveProviderWebhook</c>, pre-tenant; a retired key resolves for
/// <c>Webhooks:RetiredRouteKeyGrace</c>, default 7 days). Malformed, unknown, long-retired or not Twilio → 404, counted in the client IP's
/// failure-only bucket shared with the signed SMS webhooks (<see cref="MessageWebhookEndpoints.PerIpFailureLimit"/> per minute; 429 once
/// exhausted, only on this path).</item>
/// <item>Exactly one <c>X-Twilio-Signature</c> header and a form body (at most <see cref="MaxBodyBytes"/>, no repeated field) — else 404.</item>
/// <item>The signature, checked against the connection's current auth token and every version retired less than 24 h ago
/// (<see cref="ConnectionSecretReader.GetVerificationSetAsync"/>), over <c>{Webhooks:PublicBaseUrl}</c> + the route's path + the request's
/// query: the URL Twilio was given, never one rebuilt from forwarded headers. No match → 404.</item>
/// </list>
/// Every 404 says nothing more. Fix round 1 (I2): failures on a key that resolves count against that route key's bucket, never the client
/// IP's, and no rate limit ever refuses a request whose key resolves and whose signature verifies. Then, as the route's tenant:
/// <list type="bullet">
/// <item><b><c>POST /webhooks/twilio/{routeKey}/status</c></b>: <see cref="TwilioCallbackTranslator.Status"/> (our id from <c>m</c>) →
/// <see cref="DeliveryCallbackService.ApplyAsync"/>. 200 with no body (also for an ignored status or an unknown message).</item>
/// <item><b><c>POST /webhooks/twilio/{routeKey}/sms</c></b>: <see cref="TwilioCallbackTranslator.Inbound"/>; the rooftop comes from the
/// <c>To</c> number through <c>integration.InboundAddress</c> (unchanged routing, R5), which must be a crm address of the route's tenant
/// (otherwise stored as an inbound failure, <see cref="UnroutedReason"/>); then <see cref="InboundMessageService.HandleSmsAsync(DealerPlatform.Data.PlatformDbContext, Guid, InboundSmsReceived, CancellationToken)"/>.
/// 200 with empty TwiML (<see cref="EmptyTwiml"/>): the CRM sends its own replies.</item>
/// </list>
/// A deterministic handler failure is stored or counted (<see cref="InboundFailures"/>) and still answered 200; a transient one (database,
/// Redis) is 503 so Twilio may retry. Logs ids, statuses and reason codes only: never a number, a body, the route key or a signature.
/// </summary>
public static partial class ProviderWebhookEndpoints
{
    public const int MaxBodyBytes = 64 * 1024;

    /// <summary>Failed (unverified) requests per route key per minute (fix round 1, I2): counted, never blocks a verified request.</summary>
    public const int PerRouteKeyFailureLimit = 120;

    /// <summary>The <c>crm.InboundFailure</c> reason of a verified inbound text whose <c>To</c> matches no crm address of the tenant.</summary>
    public const string UnroutedReason = "unrouted";

    /// <summary>The failure bucket of one route key (keyed by the key's SHA-256, never the key).</summary>
    public static string RouteKeyFailureBucket(RedisKeys keys, string routeKey) =>
        keys.Global("rl:webhook:route:" + Convert.ToHexStringLower(ProviderWebhookRouteService.Hash(routeKey)));

    public const string TwilioStatusPattern = "/webhooks/twilio/{routeKey}/status";
    public const string TwilioInboundPattern = "/webhooks/twilio/{routeKey}/sms";
    public const string SendGridEventsPattern = "/webhooks/sendgrid/{routeKey}/events";

    /// <summary>
    /// Plan 4 Task 11: the largest SendGrid event batch accepted (SendGrid posts events in batches; ruling 5: the raw body is read whole, up
    /// to this, before anything parses it, so the signature is checked over the exact bytes).
    /// </summary>
    public const int MaxSendGridBodyBytes = 1024 * 1024;

    /// <summary>The <c>dp.crm.inbound_failed</c> channel of a SendGrid event that could not be applied.</summary>
    public const string EmailEventsChannel = "email-events";

    /// <summary>The reply to an inbound text: no message from Twilio, the CRM answers itself.</summary>
    public const string EmptyTwiml = "<Response/>";

    public static IEndpointRouteBuilder MapProviderWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(TwilioStatusPattern, PostTwilioStatusAsync).PublicIngress();
        app.MapPost(TwilioInboundPattern, PostTwilioInboundAsync).PublicIngress();
        app.MapPost(SendGridEventsPattern, PostSendGridEventsAsync).PublicIngress();
        return app;
    }

    private sealed record Verified(ProviderWebhookRouteMatch Route, IReadOnlyDictionary<string, string> Form, byte[] Body);

    private static async Task<IResult> PostTwilioStatusAsync(
        string routeKey, HttpContext context, InboundRouting routing, ConnectionSecretReader secrets, DeliveryCallbackService callbacks,
        IRateLimiter limiter, RedisKeys keys, IConfiguration configuration, RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = Logger(loggers);
        var ct = context.RequestAborted;
        try
        {
            var (verified, refused) = await VerifyTwilioAsync(context, routeKey, TwilioSmsProvider.StatusPath(routeKey), routing, secrets, limiter, keys,
                configuration, logger, "status");
            if (verified is null)
                return refused!;

            var query = context.Request.Query["m"];
            var change = TwilioCallbackTranslator.Status(verified.Form, query.Count == 1 ? query[0] : null);
            if (change is null)
            {
                LogIgnored(logger, verified.Route.TenantId, "status");
                return TypedResults.Ok();
            }

            using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = verified.Route.TenantId });
            await using var db = routing.ForTenant(verified.Route.TenantId, request);
            try
            {
                // Not the request's token: once Twilio's callback is here, applying it is not abandoned half-way.
                await callbacks.ApplyAsync(db, change with { ConnectionId = verified.Route.ConnectionId }, CancellationToken.None);
            }
            catch (Exception ex) when (!InboundFailures.IsTransient(ex))
            {
                LogHandlerFailed(logger, "status", ex.GetType().Name);
                InboundFailures.Count(InboundFailures.SmsStatusChannel, InboundFailures.HandlerError);
            }

            return TypedResults.Ok();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogUnavailable(logger, "status", ex.GetType().Name);
            return IntakeEndpoints.Unavailable(context, "The callback could not be accepted right now. Retry later.");
        }
    }

    private static async Task<IResult> PostTwilioInboundAsync(
        string routeKey, HttpContext context, InboundRouting routing, ConnectionSecretReader secrets, InboundMessageService inbound,
        IRateLimiter limiter, RedisKeys keys, IConfiguration configuration, RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = Logger(loggers);
        var ct = context.RequestAborted;
        try
        {
            var (verified, refused) = await VerifyTwilioAsync(context, routeKey, TwilioSmsProvider.InboundPath(routeKey), routing, secrets, limiter, keys,
                configuration, logger, "sms");
            if (verified is null)
                return refused!;

            var received = TwilioCallbackTranslator.Inbound(verified.Form);
            if (received is null || string.IsNullOrWhiteSpace(received.Sms.To))
            {
                InboundFailures.Count(InboundFailures.SmsChannel, InboundFailures.Malformed);
                LogIgnored(logger, verified.Route.TenantId, "sms");
                return Twiml();
            }

            using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = verified.Route.TenantId });
            // R5: the rooftop comes from our number's InboundAddress, and it must be the route's tenant (never another tenant's number).
            var route = await MessageWebhookEndpoints.ResolveCrmSmsAsync(routing, request, received.Sms.To!, ct);
            if (route is null || route.TenantId != verified.Route.TenantId)
            {
                // M5: kept (ids-only log) in the route's tenant, for an operator to look at; Twilio still gets 200.
                LogUnrouted(logger, verified.Route.TenantId);
                await InboundFailures.StoreAsync(routing, request, logger, verified.Route.TenantId, ContactChannel.Sms, UnroutedReason, verified.Body);
                return Twiml();
            }

            try
            {
                await using var db = routing.ForTenant(route.TenantId, request);
                await inbound.HandleSmsAsync(db, route.RooftopId, received, CancellationToken.None);
            }
            catch (InboundMessageRejectedException rejected)
            {
                await InboundFailures.StoreAsync(routing, request, logger, route.TenantId, ContactChannel.Sms, rejected.Reason, verified.Body);
            }
            catch (Exception ex) when (!InboundFailures.IsTransient(ex))
            {
                LogHandlerFailed(logger, "sms", ex.GetType().Name);
                await InboundFailures.StoreAsync(routing, request, logger, route.TenantId, ContactChannel.Sms, InboundFailures.HandlerError, verified.Body);
            }

            return Twiml();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogUnavailable(logger, "sms", ex.GetType().Name);
            return IntakeEndpoints.Unavailable(context, "The message could not be accepted right now. Retry later.");
        }
    }

    /// <summary>
    /// The checks of the type remarks: the verified form, or the answer to give. Fix round 1 (I2): Twilio's egress IPs are shared by every
    /// tenant, so the client IP's bucket applies only to route keys that do not resolve (peeked: 429 when exhausted; each such 404 counted).
    /// A request on a key that resolves is never refused by a rate limit: a bad shape or signature there is a 404 counted against that route
    /// key's own bucket (<see cref="RouteKeyFailureBucket"/>), so one dealer's rotated token cannot block another tenant's callbacks.
    /// </summary>
    private static async Task<(Verified? Request, IResult? Refused)> VerifyTwilioAsync(
        HttpContext context, string routeKey, string path, InboundRouting routing, ConnectionSecretReader secrets, IRateLimiter limiter, RedisKeys keys,
        IConfiguration configuration, ILogger logger, string name)
    {
        var ct = context.RequestAborted;
        var (route, unresolved) = await ResolveRouteAsync(context, routeKey, ProviderKind.Twilio, routing, limiter, keys, configuration, logger, name);
        if (route is null)
            return (null, unresolved);

        var signatures = context.Request.Headers[TwilioSignature.HeaderName];
        if (signatures.Count != 1 || string.IsNullOrWhiteSpace(signatures[0]) || !IsForm(context.Request.ContentType))
            return (null, await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "request-shape"));

        var (body, failure) = await IntakeEndpoints.ReadBoundedAsync(context, MaxBodyBytes);
        if (body is null)
            return (null, IntakeEndpoints.BodyFailure(failure, MaxBodyBytes));
        if (ParseForm(body) is not { } form)
            return (null, await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "form"));

        // M7: the same normalised base the status callback URLs are built from.
        if (MessagingProviders.NormalizePublicBaseUrl(configuration[MessagingProviders.WebhooksPublicBaseUrlKey]) is not { } baseUrl)
        {
            // Our misconfiguration, not the caller's: not counted.
            LogNoPublicBaseUrl(logger, name);
            return (null, TypedResults.NotFound());
        }

        var url = baseUrl + path + context.Request.QueryString.Value;
        IReadOnlyList<ProviderCredentials> tokens;
        try
        {
            tokens = await secrets.GetVerificationSetAsync(route.TenantId, route.ConnectionId, ct);
        }
        catch (SecretAccessDeniedException)
        {
            // M2: an anonymous webhook carrying an impersonation header: the same counted 404, never a 503.
            return (null, await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "impersonation"));
        }

        if (!tokens.Any(t => t.TwilioAuthToken is { Length: > 0 } token && TwilioSignature.IsValid(token, url, form, signatures[0]!)))
            return (null, await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "signature"));
        return (new Verified(route, form, body), null);
    }

    /// <summary>
    /// The route key → tenant and connection of <paramref name="provider"/>, or the answer to give. Malformed, unknown, long-retired or of
    /// another provider: the client IP's failure-only bucket (peeked: 429 when exhausted; each such 404 counted). A key that resolves is never
    /// refused here (I2).
    /// </summary>
    private static async Task<(ProviderWebhookRouteMatch? Route, IResult? Refused)> ResolveRouteAsync(
        HttpContext context, string routeKey, ProviderKind provider, InboundRouting routing, IRateLimiter limiter, RedisKeys keys,
        IConfiguration configuration, ILogger logger, string name)
    {
        var ct = context.RequestAborted;
        var ipKey = keys.Global($"rl:intake:sms:ip:{IntakeEndpoints.ClientIpKey(context.Connection.RemoteIpAddress)}");
        ProviderWebhookRouteMatch? route = null;
        if (ProviderWebhookRouteService.IsWellFormed(routeKey))
        {
            await using var preTenant = routing.PreTenant();
            route = await ProviderWebhookRouteService.ResolveAsync(preTenant, routeKey, ct, ProviderWebhookRouteService.RetiredGrace(configuration));
        }

        if (route is not null && route.Provider == provider)
            return (route, null);
        var byIp = await limiter.PeekAsync(ipKey, MessageWebhookEndpoints.PerIpFailureLimit, ct);
        if (!byIp.Allowed)
            return (null, IntakeEndpoints.RateLimited(context, byIp.RetryAfter));
        LogRefused(logger, name, "route-key");
        return (null, await IntakeEndpoints.FailedAsync(limiter, ipKey, TypedResults.NotFound(), MessageWebhookEndpoints.PerIpFailureLimit));
    }

    /// <summary>A failed request on a key that resolves: counted against that key only, logged at Warning (ids only), answered 404.</summary>
    private static async Task<IResult> RefuseRouteAsync(
        IRateLimiter limiter, RedisKeys keys, string routeKey, ProviderWebhookRouteMatch route, ILogger logger, string name, string reason)
    {
        // Not the request's token: an aborted failure still counts.
        var hit = await limiter.HitAsync(RouteKeyFailureBucket(keys, routeKey), PerRouteKeyFailureLimit, IntakeEndpoints.RateWindow, CancellationToken.None);
        LogRouteRefused(logger, name, reason, route.TenantId, route.ConnectionId, !hit.Allowed);
        return TypedResults.NotFound();
    }

    /// <summary>
    /// <b><c>POST /webhooks/sendgrid/{routeKey}/events</c></b> (Plan 4 Task 11, spec 7.4). In order:
    /// <list type="number">
    /// <item>The route key → tenant and connection, which must be SendGrid's (<see cref="ResolveRouteAsync"/>: otherwise a 404 counted per
    /// client IP).</item>
    /// <item>Exactly one <see cref="SendGridSignature.SignatureHeader"/> and one <see cref="SendGridSignature.TimestampHeader"/>, a JSON content
    /// type, no impersonation header (the counted 404, as for Twilio's secret reads), then the raw body read whole, at most
    /// <see cref="MaxSendGridBodyBytes"/> (ruling 5), before any parsing.</item>
    /// <item>The signature (<see cref="SendGridSignature.IsValid"/>: ECDSA over timestamp + raw body, timestamp within 5 minutes of the
    /// host's clock) under the connection's current event webhook key or a key retired less than 24 h ago
    /// (<see cref="SendGridConnectionConfig.VerificationKeys"/>; the keys live in ConfigJson, spec 7.4). No match → 404.</item>
    /// </list>
    /// Every failure on a key that resolves is a 404 counted against that route key only (<see cref="RefuseRouteAsync"/>), with the same body
    /// as an unknown key's; a verified batch is never refused by a rate limit. Then, ruling 2: the batch (a JSON array) is translated event by
    /// event (<see cref="SendGridEventTranslator"/>) and each event is applied in a transaction of its own on a new context of the route's
    /// tenant (<see cref="DeliveryCallbackService.ApplyEmailAsync"/>, with the route's connection), so one bad event never blocks the rest: a
    /// deterministic failure is logged (ids) and counted, and the batch is still answered 200; a transient one (database, Redis) answers 503,
    /// so SendGrid retries the batch and the events already applied are recognised by their receipts. Ignored or unusable events and events
    /// for no message of the connection change nothing. Logs ids, counts and reason codes only: never an address, the route key or a signature.
    /// </summary>
    private static async Task<IResult> PostSendGridEventsAsync(
        string routeKey, HttpContext context, InboundRouting routing, DeliveryCallbackService callbacks, ISecretAccessGuard guard,
        IRateLimiter limiter, RedisKeys keys, IConfiguration configuration, TimeProvider time, RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = Logger(loggers);
        var ct = context.RequestAborted;
        const string name = "sendgrid-events";
        try
        {
            var (route, unresolved) = await ResolveRouteAsync(context, routeKey, ProviderKind.SendGrid, routing, limiter, keys, configuration, logger, name);
            if (route is null)
                return unresolved!;

            var signatures = context.Request.Headers[SendGridSignature.SignatureHeader];
            var timestamps = context.Request.Headers[SendGridSignature.TimestampHeader];
            if (signatures.Count != 1 || string.IsNullOrWhiteSpace(signatures[0]) || timestamps.Count != 1 || string.IsNullOrWhiteSpace(timestamps[0])
                || !IsJson(context.Request.ContentType))
                return await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "request-shape");
            if (!guard.MayReadSecrets)
                return await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "impersonation");

            var (body, failure) = await IntakeEndpoints.ReadBoundedAsync(context, MaxSendGridBodyBytes);
            if (body is null)
            {
                // Fix round 1 (M5): on a key that resolves, an unreadable or oversize batch is worth an operator's look (ids only).
                LogSendGridBodyRefused(logger, route.TenantId, route.ConnectionId, failure, MaxSendGridBodyBytes);
                return IntakeEndpoints.BodyFailure(failure, MaxSendGridBodyBytes);
            }

            // Plan 5 Task 9: the connection's ownership decides the config's shape (a dealer's own account has no subuser); the verification keys
            // are the connection's own either way (the dealer account's event webhook key, stored when it was connected).
            SendGridConnectionConfig? config;
            await using (var db = routing.ForTenant(route.TenantId, request))
            {
                var row = await db.Set<ProviderConnection>().AsNoTracking()
                    .Where(c => c.Id == route.ConnectionId && c.Provider == ProviderKind.SendGrid).Select(c => new { c.ConfigJson, c.Ownership }).SingleOrDefaultAsync(ct);
                config = row?.ConfigJson is null ? null : ParseSendGridConfig(row.ConfigJson, row.Ownership);
            }
            var now = time.GetUtcNow();
            if (config is null || config.VerificationKeys(now.UtcDateTime) is not { Count: > 0 } verificationKeys)
                return await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "no-verification-key");
            if (!verificationKeys.Any(k => SendGridSignature.IsValid(k, timestamps[0]!, body, signatures[0]!, now)))
                return await RefuseRouteAsync(limiter, keys, routeKey, route, logger, name, "signature");

            using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId });
            var events = SendGridEventTranslator.Events(body);
            if (events is null)
            {
                InboundFailures.Count(EmailEventsChannel, InboundFailures.Malformed);
                LogSendGridIgnored(logger, route.TenantId, route.ConnectionId, 1);
                return TypedResults.Ok();
            }

            var (applied, ignored, failed) = (0, 0, 0);
            foreach (var element in events)
            {
                if (SendGridEventTranslator.Translate(element) is not { } e)
                {
                    ignored++;
                    continue;
                }

                try
                {
                    await using var db = routing.ForTenant(route.TenantId, request);
                    // Not the request's token: once SendGrid's batch is verified, an event is not abandoned half-way.
                    await callbacks.ApplyEmailAsync(db, e with { ConnectionId = route.ConnectionId }, CancellationToken.None);
                    applied++;
                }
                catch (Exception ex) when (!InboundFailures.IsTransient(ex))
                {
                    failed++;
                    LogSendGridEventFailed(logger, route.TenantId, e.OurId, e.Kind, ex.GetType().Name);
                    InboundFailures.Count(EmailEventsChannel, InboundFailures.HandlerError);
                }
            }

            LogSendGridBatch(logger, route.TenantId, route.ConnectionId, events.Count, applied, ignored, failed);
            return TypedResults.Ok();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogUnavailable(logger, name, ex.GetType().Name);
            return IntakeEndpoints.Unavailable(context, "The events could not be accepted right now. Retry later.");
        }
    }

    private static SendGridConnectionConfig? ParseSendGridConfig(string json, ConnectionOwnership ownership)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return SendGridConnectionConfig.TryParse(document.RootElement, ownership);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static bool IsJson(string? contentType) =>
        Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media)
        && media.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);

    private static bool IsForm(string? contentType) =>
        Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media)
        && media.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    /// <summary>The form's fields (UTF-8), or null when it does not parse or repeats a field (Twilio's callbacks never do).</summary>
    private static Dictionary<string, string>? ParseForm(byte[] body)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(body);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new FormReader(text);
        foreach (var (key, values) in reader.ReadForm())
        {
            if (values.Count != 1)
                return null;
            result[key] = values[0] ?? "";
        }

        return result;
    }

    private static IResult Twiml() => TypedResults.Text(EmptyTwiml, "text/xml", Encoding.UTF8);

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(ProviderWebhookEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Information, Message = "Provider webhook ({Route}) refused ({Reason}); answered 404")]
    private static partial void LogRefused(ILogger logger, string route, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Provider webhook ({Route}) for tenant {TenantId} connection {ConnectionId} refused ({Reason}); answered 404 (route key over its failure limit: {OverLimit})")]
    private static partial void LogRouteRefused(ILogger logger, string route, string reason, Guid tenantId, Guid connectionId, bool overLimit);

    [LoggerMessage(Level = LogLevel.Information, Message = "Twilio webhook ({Route}) for tenant {TenantId}: nothing to apply; ignored")]
    private static partial void LogIgnored(ILogger logger, Guid tenantId, string route);

    [LoggerMessage(Level = LogLevel.Information, Message = "Twilio inbound text for tenant {TenantId}: our number matched no crm inbound address of the tenant; stored as an inbound failure")]
    private static partial void LogUnrouted(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Twilio webhook ({Route}): the handler failed ({ErrorType}); answered 200")]
    private static partial void LogHandlerFailed(ILogger logger, string route, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Provider webhook ({Route}) failed transiently ({ErrorType}); answered 503")]
    private static partial void LogUnavailable(ILogger logger, string route, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendGrid events for tenant {TenantId} connection {ConnectionId}: {Count} event(s), {Applied} applied, {Ignored} ignored, {Failed} failed")]
    private static partial void LogSendGridBatch(ILogger logger, Guid tenantId, Guid connectionId, int count, int applied, int ignored, int failed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid events for tenant {TenantId} connection {ConnectionId}: body refused before verification (status {Status}; limit {MaxBytes} bytes)")]
    private static partial void LogSendGridBodyRefused(ILogger logger, Guid tenantId, Guid connectionId, int status, int maxBytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendGrid events for tenant {TenantId} connection {ConnectionId}: the verified body is not an event array ({Count}); ignored")]
    private static partial void LogSendGridIgnored(ILogger logger, Guid tenantId, Guid connectionId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "SendGrid event for tenant {TenantId} (ours {OurId}, {Kind}) could not be applied ({ErrorType}); the rest of the batch continues")]
    private static partial void LogSendGridEventFailed(ILogger logger, Guid tenantId, Guid? ourId, EmailEventKind kind, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhooks:PublicBaseUrl is not configured; Twilio webhooks ({Route}) cannot be verified and are refused")]
    private static partial void LogNoPublicBaseUrl(ILogger logger, string route);
}
