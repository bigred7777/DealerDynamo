using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Webhooks;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using InboundAddressKind = DealerPlatform.Data.Integration.InboundAddressKind;
using Microsoft.AspNetCore.Http.Features;
using MinDataRate = Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
/// <b><c>POST /intake/adf/{token}</c></b> (ADF/XML). In order: 300/min per client IP (429); the token must be 64 (or, issued before final review M4, 32) lower-case hex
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
/// Checks before the body is read: the client IP's failure bucket (R29: 120 failures/min, peeked; 429); exactly one
/// <c>X-DP-Signature</c> of 64 hex characters (else 401); exactly one <c>X-DP-Recipient</c> of 1-320 printable ASCII characters
/// (the envelope recipient, R30; else 400; it is needed to verify the signature, so a request with a malformed signature is a 401
/// whatever its recipient header). Then the body is read bounded to 10 MiB (413) at a minimum of 4 KiB/s after 5 s (N1) and the
/// signature verified as HMAC over <c>UTF-8(recipient) + "\n" + body</c> (401). Each 401 and 400 above counts one failure against
/// the client IP; a request that passes the HMAC check is never counted. Routing uses only that recipient
/// (<c>usp_ResolveInbound('Email', recipient)</c>): never To, Cc, <c>Delivered-To</c> or <c>X-Original-To</c>, which the sender
/// writes. The address's <c>Purpose</c>, read as its tenant (<see cref="InboundPurposes"/>, exact, case-insensitive): <c>crm</c> →
/// <see cref="IInboundEmailHandler"/> (Task 12), 202 (a crm email that does not parse, or that the handler rejects or fails on
/// deterministically, is stored in <c>crm.InboundFailure</c> by <see cref="InboundFailures"/> and still answered 202; a transient
/// failure is 503); <c>leads</c> → the message is parsed in memory (<see cref="IMimeLeadExtractor"/>;
/// no attachment touches disk) and the ADF part's bytes go to intake (format <c>adf</c>, source <c>adf-email</c>); with no ADF the
/// whole message is stored rejected <c>no-adf</c> (format <c>email</c>), and a MIME parse or extraction failure stores it rejected
/// <c>parse-error</c>. A stored rejection answers 202 <c>{rawPayloadId, status: "rejected", reason}</c> (R26: a relay cannot fix the
/// content, so a 4xx would only loop or bounce). An unknown recipient, or an address with any other Purpose → 202, nothing stored,
/// counted in <c>dp.crm.intake.email_unrouted</c> with <c>reason</c> <c>address</c> or <c>purpose</c>.
/// </para>
/// <para>
/// <b>Account status (Plan 5 Task 4).</b> Once an address resolves, its tenant's status is read uncached
/// (<see cref="TenantAvailability.StatusAsync"/>). <c>Closed</c>: the request is answered exactly as for an address that does not exist
/// (ADF: 404; lead email: 202 with no body, counted with <c>reason</c> <c>closed</c>) and nothing is stored. <c>Suspended</c>: intake
/// runs as usual and stores the parsed lead <c>Held</c> (<see cref="LeadIntake"/>); the provider gets its usual 202. Plan 5 Task 5: a
/// dealer closed after that check is refused by intake itself (<see cref="IntakeResult.TenantClosed"/>, nothing stored), answered the
/// same way. A <c>crm</c> email address is inbound messaging, not lead intake: its account-status handling belongs to the inbound handler.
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

    /// <summary>The body buffer starts at most this large (N1).</summary>
    public const int InitialBufferBytes = 64 * 1024;

    /// <summary>
    /// The email route's minimum request body data rate (N1): 4 KiB/s after a 5 s grace period, so a client cannot hold a request
    /// (and its partial buffer) open by trickling bytes. Kestrel's default is 240 B/s.
    /// </summary>
    public static readonly MinDataRate EmailMinBodyDataRate = new(bytesPerSecond: 4096, gracePeriod: TimeSpan.FromSeconds(5));
    public const int MaxRecipientLength = 320;

    public const string AdfHttpSource = DealerPlatform.Crm.Intake.LeadProcessor.AuthenticatedAdfSource;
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
        description: "Signed inbound emails dropped: the recipient is no inbound address (reason=address), its purpose is unknown (reason=purpose) or it is a lead address of a Closed tenant (reason=closed).");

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
        // Task 12: the crm email handler and the SMS webhooks share the routing above.
        services.AddInboundMessaging();
        // Plan 4 Task 9: provider secrets are never read for an impersonating operator (replaces the Crm default, which always allows).
        services.Replace(ServiceDescriptor.Singleton<DealerPlatform.Crm.Messaging.Providers.ISecretAccessGuard, ImpersonationSecretAccessGuard>());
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

        bool closed;
        try
        {
            await using var db = routing.ForTenant(route.TenantId, request);
            closed = await TenantAvailability.StatusAsync(db, ct) == TenantStatus.Closed;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogFailed(logger, "status", ex.GetType().Name, route.TenantId);
            return Unavailable(context);
        }
        // Plan 5 Task 4: a Closed dealer's token answers exactly as a token that does not exist.
        if (closed)
        {
            LogClosed(logger, route.TenantId);
            return NotFound();
        }

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId });
        // Keyed by the address row, so the token itself never reaches Redis.
        if (await LimitAsync(context, limiter, keys.Tenant(route.TenantId, $"rl:intake:adf:token:id:{route.InboundAddressId:N}"), PerTokenLimit) is { } byToken)
            return byToken;
        if (!IsXml(context.Request.ContentType))
            return Problems.Result(StatusCodes.Status415UnsupportedMediaType, ProblemTypes.UnsupportedMediaType,
                "The body must be application/xml or text/xml.");

        var (body, failure) = await ReadBoundedAsync(context, MaxAdfBytes);
        if (body is null)
            return BodyFailure(failure, MaxAdfBytes);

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

        // Plan 5 Task 5: closed between the status check above and intake (intake reads it again under the tenant-row lock).
        if (result.TenantClosed)
        {
            LogClosed(logger, route.TenantId);
            if (from == Route.Adf)
                return NotFound();
            EmailUnrouted.Add(1, new KeyValuePair<string, object?>("reason", "closed"));
            return TypedResults.Accepted((string?)null);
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

        // R29: the per-IP bucket counts failures only (the relay's few egress IPs carry all legitimate mail): peeked here, hit only
        // on a 401 (signature shape or HMAC) or a 400 (recipient header). Everything up to the HMAC check reads no body.
        var ipKey = keys.Global($"rl:intake:email:ip:{ClientIpKey(context.Connection.RemoteIpAddress)}");
        var byIp = await limiter.PeekAsync(ipKey, EmailPerIpLimit, ct);
        if (!byIp.Allowed)
            return RateLimited(context, byIp.RetryAfter);
        var signatures = context.Request.Headers[WebhookSignature.HeaderName];
        if (signatures.Count != 1 || !WebhookSignature.IsWellFormed(signatures[0]))
            return await FailedAsync(limiter, ipKey, InvalidSignature());
        var recipients = context.Request.Headers[RecipientHeader];
        if (recipients.Count != 1 || !IsValidRecipient(recipients[0]))
            return await FailedAsync(limiter, ipKey,
                Problems.Validation($"Exactly one {RecipientHeader} header (the envelope recipient, printable ASCII) is required."));
        var recipient = recipients[0]!;

        if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate)
            rate.MinDataRate = EmailMinBodyDataRate;
        var (body, failure) = await ReadBoundedAsync(context, MaxEmailBytes);
        if (body is null)
            return BodyFailure(failure, MaxEmailBytes);

        var key = webhooks.Value.SigningKey;
        if (!WebhookSignature.IsUsableKey(key))
            LogNoSigningKey(logger);
        if (!WebhookSignature.Verify(webhooks.Value, recipient, body, signatures[0]))
            return await FailedAsync(limiter, ipKey, InvalidSignature());

        try
        {
            var route = await routing.ResolveAsync(InboundAddressKind.Email, recipient, ct);
            string? purpose = null;
            var closed = false;
            if (route is not null)
            {
                await using var db = routing.ForTenant(route.TenantId, request);
                purpose = await InboundRouting.PurposeAsync(db, route.InboundAddressId, ct);
                // Plan 5 Task 4: a Closed dealer's lead address answers as if it did not exist (a crm address is inbound messaging's).
                closed = InboundPurposes.IsLeads(purpose) && await TenantAvailability.StatusAsync(db, ct) == TenantStatus.Closed;
            }
            if (route is null || purpose is null || closed)
            {
                EmailUnrouted.Add(1, new KeyValuePair<string, object?>("reason", closed ? "closed" : "address"));
                if (closed)
                    LogClosed(logger, route!.TenantId);
                else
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
                    // Task 12 (R35): a crm email is never answered 503 for a deterministic failure (the relay would retry it forever):
                    // unparseable mail and handler failures are stored in crm.InboundFailure and counted; transient failures (SQL
                    // transient errors, timeouts) propagate to the 503 below.
                    if (message is null || extract is null)
                        return await InboundFailures.StoreAsync(routing, request, logger, route.TenantId, ContactChannel.Email, ParseErrorReason, body);
                    var email = new InboundEmail(
                        message.From.Mailboxes.FirstOrDefault()?.Address?.Trim().ToLowerInvariant(), extract.Recipients, message.Subject,
                        extract.TextBody, message.MessageId);
                    var routed = new InboundRouteResult(route.TenantId, route.RooftopId, route.InboundAddressId, recipient.ToLowerInvariant(), InboundPurposes.Crm);
                    try
                    {
                        await handler.HandleAsync(email, routed, ct);
                    }
                    catch (InboundMessageRejectedException rejected)
                    {
                        return await InboundFailures.StoreAsync(routing, request, logger, route.TenantId, ContactChannel.Email, rejected.Reason, body);
                    }
                    catch (Exception ex) when (!InboundFailures.IsTransient(ex) && !ct.IsCancellationRequested)
                    {
                        LogParseError(logger, "crm-email-handler", ex.GetType().Name);
                        return await InboundFailures.StoreAsync(routing, request, logger, route.TenantId, ContactChannel.Email, InboundFailures.HandlerError, body);
                    }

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

    /// <summary>
    /// R30: a usable <c>X-DP-Recipient</c> value: 1-320 printable ASCII characters (0x21-0x7E; no space, control character, DEL or
    /// non-ASCII) and no comma (one recipient per post).
    /// </summary>
    internal static bool IsValidRecipient(string? recipient)
    {
        if (string.IsNullOrEmpty(recipient) || recipient.Length > MaxRecipientLength)
            return false;
        foreach (var c in recipient)
        {
            if (c <= '\u0020' || c >= '\u007f' || c == ',')
                return false;
        }
        return true;
    }

    /// <summary>
    /// N1: the body buffer's starting size, <c>min(Content-Length, 64 KiB)</c>. It grows only with bytes actually received, so a
    /// declared Content-Length never allocates up front.
    /// </summary>
    internal static int InitialBufferCapacity(long? contentLength) =>
        (int)Math.Min(contentLength ?? InitialBufferBytes, InitialBufferBytes);

    /// <summary>
    /// 64 lower-case hex characters (what ops generates for a Webhook address: 32 random bytes, final review M4), or 32 (tokens issued
    /// before that, operator-chosen).
    /// </summary>
    internal static bool IsToken(string? token) =>
        token is { Length: 32 or 64 } && token.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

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
    /// The whole body, or null with the status to answer: 413 when it is longer than <paramref name="max"/> bytes (by Content-Length
    /// up front, or while reading), 400 when it ends before its Content-Length, or Kestrel's status for a bad body (408 when the
    /// client sends slower than the minimum data rate). The buffer starts at <see cref="InitialBufferCapacity"/> and grows only with
    /// bytes received (N1: a declared length is never allocated up front); at most max + 1 bytes are ever held.
    /// </summary>
    internal static async Task<(byte[]? Body, int Failure)> ReadBoundedAsync(HttpContext context, int max)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        var declared = request.ContentLength;
        if (declared > max)
            return (null, StatusCodes.Status413PayloadTooLarge);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = max + 1L;

        try
        {
            using var buffer = new MemoryStream(InitialBufferCapacity(declared));
            var chunk = new byte[16 * 1024];
            int got;
            while ((got = await request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + got > max)
                    return (null, StatusCodes.Status413PayloadTooLarge);
                buffer.Write(chunk, 0, got);
            }
            if (declared is { } length && buffer.Length != length)
                return (null, StatusCodes.Status400BadRequest);
            // Exactly filled (a Content-Length up to 64 KiB): hand over the buffer itself, no copy.
            return (buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray(), 0);
        }
        catch (BadHttpRequestException e)
        {
            return (null, e.StatusCode);
        }
    }

    internal static IResult BodyFailure(int status, int max) => status switch
    {
        StatusCodes.Status413PayloadTooLarge => TooLarge(max),
        StatusCodes.Status400BadRequest => Problems.Validation("The body does not match its Content-Length."),
        _ => Problems.Result(status, ProblemTypes.ValidationFailed, "The request body could not be read."),
    };

    /// <summary>R29: counts a failed (unauthenticated) email webhook request against its client IP, then answers it.</summary>
    internal static async Task<IResult> FailedAsync(IRateLimiter limiter, string ipKey, IResult answer, int limit = EmailPerIpLimit)
    {
        // Not the request's token: an aborted failure still counts.
        await limiter.HitAsync(ipKey, limit, RateWindow, CancellationToken.None);
        return answer;
    }

    internal static IResult RateLimited(HttpContext context, TimeSpan retryAfter)
    {
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status429TooManyRequests, ProblemTypes.RateLimited, "Too many requests. Try again later.");
    }

    private static async Task<IResult?> LimitAsync(HttpContext context, IRateLimiter limiter, string key, int limit)
    {
        var hit = await limiter.HitAsync(key, limit, RateWindow, context.RequestAborted);
        return hit.Allowed ? null : RateLimited(context, hit.RetryAfter);
    }

    internal static IResult InvalidSignature() =>
        Problems.Result(StatusCodes.Status401Unauthorized, ProblemTypes.InvalidSignature,
            $"The {WebhookSignature.HeaderName} signature is missing or invalid.");

    private static IResult NotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The resource was not found.");

    private static IResult TooLarge(int max) =>
        Problems.Result(StatusCodes.Status413PayloadTooLarge, ProblemTypes.PayloadTooLarge, "The body is too large.",
            $"At most {max.ToString(CultureInfo.InvariantCulture)} bytes are accepted.");

    internal static IResult Unavailable(HttpContext context, string title = "The lead could not be accepted right now. Retry later.")
    {
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ServiceUnavailable, title);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Lead intake ({Source}) stored raw payload {RawPayloadId}: {Status} (duplicate {Duplicate})")]
    private static partial void LogStored(ILogger logger, string source, Guid rawPayloadId, string status, bool duplicate);

    [LoggerMessage(Level = LogLevel.Error, Message = "Lead intake failed at {Stage} ({ErrorType}), tenant {TenantId}; answered 503")]
    private static partial void LogFailed(ILogger logger, string stage, string errorType, Guid? tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lead intake ({Source}): the parser threw {ErrorType}; payload stored as rejected (parse-error)")]
    private static partial void LogParseError(ILogger logger, string source, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Inbound email recipient matched no inbound address; ignored")]
    private static partial void LogUnrouted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Lead intake for tenant {TenantId} refused: the tenant is Closed; answered as an unknown address")]
    private static partial void LogClosed(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Inbound address {InboundAddressId} has an unknown purpose; inbound email ignored")]
    private static partial void LogUnknownPurpose(ILogger logger, Guid inboundAddressId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Inbound email handed to the CRM inbound email handler")]
    private static partial void LogHandedOver(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Crm:Webhooks:SigningKey is not configured (or too short); signed webhooks are refused")]
    private static partial void LogNoSigningKey(ILogger logger);
}
