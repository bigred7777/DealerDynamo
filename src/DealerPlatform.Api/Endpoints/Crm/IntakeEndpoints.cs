using System.Diagnostics.Metrics;
using System.Globalization;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Webhooks;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using InboundAddressKind = DealerPlatform.Data.Integration.InboundAddressKind;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using MimeKit;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Public, unauthenticated lead intake (Plan 3 Task 8). Both routes are <see cref="TenantResolutionExtensions.PublicIngress"/>:
/// anonymous, no antiforgery, ambient cookies ignored. The tenant comes only from <c>integration.usp_ResolveInbound</c>
/// (<see cref="InboundRouting"/>), never from a header or the body. Logs carry the tenant, the raw payload id, status codes and fixed
/// reason codes only: never the token, an address, a body or a payload. The token is part of the path, so appsettings.json turns off
/// <c>Microsoft.AspNetCore.Hosting.Diagnostics</c>: that category's per-request log scope carries <c>RequestPath</c> into every log
/// line written during the request (the platform's own <c>CorrelationId</c> scope remains).
/// <para>
/// <b><c>POST /intake/adf/{token}</c></b> (ADF/XML). In order: 300/min per client IP (429); the token must be 32 lower-case hex
/// characters and resolve as a <c>Webhook</c> address (else 404); 60/min per token (429); <c>application/xml</c> or <c>text/xml</c>
/// (else 415); the body is read bounded to 1 MiB (413, nothing stored); then <see cref="AdfParser"/> on the buffered bytes and
/// <see cref="LeadIntake.AcceptAsync(PlatformDbContext, IntakeInput, CancellationToken)"/> as the routed tenant, which stores the raw
/// bytes whether or not they parsed. New → 202 <c>{rawPayloadId}</c>; already received → 200 <c>{rawPayloadId, duplicate: true}</c>;
/// rejected (new or resent) → 422 <c>adf-rejected</c> with the reason code and <c>rawPayloadId</c>. Any unexpected failure after
/// the body is read → 503 with <c>Retry-After</c>, so the provider retries; a 2xx is only ever sent after the raw payload committed.
/// </para>
/// <para>
/// <b><c>POST /webhooks/email/inbound</c></b> (raw RFC 5322 MIME from the mail relay). The body is read bounded to 10 MiB (413),
/// then <c>X-DP-Signature</c> is verified over those exact bytes (401), then the message is parsed in memory
/// (<see cref="MimeLeadExtractor"/>; no attachment touches disk). The first recipient that resolves as an <c>Email</c> address wins.
/// Its <c>Purpose</c> (read as that tenant): <c>crm</c> → <see cref="IInboundEmailHandler"/> (Task 12), 202; anything else
/// (<c>leads</c>) → intake as above with the ADF part's bytes (format <c>adf</c>, source <c>adf-email</c>), or, with no ADF, the
/// whole message stored rejected <c>no-adf</c> (format <c>email</c>) → 422. No resolvable recipient → 202, nothing stored, counted
/// in <c>dp.crm.intake.email_unrouted</c>.
/// </para>
/// </summary>
public static partial class IntakeEndpoints
{
    public const int MaxAdfBytes = 1_048_576;
    public const int MaxEmailBytes = 10 * 1_048_576;
    public const int PerTokenLimit = 60;
    public const int PerIpLimit = 300;
    public static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    public const string AdfHttpSource = "adf-http";
    public const string AdfEmailSource = "adf-email";
    public const string CrmPurpose = "crm";
    public const string NoAdfReason = "no-adf";

    /// <summary>Seconds a provider is asked to wait after a 503.</summary>
    public const int RetryAfterSeconds = 30;

    /// <summary>Meter of <c>dp.crm.intake.email_unrouted</c>.</summary>
    public const string MeterName = "DealerPlatform.Crm.Intake";
    private static readonly Meter IntakeMeter = new(MeterName);
    private static readonly Counter<long> EmailUnrouted = IntakeMeter.CreateCounter<long>(
        "dp.crm.intake.email_unrouted", unit: "{message}", description: "Signed inbound emails with no recipient that resolves to an inbound address.");

    private static readonly ParserOptions MimeParserOptions = new() { MaxMimeDepth = 16 };

    public sealed record AcceptedResponse(Guid RawPayloadId);

    public sealed record DuplicateResponse(Guid RawPayloadId, bool Duplicate);

    /// <summary>The services the intake endpoints need beyond the platform's: routing and the webhook signing key.</summary>
    public static IServiceCollection AddPublicIntake(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<InboundRouting>();
        services.AddOptions<WebhookOptions>().Bind(configuration.GetSection(WebhookOptions.SectionName));
        return services;
    }

    public static IEndpointRouteBuilder MapIntakeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/intake/adf/{token}", PostAdfAsync).PublicIngress();
        app.MapPost("/webhooks/email/inbound", PostEmailAsync).PublicIngress();
        return app;
    }

    // ------------------------------------------------------------------ ADF over HTTP

    private static async Task<IResult> PostAdfAsync(
        string token, HttpContext context, InboundRouting routing, IRateLimiter limiter, RedisKeys keys, LeadIntake intake,
        RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(IntakeEndpoints).FullName!);
        var ct = context.RequestAborted;

        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (await LimitAsync(context, limiter, keys.Global($"rl:intake:adf:ip:{ip}"), PerIpLimit) is { } byIp)
            return byIp;
        if (!IsToken(token))
            return NotFound();

        InboundRoute? route;
        try
        {
            route = await routing.ResolveAsync(InboundAddressKind.Webhook, token, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogFailed(logger, "resolve", ex.GetType().Name, null);
            return Unavailable(context);
        }
        if (route is null)
            return NotFound();

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId });
        // Keyed by the address row, so the token itself never reaches Redis.
        if (await LimitAsync(context, limiter, keys.Tenant(route.TenantId, $"rl:intake:adf:token:id:{route.InboundAddressId:N}"), PerTokenLimit) is { } byToken)
            return byToken;
        if (!IsXml(context.Request.ContentType))
            return Problems.Result(StatusCodes.Status415UnsupportedMediaType, ProblemTypes.UnsupportedMediaType,
                "The body must be application/xml or text/xml.");

        var body = await ReadBoundedAsync(context, MaxAdfBytes);
        if (body is null)
            return TooLarge(MaxAdfBytes);

        return await AcceptAdfAsync(context, routing, intake, request, logger, route, body, AdfHttpSource);
    }

    /// <summary>Parses (never throws) and stores as the routed tenant; the raw bytes are stored either way.</summary>
    private static async Task<IResult> AcceptAdfAsync(
        HttpContext context, InboundRouting routing, LeadIntake intake, RequestTenantContext request, ILogger logger, InboundRoute route,
        byte[] adf, string source)
    {
        IntakeInput input;
        using (var buffered = new MemoryStream(adf, writable: false))
        {
            input = AdfParser.Parse(buffered, MaxAdfBytes) switch
            {
                AdfParseResult.Ok ok => new IntakeInput(route.RooftopId, "adf", source, adf,
                    ok.Lead.ToLeadReceived(rawPayloadId: Guid.Empty /* AcceptAsync sets it */, route.RooftopId), null, ok.Lead.ProviderLeadId),
                AdfParseResult.Rejected rejected => new IntakeInput(route.RooftopId, "adf", source, adf, null, rejected.Reason, null),
                _ => throw new InvalidOperationException("Unknown ADF parse result."),
            };
        }
        return await StoreAsync(context, routing, intake, request, logger, route, input);
    }

    private static async Task<IResult> StoreAsync(
        HttpContext context, InboundRouting routing, LeadIntake intake, RequestTenantContext request, ILogger logger, InboundRoute route,
        IntakeInput input)
    {
        IntakeResult result;
        try
        {
            await using var db = routing.ForTenant(route.TenantId, request);
            // Not the request's token: once the provider's bytes are here, storing them is not abandoned half-way.
            result = await intake.AcceptAsync(db, input, CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogFailed(logger, "store", ex.GetType().Name, route.TenantId);
            return Unavailable(context);
        }

        LogStored(logger, input.Source, result.RawPayloadId, result.Status.ToString(), result.AlreadyReceived);
        if (result.Status == LeadRawPayloadStatus.Rejected)
            return Problems.Result(StatusCodes.Status422UnprocessableEntity, ProblemTypes.AdfRejected, "The lead could not be read.",
                $"Rejected: {input.RejectReason ?? "rejected"}. The payload was stored.",
                new Dictionary<string, object?> { ["reason"] = input.RejectReason, ["rawPayloadId"] = result.RawPayloadId });
        return result.AlreadyReceived
            ? TypedResults.Ok(new DuplicateResponse(result.RawPayloadId, true))
            : TypedResults.Accepted((string?)null, new AcceptedResponse(result.RawPayloadId));
    }

    // ------------------------------------------------------------------ email webhook

    private static async Task<IResult> PostEmailAsync(
        HttpContext context, InboundRouting routing, LeadIntake intake, IInboundEmailHandler handler, IOptions<WebhookOptions> webhooks,
        RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(IntakeEndpoints).FullName!);
        var ct = context.RequestAborted;

        var body = await ReadBoundedAsync(context, MaxEmailBytes);
        if (body is null)
            return TooLarge(MaxEmailBytes);

        var key = webhooks.Value.SigningKey;
        if (!WebhookSignature.IsUsableKey(key))
            LogNoSigningKey(logger);
        if (!WebhookSignature.Verify(key, body, context.Request.Headers[WebhookSignature.HeaderName].Count == 1
                ? context.Request.Headers[WebhookSignature.HeaderName][0] : null))
            return Problems.Result(StatusCodes.Status401Unauthorized, ProblemTypes.InvalidSignature,
                $"The {WebhookSignature.HeaderName} signature is missing or invalid.");

        MimeLeadExtract extract;
        MimeMessage message;
        try
        {
            using var stream = new MemoryStream(body, writable: false);
            message = await MimeMessage.LoadAsync(MimeParserOptions, stream, ct);
            extract = MimeLeadExtractor.Extract(message);
        }
        catch (FormatException)
        {
            return Problems.Validation("The body is not a MIME message.");
        }

        try
        {
            InboundRoute? route = null;
            string? recipient = null;
            foreach (var address in extract.Recipients)
            {
                route = await routing.ResolveAsync(InboundAddressKind.Email, address, ct);
                if (route is not null)
                {
                    recipient = address;
                    break;
                }
            }

            string? purpose = null;
            if (route is not null)
            {
                await using var db = routing.ForTenant(route.TenantId, request);
                purpose = await InboundRouting.PurposeAsync(db, route.InboundAddressId, ct);
            }
            if (route is null || purpose is null)
            {
                EmailUnrouted.Add(1);
                LogUnrouted(logger, extract.Recipients.Count);
                return TypedResults.Accepted((string?)null);
            }

            using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId });
            if (string.Equals(purpose, CrmPurpose, StringComparison.OrdinalIgnoreCase))
            {
                var email = new InboundEmail(
                    message.From.Mailboxes.FirstOrDefault()?.Address?.Trim().ToLowerInvariant(), extract.Recipients, message.Subject,
                    extract.TextBody, message.MessageId);
                await handler.HandleAsync(email, new InboundRouteResult(route.TenantId, route.RooftopId, route.InboundAddressId, recipient!, purpose), ct);
                LogHandedOver(logger);
                return TypedResults.Accepted((string?)null);
            }

            return extract.AdfBytes is { } adf
                ? await AcceptAdfAsync(context, routing, intake, request, logger, route, adf, AdfEmailSource)
                : await StoreAsync(context, routing, intake, request, logger, route,
                    new IntakeInput(route.RooftopId, "email", AdfEmailSource, body, null, NoAdfReason, null));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogFailed(logger, "email", ex.GetType().Name, null);
            return Unavailable(context);
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>32 lower-case hex characters (what ops assigns as a Webhook address).</summary>
    internal static bool IsToken(string? token) =>
        token is { Length: 32 } && token.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool IsXml(string? contentType) =>
        Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media)
        && (media.MediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || media.MediaType.Equals("text/xml", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The whole body, or null when it is longer than <paramref name="max"/> bytes (by Content-Length up front, or while reading:
    /// at most max + 1 bytes are ever buffered). Bodies are read asynchronously; parsers get the buffered bytes.
    /// </summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContext context, int max)
    {
        var request = context.Request;
        if (request.ContentLength > max)
            return null;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = max + 1L;

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        try
        {
            int n;
            while ((n = await request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                if (buffer.Length + n > max)
                    return null;
                buffer.Write(chunk, 0, n);
            }
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }
        return buffer.ToArray();
    }

    private static async Task<IResult?> LimitAsync(HttpContext context, IRateLimiter limiter, string key, int limit)
    {
        var hit = await limiter.HitAsync(key, limit, RateWindow, context.RequestAborted);
        if (hit.Allowed)
            return null;
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(hit.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status429TooManyRequests, ProblemTypes.RateLimited, "Too many requests. Try again later.");
    }

    private static IResult NotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The resource was not found.");

    private static IResult TooLarge(int max) =>
        Problems.Result(StatusCodes.Status413PayloadTooLarge, ProblemTypes.PayloadTooLarge, "The body is too large.",
            $"At most {max.ToString(CultureInfo.InvariantCulture)} bytes are accepted.");

    private static IResult Unavailable(HttpContext context)
    {
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ServiceUnavailable,
            "The lead could not be accepted right now. Retry later.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Lead intake ({Source}) stored raw payload {RawPayloadId}: {Status} (duplicate {Duplicate})")]
    private static partial void LogStored(ILogger logger, string source, Guid rawPayloadId, string status, bool duplicate);

    [LoggerMessage(Level = LogLevel.Error, Message = "Lead intake failed at {Stage} ({ErrorType}), tenant {TenantId}; answered 503")]
    private static partial void LogFailed(ILogger logger, string stage, string errorType, Guid? tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Inbound email with {RecipientCount} recipients matched no inbound address; ignored")]
    private static partial void LogUnrouted(ILogger logger, int recipientCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Inbound email handed to the CRM inbound email handler")]
    private static partial void LogHandedOver(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Crm:Webhooks:SigningKey is not configured (or too short); signed webhooks are refused")]
    private static partial void LogNoSigningKey(ILogger logger);
}
