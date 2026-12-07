using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints;
using DealerPlatform.Api.Endpoints.Crm;
using DealerPlatform.Api.Endpoints.Ops;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Crm;

var builder = WebApplication.CreateBuilder(args);

// JSON logs; scopes carry CorrelationId, TenantId and UserId (never PII, tokens or payloads).
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.UseUtcTimestamp = true;
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
});

// Outside Development/Test, development defaults (Redis on localhost, localhost account links) refuse to start (M1).
StartupValidation.Validate(builder.Configuration, builder.Environment);
builder.Services.AddPlatformServices(builder.Configuration);
builder.Services.AddPlatformAuth(builder.Configuration);
builder.Services.AddPlatformProblemDetails();
builder.Services.AddPlatformHealthChecks();
builder.Services.AddPlatformForwardedHeaders(builder.Configuration);
builder.Services.AddPlatformRealtime(builder.Configuration);
builder.Services.AddCrm(builder.Configuration);
builder.Services.AddPublicIntake(builder.Configuration);

var app = builder.Build();

app.UsePlatformForwardedHeaders();
app.UseMiddleware<CorrelationMiddleware>();
app.UsePlatformExceptionHandler();
app.UseRouting();
app.UsePlatformRealtime(); // hub origin check, before authentication
app.UsePlatformAuth();

app.MapPlatformHealthChecks();
app.MapAccountEndpoints();
app.MapMeEndpoints();
app.MapOpsEndpoints();
app.MapOpsSettingsEndpoints();
app.MapOpsConnectionEndpoints();
app.MapOpsThirdPartyConsentEndpoints();
app.MapOpsOnboardingEndpoints();
app.MapCrmEndpoints();
app.MapSettingsEndpoints();
app.MapPlatformRealtime();

app.Run();
