using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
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
/// (<see cref="InboundRouting"/>), never from a header or the body. Logs carry the tenant, the raw payload id, status codes,
/// exception type names and fixed reason codes only: never the token, an address, a client IP, a body or a payload. The token is part
/// of the path, so appsettings.json turns off <c>Microsoft.AspNetCore.Hosting.Diagnostics</c>: that category's per-request log scope
/// carries <c>RequestPath</c> into every log line written during the request (the platform's own <c>CorrelationId</c> scope remains).
/// Rate-limit keys use <see cref="ClientIpKey"/> (an IPv6 client is limited by its /64) and the rate limiter logs only the bucket.
/// <para>
/// <b><c>POST /intake/adf/{token}</c></b> (ADF/XML). In order: 300/min per client IP (429); the token must be 32 lower-case hex
/// characters and resolve as a <c>Webhook</c> address (else 404); 60/min per token (429); <c>application/xml</c> or <c>text/xml</c>
/// (else 415); the body is read bounded to 1 MiB (413, nothing stored); then the parser (<see cref="IAdfLeadParser"/>) on the
/// buffered bytes and <see cref="LeadIntake.AcceptAsync(PlatformDbContext, IntakeInput, CancellationToken)"/> as the routed tenant,
/// which stores the raw bytes whether or not they parsed. A parser that throws is a <c>parse-error</c> rejection, stored like any
/// other: a deterministic parse failure never becomes a 5xx. New → 202 <c>{rawPayloadId}</c>; already received → 200
/// <c>{rawPayloadId, duplicate: true}</c>; rejected (new or resent) → 422 <c>adf-rejected</c> with the reason code and
/// <c>rawPayloadId</c>. A failure to resolve or store (database down) → 503 with <c>Retry-After</c>, so the provider retries; a
/// 2xx is only ever sent after the raw payload committed.
/// </para>
/// <para>
/// <b><c>POST /webhooks/email/inbound</c></b> (raw RFC 5322 MIME from the mail relay, posted once per SMTP envelope recipient, R28).
/// Checks before the body is read: 120/min per client IP (429); exactly one <c>X-DP-Signature</c> of 64 hex characters (else 401);
/// exactly one non-empty <c>X-DP-Recipient</c> (the envelope recipient; else 400; it is needed to verify the signature, so a request
/// with a malformed signature is a 401 whatever its recipient header). Then the body is read bounded to 10 MiB (413) and the
/// signature verified as HMAC over <c>UTF-8(recipient) + "\n" + body</c> (401). Routing uses only that recipient
/// (<c>usp_ResolveInbound('Email', recipient)</c>): never To, Cc, <c>Delivered-To</c> or <c>X-Original-To</c>, which the sender
/// writes. The address's <c>Purpose</c>, read as its tenant (<see cref="InboundPurposes"/>, exact, case-insensitive): <c>crm</c> →
/// <see cref="IInboundEmailHandler"/> (Task 12), 202; <c>leads</c> → the message is parsed in memory (<see cref="IMimeLeadExtractor"/>;
/// no attachment touches disk) and the ADF part's bytes go to intake (format <c>adf</c>, source <c>adf-email</c>); with no ADF the
/// whole message is stored rejected <c>no-adf</c> (format <c>email</c>), and a MIME parse or extraction failure stores it rejected
/// <c>parse-error</c>. A stored rejection answers 202 <c>{rawPayloadId, status: "rejected", reason}</c> (R26: a relay cannot fix the
/// content, so a 4xx would only loop or bounce). An unknown recipient, or an address with any other Purpose → 202, nothing stored,
/// counted in <c>dp.crm.intake.email_unrouted</c> with <c>reason</c> <c>address</c> or <c>purpose</c>.
/// </para>
/// </summary>
public static partial class IntakeEndpoints
{
    public const int MaxAdfBytes = 1_048_576;
    public const int MaxEmailBytes = 10 * 1_048_576;
    public const int PerTokenLimit = 60;
    public const int PerIpLimit = 300;
    public const int EmailPerIpLimit = 120;
    public static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    /// <summary>The SMTP envelope recipient, set by the mail relay (one post per recipient) and covered by the signature.</summary>
    public const string RecipientHeader = "X-DP-Recipient";
    public const int MaxRecipientLength = 320;

    public const string AdfHttpSource = "adf-http";
    public const string AdfEmailSource = "adf-email";
    public const string NoAdfReason = "no-adf";

    /// <summary>The reject reason when a parser or the MIME extraction throws (the exception type is logged, nothing else).</summary>
    public const string ParseErrorReason = "parse-error";

    /// <summary>Seconds a provider is asked to wait after a 503.</summary>
    public const int RetryAfterSeconds = 30;

    /// <summary>Meter of <c>dp.crm.intake.email_unrouted</c>.</summary>
    public const string MeterName = "DealerPlatform.Crm.Intake";
    private static readonly Meter IntakeMeter = new(MeterName);
    private static readonly Counter<long> EmailUnrouted = IntakeMeter.CreateCounter<long>(
        "dp.crm.intake.email_unrouted", unit: "{message}",
        description: "Signed inbound emails dropped: the recipient is no inbound address (reason=address) or its purpose is unknown (reason=purpose).");

    private static readonly ParserOptions MimeParserOptions = new() { MaxMimeDepth = 16 };

    public sealed record AcceptedResponse(Guid RawPayloadId);

    public sealed record DuplicateResponse(Guid RawPayloadId, bool Duplicate);

    /// <summary>The email route's answer for a stored rejection (R26).</summary>
    public sealed record RejectedResponse(Guid RawPayloadId, string Status, string? Reason);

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

    private enum Route { Adf, Email }

    // ------------------------------------------------------------------ ADF over HTTP

    private static async Task<IResult> PostAdfAsync(
        string token, HttpContext context, InboundRouting routing, IRateLimiter limiter, RedisKeys keys, LeadIntake intake,
        IAdfLeadParser parser, RequestTenantContext request, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(IntakeEndpoints).FullName!);
        var ct = context.RequestAborted;

        if (await LimitAsync(context, limiter, keys.Global($"rl:intake:adf:ip:{ClientIpKey(context.Connection.RemoteIpAddress)}"), PerIpLimit) is { } byIp)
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

        var input = AdfInput(parser, logger, route, body, AdfHttpSource);
        return await StoreAsync(context, routing, intake, request, logger, route, input, Route.Adf);
    }

    /// <summary>
    /// Parses the ADF bytes into an intake input. Never throws: a rejection keeps the parser's reason code, and any exception from the
    /// parser or the mapping is a <see cref="ParseErrorReason"/> rejection (its type logged), so the bytes are stored either way.
    /// </summary>
    private static IntakeInput AdfInput(IAdfLeadParser parser, ILogger logger, InboundRoute route, byte[] adf, string source)
    {
        try
        {
            using var buffered = new MemoryStream(adf, writable: false);
            return parser.Parse(buffered, MaxAdfBytes) switch
            {
                AdfParseResult.Ok ok => new IntakeInput(route.RooftopId, "adf", source, adf,
                    ok.Lead.ToLeadReceived(rawPayloadId: Guid.Empty /* AcceptAsync sets it */, route.RooftopId), null, ok.Lead.ProviderLeadId),
                AdfParseResult.Rejected rejected => new IntakeInput(route.RooftopId, "adf", source, adf, null, rejected.Reason, null),
                _ => throw new InvalidOperationException("Unknown ADF parse result."),
            };
        }
        catch (Exception ex)
        {
            LogParseError(logger, source, ex.GetType().Name);
            return new IntakeInput(route.RooftopId, "adf", source, adf, null, ParseErrorReason, null);
        }
    }

    private static async Task<IResult> StoreAsync(
        HttpContext context, InboundRouting routing, LeadIntake intake, RequestTenantContext request, ILogger logger, InboundRoute route,
        IntakeInput input, Route from)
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
        {
            return from == Route.Email
                ? TypedResults.Accepted((string?)null, new RejectedResponse(result.RawPayloadId, "rejected", input.RejectReason))
                : Problems.Result(StatusCodes.Status422UnprocessableEntity, ProblemTypes.AdfRejected, "The lead could not be read.",
                    $"Rejected: {input.RejectReason ?? "rejected"}. The payload was stored.",
                    new Dictionary<string, object?> { ["reason"] = input.RejectReason, ["rawPayloadId"] = result.RawPayloadId });
        }
        return result.AlreadyReceived
            ? TypedResults.Ok(new DuplicateResponse(result.RawPayloadId, true))
            : TypedResults.Accepted((string?)null, new AcceptedResponse(result.RawPayloadId));
    }

    // ------------------------------------------------------------------ email webhook

    private static async Task<IResult> PostEmailAsync(
        HttpContext context, InboundRouting routing, LeadIntake intake, IInboundEmailHandler handler, IAdfLeadParser parser,
        IMimeLeadExtractor extractor, IRateLimiter limiter, RedisKeys keys, IOptions<WebhookOptions> webhooks, RequestTenantContext request,
        ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger(typeof(IntakeEndpoints).FullName!);
        var ct = context.RequestAborted;

        // Everything up to the signature check is cheap and reads no body.
        if (await LimitAsync(context, limiter, keys.Global($"rl:intake:email:ip:{ClientIpKey(context.Connection.RemoteIpAddress)}"), EmailPerIpLimit) is { } byIp)
            return byIp;
        var signatures = context.Request.Headers[WebhookSignature.HeaderName];
        if (signatures.Count != 1 || !WebhookSignature.IsWellFormed(signatures[0]))
            return InvalidSignature();
        var recipients = context.Request.Headers[RecipientHeader];
        if (recipients.Count != 1 || recipients[0] is not { } recipient || string.IsNullOrWhiteSpace(recipient)
            || recipient.Length > MaxRecipientLength || recipient.Contains(','))
            return Problems.Validation($"Exactly one {RecipientHeader} header (the envelope recipient) is required.");

        var body = await ReadBoundedAsync(context, MaxEmailBytes);
        if (body is null)
            return TooLarge(MaxEmailBytes);

        var key = webhooks.Value.SigningKey;
        if (!WebhookSignature.IsUsableKey(key))
            LogNoSigningKey(logger);
        if (!WebhookSignature.Verify(key, recipient, body, signatures[0]))
            return InvalidSignature();

        try
        {
            var route = await routing.ResolveAsync(InboundAddressKind.Email, recipient, ct);
            string? purpose = null;
            if (route is not null)
            {
                await using var db = routing.ForTenant(route.TenantId, request);
                purpose = await InboundRouting.PurposeAsync(db, route.InboundAddressId, ct);
            }
            if (route is null || purpose is null)
            {
                EmailUnrouted.Add(1, new KeyValuePair<string, object?>("reason", "address"));
                LogUnrouted(logger);
                return TypedResults.Accepted((string?)null);
            }

            using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId });
            var crm = InboundPurposes.IsCrm(purpose);
            if (!crm && !InboundPurposes.IsLeads(purpose))
            {
                EmailUnrouted.Add(1, new KeyValuePair<string, object?>("reason", "purpose"));
                LogUnknownPurpose(logger, route.InboundAddressId);
                return TypedResults.Accepted((string?)null);
            }

            // Parsed in memory over the received bytes (no copy of part content, nothing on disk). Any failure: parse-error.
            using var mimeStream = new MemoryStream(body, writable: false);
            MimeMessage? message = null;
            MimeLeadExtract? extract = null;
            try
            {
                message = await MimeMessage.LoadAsync(MimeParserOptions, mimeStream, MimeContentStorage.Source, ct);
                extract = extractor.Extract(message);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogParseError(logger, "email", ex.GetType().Name);
            }

            using (message)
            {
                if (crm)
                {
                    if (message is null || extract is null)
                        return TypedResults.Accepted((string?)null); // logged above; there is no raw store for conversations
                    var email = new InboundEmail(
                        message.From.Mailboxes.FirstOrDefault()?.Address?.Trim().ToLowerInvariant(), extract.Recipients, message.Subject,
                        extract.TextBody, message.MessageId);
                    var routed = new InboundRouteResult(route.TenantId, route.RooftopId, route.InboundAddressId, recipient.Trim().ToLowerInvariant(), InboundPurposes.Crm);
                    await handler.HandleAsync(email, routed, ct);
                    LogHandedOver(logger);
                    return TypedResults.Accepted((string?)null);
                }

                var input = extract is null
                    ? new IntakeInput(route.RooftopId, "email", AdfEmailSource, body, null, ParseErrorReason, null)
                    : extract.AdfBytes is { } adf
                        ? AdfInput(parser, logger, route, adf, AdfEmailSource)
                        : new IntakeInput(route.RooftopId, "email", AdfEmailSource, body, null, NoAdfReason, null);
                return await StoreAsync(context, routing, intake, request, logger, route, input, Route.Email);
            }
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

    /// <summary>
    /// The client part of a per-IP rate-limit key: an IPv4 address (IPv4-mapped IPv6 included) as is, an IPv6 address as its /64
    /// prefix (<c>v6-</c> + 16 hex digits: one subscriber usually holds a whole /64), <c>unknown</c> without an address.
    /// </summary>
    internal static string ClientIpKey(IPAddress? ip)
    {
        if (ip is null)
            return "unknown";
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        return ip.AddressFamily == AddressFamily.InterNetworkV6
            ? "v6-" + Convert.ToHexStringLower(ip.GetAddressBytes(), 0, 8)
            : ip.ToString();
    }

    private static bool IsXml(string? contentType) =>
        Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media)
        && (media.MediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || media.MediaType.Equals("text/xml", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The whole body, or null when it is longer than <paramref name="max"/> bytes. With a Content-Length (checked up front) the body
    /// is read straight into an array of exactly that size; without one it is buffered and refused as soon as it passes the limit
    /// (at most max + 1 bytes are ever held). Bodies are read asynchronously; parsers get the buffered bytes.
    /// </summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContext context, int max)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (request.ContentLength > max)
            return null;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = max + 1L;

        try
        {
            if (request.ContentLength is { } length)
            {
                var exact = new byte[length];
                var read = 0;
                int n;
                while (read < exact.Length && (n = await request.Body.ReadAsync(exact.AsMemory(read), ct)) > 0)
                    read += n;
                if (read < exact.Length)
                    Array.Resize(ref exact, read);
                return exact;
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int got;
            while ((got = await request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + got > max)
                    return null;
                buffer.Write(chunk, 0, got);
            }
            return buffer.ToArray();
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }
    }

    private static async Task<IResult?> LimitAsync(HttpContext context, IRateLimiter limiter, string key, int limit)
    {
        var hit = await limiter.HitAsync(key, limit, RateWindow, context.RequestAborted);
        if (hit.Allowed)
            return null;
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(hit.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status429TooManyRequests, ProblemTypes.RateLimited, "Too many requests. Try again later.");
    }

    private static IResult InvalidSignature() =>
        Problems.Result(StatusCodes.Status401Unauthorized, ProblemTypes.InvalidSignature,
            $"The {WebhookSignature.HeaderName} signature is missing or invalid.");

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lead intake ({Source}): the parser threw {ErrorType}; payload stored as rejected (parse-error)")]
    private static partial void LogParseError(ILogger logger, string source, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Inbound email recipient matched no inbound address; ignored")]
    private static partial void LogUnrouted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Inbound address {InboundAddressId} has an unknown purpose; inbound email ignored")]
    private static partial void LogUnknownPurpose(ILogger logger, Guid inboundAddressId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Inbound email handed to the CRM inbound email handler")]
    private static partial void LogHandedOver(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Crm:Webhooks:SigningKey is not configured (or too short); signed webhooks are refused")]
    private static partial void LogNoSigningKey(ILogger logger);
}
