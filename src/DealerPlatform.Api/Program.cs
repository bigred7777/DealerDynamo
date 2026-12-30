using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Chat;
using DealerPlatform.Api.Endpoints;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Api.Endpoints.Chat;
using DealerPlatform.Api.Endpoints.Crm;
using DealerPlatform.Api.Endpoints.Ops;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Crm;
using DealerPlatform.Security.People;
using DealerPlatform.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

// JSON logs; scopes carry CorrelationId, TenantId and UserId (never PII, tokens or payloads).
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.UseUtcTimestamp = true;
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
});
// Plan 4 Task 15: ASP.NET Core's request log carries the raw path (webhook route keys, intake and unsubscribe tokens) and scopes it into every
// line of the request; it stays off whatever the configuration says. RequestLoggingMiddleware logs requests with those segments redacted.
RequestLoggingMiddleware.DisableRawRequestPathLogging(builder.Logging);
// Plan 5 Task 1: OpenTelemetry (exported only when OTEL_EXPORTER_OTLP_ENDPOINT is set, as the Aspire AppHost does) and service discovery.
// After the logging setup above, which clears the providers; the raw-path filters apply to the OpenTelemetry log provider too.
builder.AddServiceDefaults();

// Outside Development/Test, development defaults (Redis on localhost, localhost account links) refuse to start (M1).
StartupValidation.Validate(builder.Configuration, builder.Environment);
builder.Services.AddPlatformServices(builder.Configuration);
builder.Services.AddPlatformAuth(builder.Configuration);
// User management Task 1 (U16): account emails through the platform's own SendGrid account when Account:Email:* is set.
builder.Services.AddAccountEmail(builder.Configuration);
// Fix round 1: forgot-password sends through a background queue, so its answer never waits on the provider.
builder.Services.AddAccountEmailQueue();
// User management Task 2: invitation emails (staff console and People) are created and sent through one service.
builder.Services.AddSingleton<InvitationSender>();
// User management Task 3: the People writes' hourly invitation limit and their cache evictions after a change.
builder.Services.AddSingleton<PeopleInvitationLimit>();
builder.Services.AddSingleton<PeopleCacheEvictions>();
// Account recovery Task 1: the two-factor reset limit (dealer and staff together) and the security notice emails.
builder.Services.AddSingleton<PeopleResetLimit>();
builder.Services.AddSingleton<SecurityNotices>();
// Plan 7 Task 11: in Development only, account emails go to the folder the AppHost names (for the local end-to-end tests).
builder.Services.AddDevelopmentMailFolder(builder.Configuration, builder.Environment);
builder.Services.AddPlatformProblemDetails();
builder.Services.AddPlatformHealthChecks();
builder.Services.AddPlatformForwardedHeaders(builder.Configuration);
builder.Services.AddPlatformRealtime(builder.Configuration);
builder.Services.AddCrm(builder.Configuration);
// Chat plan Task 2: conversations for dealership users (/api/chat).
builder.Services.AddChat();
builder.Services.AddPublicIntake(builder.Configuration);
// Plan 5 Task 12: the OpenAPI document of the console and admin API, in Development and Test only (not registered elsewhere).
builder.Services.AddPlatformOpenApi(builder.Environment);

var app = builder.Build();

// User management Task 1 (U16): outside Development, invitations and password resets must have a real sender (or a test host's double).
AccountEmailSetup.EnsureSender(app.Services, app.Environment);

app.UsePlatformForwardedHeaders();
app.UseMiddleware<CorrelationMiddleware>();
app.UseMiddleware<RequestLoggingMiddleware>(); // inside the correlation scope; secret path segments redacted
app.UsePlatformExceptionHandler();
app.UseMiddleware<SchemaGateMiddleware>(); // 503 to everything but the health routes until the database's schema is verified
app.UseRouting();
// Plan 6 Task 1: the web app's files and index.html fallback (GET/HEAD, no endpoint matched, not a reserved prefix), answered before
// authentication so they are anonymous and touch no cookie; nosniff on every response.
app.UsePlatformSpa();
app.UsePlatformRealtime(); // hub origin check, before authentication
app.UsePlatformAuth();

app.MapPlatformHealthChecks();
app.MapAccountEndpoints();
app.MapMeEndpoints();
app.MapOpsEndpoints();
app.MapOpsSettingsEndpoints();
app.MapOpsConnectionEndpoints();
app.MapOpsThirdPartyConsentEndpoints();
app.MapOpsLeadSourceEndpoints();
app.MapOpsOnboardingEndpoints();
app.MapOpsAdoptionEndpoints();
app.MapOpsImpersonationEndpoints();
app.MapOpsTenantListEndpoints();
app.MapOpsChatEndpoints();
app.MapOpsPeopleEndpoints();
app.MapCrmEndpoints();
app.MapSettingsEndpoints();
app.MapAdminEndpoints();
app.MapChatEndpoints();
app.MapPlatformRealtime();
app.MapPlatformOpenApi(); // GET /openapi/v1.json: Development and Test only; anonymous, no tenant resolution

var schema = app.Services.GetRequiredService<SchemaGate>();
app.Run();
// A database that answered only after the start and turned out to lack migrations stopped the host: not a normal end.
return schema.State == SchemaState.Refused ? 1 : 0;
