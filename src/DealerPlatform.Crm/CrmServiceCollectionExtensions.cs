using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Scheduling;
using DealerPlatform.Crm.Showroom;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Integration;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Crm;

/// <summary>
/// The CRM module's registrations (ruling R7): created in Plan 3 Task 3 and extended by each later task as it builds services,
/// providers and handlers. The API host calls <see cref="AddCrm"/>, the Workers host <see cref="AddCrmWorkers"/>; the API maps the
/// endpoints with <c>MapCrmEndpoints()</c> (DealerPlatform.Api, Endpoints/Crm).
/// </summary>
public static class CrmServiceCollectionExtensions
{
    /// <summary>
    /// API side. Needs what the API host already registers: the scoped <c>PlatformDbContext</c> and <c>ITenantContext</c>,
    /// <c>ITenantSettingsCache</c> (for <see cref="RooftopClock"/> and <see cref="LeadProcessor"/>), <see cref="TimeProvider"/>, logging,
    /// and <c>IFieldEncryptor</c> with <c>SensitiveFieldReader</c> (for <see cref="SensitiveDataService"/>). Also registers the scoped
    /// <see cref="IJobScheduler"/> (manual leads schedule their SLA job from the API, Task 9).
    /// </summary>
    public static IServiceCollection AddCrm(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddCrmCore();
        services.TryAddScoped<RooftopClock>();
        // Needs IFieldEncryptor and SensitiveFieldReader (the API host's PlatformServices registers both).
        services.TryAddScoped<SensitiveDataService>();
        services.AddJobScheduler();
        // Inbound SMS and crm email replies (Task 12). The IInboundEmailHandler that uses it is registered by the API host
        // (AddPublicIntake), because it needs the API's pre-tenant routing to open the routed tenant's context.
        services.TryAddSingleton<InboundMessageService>();
        // Parsing seams for public intake (Task 8): any exception they throw is stored as a parse-error rejection.
        services.TryAddSingleton<IAdfLeadParser, AdfLeadParser>();
        services.TryAddSingleton<IMimeLeadExtractor, DefaultMimeLeadExtractor>();
        // Staff API services (Task 9); each works on the request's PlatformDbContext.
        services.TryAddScoped<LeadService>();
        services.TryAddScoped<OpportunityService>();
        services.TryAddScoped<RawLeadReprocessor>();
        // Activities, timeline and tasks (Task 10).
        services.TryAddScoped<ActivityService>();
        services.TryAddScoped<TaskService>();
        // Sales processes (Task 13): configuration on the request's context.
        services.TryAddScoped<SalesProcessService>();
        // Showroom log and up queue (Task 14): on the request's context; the board reads rooftop-local days through RooftopClock.
        services.TryAddScoped<UpQueueService>();
        services.TryAddScoped<ShowroomService>();
        // Appointments (Task 15): on the request's context; schedules the reminder job through the scoped IJobScheduler.
        services.TryAddScoped<AppointmentService>();
        // Campaigns (Task 16): on the request's context; schedules the send job through the scoped IJobScheduler. The public
        // unsubscribe link (/u/{token}) opts out through the stateless UnsubscribeService on a context opened as the token's tenant.
        services.TryAddScoped<CampaignService>();
        services.TryAddSingleton<UnsubscribeService>();
        // Manager dashboard (Task 17): reads through the read-only ReportingDbContext, which the API host's PlatformServices registers.
        services.TryAddScoped<CrmDashboardQueries>();
        // Templates and outbound messages (Task 11): queueing runs on the request's context; providers are validated at startup.
        services.AddCrmMessaging(configuration);
        return services;
    }

    /// <summary>
    /// Workers side. Needs the per-message scoped <c>PlatformDbContext</c> (AddConsumerHost), <see cref="TimeProvider"/>, logging and
    /// a singleton <c>ITenantSettingsCache</c> (the Workers host registers it since Task 7, for <see cref="LeadProcessor"/>'s SLA
    /// setting). Handlers: consumer <see cref="LeadReceivedHandler"/> (<c>crm-leads</c>) and jobs <see cref="LeadSlaJobHandler"/> and
    /// <see cref="LeadReconcileJobHandler"/>; outbound messages (Task 11): consumer <see cref="MessageQueuedHandler"/> (<c>crm-messages</c>)
    /// and job <see cref="MessageSendJobHandler"/>, with the provider each send's connection selects (<see cref="IMessagingProviderResolver"/>, Plan 4 Task 6); Task 12: consumer <see cref="SystemSmsHandler"/> (<c>crm-system-sms</c>: opt-out confirmations and HELP replies) and
    /// job <see cref="RevocationAutoConvertJobHandler"/>; Task 13: job <see cref="ProcessStepJobHandler"/> (<c>crm.process.step</c>); Task 15: job <see cref="AppointmentReminderJobHandler"/> (<c>crm.appointment.reminder</c>); Task 16: job <see cref="CampaignSendJobHandler"/> (<c>crm.campaign.send</c>); Plan 4 Task 2: job <see cref="SendReaperJobHandler"/> (<c>crm.message.reap</c>); Plan 4 Task 8: job <see cref="ThirdPartyConsentKillSwitchJobHandler"/> (<c>crm.consent.third_party_check</c>; needs <see cref="KillSwitchContexts"/> from the host); Plan 4 Task 11: consumer <see cref="EmailSuppressionSyncHandler"/> (<c>crm-email-suppression</c>); Plan 4 Task 12: job <see cref="OnboardingReconcilerJobHandler"/> (<c>crm.onboarding.reconcile</c>). <see cref="RooftopClock"/> is not registered here: message sending is stateless and resolves zones from the
    /// settings snapshot (<see cref="RooftopClock.Zone"/>).
    /// </summary>
    public static IServiceCollection AddCrmWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddCrmCore();
        services.AddCrmMessaging(configuration);
        services.AddIntegrationEventHandler<LeadReceivedHandler>();
        services.AddIntegrationEventHandler<MessageQueuedHandler>();
        services.AddScheduledJobHandler<LeadSlaJobHandler>();
        services.AddScheduledJobHandler<LeadReconcileJobHandler>();
        services.AddScheduledJobHandler<MessageSendJobHandler>();
        // Plan 4 Task 2: the send reaper (messages and system texts left Sending past their lease).
        services.AddScheduledJobHandler<SendReaperJobHandler>();
        // Task 12: opt-out confirmations and HELP replies; possible-revocation auto-convert.
        services.AddIntegrationEventHandler<SystemSmsHandler>();
        services.AddScheduledJobHandler<RevocationAutoConvertJobHandler>();
        // Task 13: automated sales-process steps.
        services.AddScheduledJobHandler<ProcessStepJobHandler>();
        // Task 15: appointment reminders.
        services.AddScheduledJobHandler<AppointmentReminderJobHandler>();
        // Task 16: campaign batches (issues unsubscribe tokens: Crm:Unsubscribe is validated at the Workers' startup).
        services.TryAddSingleton(sp => CampaignSendOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddScheduledJobHandler<CampaignSendJobHandler>();
        // Plan 4 Task 8: the daily third-party consent kill switch (Crm:ThirdPartyConsent). It ends entitlements on the dp_killswitch login, so the
        // host registers KillSwitchContexts (ConnectionStrings:KillSwitch, the dp_killswitch login).
        services.TryAddSingleton(sp => ThirdPartyConsentOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddScheduledJobHandler<ThirdPartyConsentKillSwitchJobHandler>();
        // Plan 4 Task 11: a Written email opt-in lifts the provider's unsubscribe and bounce suppressions after commit (crm.email.suppression_sync).
        services.AddIntegrationEventHandler<EmailSuppressionSyncHandler>();
        // Plan 4 Task 12: the onboarding reconciler (crm.onboarding.reconcile), every 15 minutes per tenant while a step waits on the provider.
        services.AddScheduledJobHandler<OnboardingReconcilerJobHandler>();
        return services;
    }

    /// <summary>
    /// Providers (<see cref="MessagingProviders.AddMessagingProviders"/>: the Logging providers as the unkeyed defaults, the adapters registry,
    /// the kill-switch options and the sending gate, <see cref="IMessagingProviderResolver"/>, which picks each send's provider from the
    /// connection table; real adapters are registered keyed by provider), the two-phase <see cref="MessageSender"/> and <see cref="SystemSmsSender"/> with their <see cref="SendOptions"/>
    /// (<c>Crm:Sending</c>, validated when first resolved) and the stateless <see cref="MessageService"/> (needs <c>ITenantSettingsCache</c>
    /// and logging from the host).
    /// </summary>
    private static void AddCrmMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMessagingProviders(configuration);
        services.TryAddSingleton(sp => SendOptions.From(sp.GetRequiredService<IConfiguration>()));
        // Plan 4 Task 7: usage metering (at each Sent transition) and the allowance check (at claim and per campaign batch). Stateless.
        services.TryAddSingleton<UsageMeter>();
        services.TryAddSingleton<AllowanceGate>();
        services.TryAddSingleton<MessageSender>();
        services.TryAddSingleton<SystemSmsSender>();
        services.TryAddSingleton<MessageService>();
        // Plan 4 Task 9: the Twilio SMS adapter (keyed under ProviderKind.Twilio; a singleton, so HTTP goes through named clients), its
        // webhook route keys and the delivery callbacks. The send client has a 10 s timeout and NO retrying handler (a send POST is never
        // retried automatically); the lookup client (GETs) 30 s.
        // Fix round 1 (M7): no redirects followed (a redirected POST could be replayed elsewhere; Twilio never redirects the API).
        services.AddHttpClient(TwilioClient.SendClientName, c => c.Timeout = TwilioClient.SendTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpClient(TwilioClient.LookupClientName, c => c.Timeout = TwilioClient.LookupTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<TwilioClient>();
        services.TryAddSingleton<ProviderWebhookRouteService>();
        services.TryAddSingleton<DeliveryCallbackService>();
        services.TryAddSingleton<ISecretAccessGuard, AlwaysAllowSecretAccess>();
        services.AddSmsAdapter<TwilioSmsProvider>(ProviderKind.Twilio);
        // Plan 4 Task 12: onboarding provisioning (ops actions, API) and its reconciler's polls (Workers). 30 s timeout (Trust Hub and provisioning),
        // no redirects, NO retrying handler: creates are not idempotent, so the provisioning service looks objects up before creating them.
        services.AddHttpClient(TwilioProvisioningClient.ClientName, c => c.Timeout = TwilioProvisioningClient.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<TwilioProvisioningClient>();
        services.TryAddSingleton<TwilioProvisioning>();
        // Plan 4 Task 11: the SendGrid email adapter (keyed under ProviderKind.SendGrid), as Twilio's: the send client has a 10 s timeout, NO
        // retrying handler and follows no redirects; the API client (the idempotent suppression DELETEs) 30 s. The suppression sync runs from
        // the crm-email-suppression consumer (Workers).
        services.AddHttpClient(SendGridClient.SendClientName, c => c.Timeout = SendGridClient.SendTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpClient(SendGridClient.ApiClientName, c => c.Timeout = SendGridClient.ApiTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<SendGridClient>();
        services.TryAddSingleton<ISuppressionSync, SendGridSuppressionSync>();
        services.AddEmailAdapter<SendGridEmailProvider>(ProviderKind.SendGrid);
        // Plan 4 Task 13: SendGrid onboarding provisioning (ops actions, API) and the reconciler's domain validation polls (Workers), as Twilio's:
        // 30 s, no redirects, NO retrying handler. The DNS zone client (Azure DNS, managed identity) only when AzureDns:* is configured;
        // without it the subdomain action answers 503 dns-not-configured.
        services.AddHttpClient(SendGridProvisioningClient.ClientName, c => c.Timeout = SendGridProvisioningClient.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<SendGridProvisioningClient>();
        services.TryAddSingleton<SendGridProvisioning>();
        // Fix round 1 (M1): the DMARC check before a dealer's own domain goes live (spec 7.9).
        services.TryAddSingleton<IDmarcChecker, DnsClientDmarcChecker>();
        if (AzureDnsOptions.From(configuration) is { } dns)
            services.TryAddSingleton<IDnsZoneClient>(_ => new AzureDnsZoneClient(dns));
    }

    private static void AddCrmCore(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<CustomerService>();
        services.TryAddScoped<CrmReadQueries>();
        // Stateless: works on the caller's PlatformDbContext inside the caller's transaction (lead processing, Task 7).
        services.TryAddSingleton<LeadRouter>();
        // Stateless; each runs on the caller's context (Task 7). LeadProcessor needs ITenantSettingsCache and logging from the host.
        services.TryAddSingleton<LeadIntake>();
        services.TryAddSingleton<LeadProcessor>();
        // Task 13: enrollments (stateless; lead processing enrolls new leads, staff and terminal states stop them). The Task 12 stop hook
        // (customer reply, opt-out) stops automated steps through it.
        services.TryAddSingleton<EnrollmentService>();
        services.TryAddSingleton<IEnrollmentStopper, ProcessEnrollmentStopper>();
        // Task 12: possible revocations (API, inbound webhooks and the auto-convert job).
        services.TryAddSingleton<RevocationService>();
        // Task 16 (ruling R6): unsubscribe tokens, HMAC keyed by Crm:Unsubscribe:SigningKey (env or user secrets; checked at startup by
        // UnsubscribeOptions.Validate in the Api and Workers hosts). Read from the host's configuration when first resolved.
        services.TryAddSingleton(sp => new UnsubscribeTokens(UnsubscribeOptions.From(sp.GetRequiredService<IConfiguration>())));
        // Plan 4 Task 5: provider connections (stateless; on the caller's context) and the only decryptor of their secrets, in the API and the
        // Workers (used by the provider adapters and webhook verification from later tasks). The reader needs IFieldEncryptor and the host's
        // Func<Guid, PlatformDbContext> (new dp_app contexts per tenant); its decrypted-credential cache is the shared IMemoryCache.
        services.AddMemoryCache();
        services.TryAddSingleton<ProviderConnectionService>();
        services.TryAddSingleton<ConnectionSecretReader>();
        // Plan 4 Task 10: the onboarding state machine (stateless, on the caller's context; needs IFieldEncryptor for the business profile) and
        // the computed channel liveness the sending gate (Task 6) reads.
        services.TryAddSingleton<OnboardingService>();
        services.TryAddSingleton<IChannelLiveStatus, ChannelLiveStatus>();
    }
}
