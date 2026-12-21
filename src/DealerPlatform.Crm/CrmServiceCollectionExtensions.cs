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
using DealerPlatform.Crm.Tenancy;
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
    /// <c>ITenantSettingsCache</c> (for <see cref="RooftopClock"/>, <see cref="LeadProcessor"/> and <see cref="ITenantAvailability"/>), <see cref="TimeProvider"/>, logging,
    /// and <c>IFieldEncryptor</c> with <c>SensitiveFieldReader</c> (for <see cref="SensitiveDataService"/>), and the singleton
    /// <c>PeopleDirectory</c> (<c>AddPeopleDirectory</c>: people's names for <see cref="UpQueueService"/>, <see cref="ShowroomService"/>,
    /// <see cref="CrmDashboardQueries"/>, <see cref="MessageService"/> and <see cref="CrmPeopleNames"/>, people data encryption Task 5). Also registers the scoped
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
        // People's names in CRM list and detail rows (CRM daily work Task 3): one directory read per answer, "Name unavailable" while the
        // key-encryption key cannot be reached. The dashboard keeps reading the directory itself (503 during an outage).
        services.TryAddSingleton<ICrmPeopleNames, CrmPeopleNames>();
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
    /// job <see cref="RevocationAutoConvertJobHandler"/>; Task 13: job <see cref="ProcessStepJobHandler"/> (<c>crm.process.step</c>); Task 15: job <see cref="AppointmentReminderJobHandler"/> (<c>crm.appointment.reminder</c>); Task 16: job <see cref="CampaignSendJobHandler"/> (<c>crm.campaign.send</c>); Plan 4 Task 2: job <see cref="SendReaperJobHandler"/> (<c>crm.message.reap</c>); Plan 4 Task 8: job <see cref="ThirdPartyConsentKillSwitchJobHandler"/> (<c>crm.consent.third_party_check</c>; needs <see cref="KillSwitchContexts"/> from the host); Plan 4 Task 11: consumer <see cref="EmailSuppressionSyncHandler"/> (<c>crm-email-suppression</c>); user decision 5: consumer <see cref="EmailBounceClearHandler"/> (<c>crm-email-bounce-clear</c>); Plan 4 Task 12: job <see cref="OnboardingReconcilerJobHandler"/> (<c>crm.onboarding.reconcile</c>); Plan 5 Task 4: job <see cref="HeldLeadReleaseJobHandler"/> (<c>crm.lead.release_held</c>). <see cref="RooftopClock"/> is not registered here: message sending is stateless and resolves zones from the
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
        services.AddScheduledJobHandler<HeldLeadReleaseJobHandler>();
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
        // User decision 5 (review fix round 1, I2): a staff clear of an undeliverable address lifts only the provider's bounce suppression.
        services.AddIntegrationEventHandler<EmailBounceClearHandler>();
        // Plan 4 Task 12: the onboarding reconciler (crm.onboarding.reconcile), every 15 minutes per tenant while a step waits on the provider.
        services.AddScheduledJobHandler<OnboardingReconcilerJobHandler>();
        return services;
    }

    /// <summary>
    /// Providers (<see cref="MessagingProviders.AddMessagingProviders"/>: the Logging providers as the unkeyed defaults, the adapters registry,
    /// the kill-switch options and the sending gate, <see cref="IMessagingProviderResolver"/>, which picks each send's provider from the
    /// connection table; real adapters are registered keyed by provider), the two-phase <see cref="MessageSender"/> and <see cref="SystemSmsSender"/> with their <see cref="SendOptions"/>
    /// (<c>Crm:Sending</c>, validated when first resolved) and the stateless <see cref="MessageService"/> (needs <c>ITenantSettingsCache</c>,
    /// the <c>PeopleDirectory</c> (<c>AddPeopleDirectory</c>, registered by both hosts) and logging from the host).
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
        // Plan 4 Task 9: the Twilio SMS adapter (keyed under ProviderKind.Twilio; a singleton, so HTTP goes through the named clients of
        // AddProviderHttpClients), its webhook route keys and the delivery callbacks.
        services.AddProviderHttpClients();
        services.TryAddSingleton<ProviderWebhookRouteService>();
        services.TryAddSingleton<DeliveryCallbackService>();
        services.TryAddSingleton<ISecretAccessGuard, AlwaysAllowSecretAccess>();
        services.AddSmsAdapter<TwilioSmsProvider>(ProviderKind.Twilio);
        // Plan 4 Task 12: onboarding provisioning (ops actions, API) and its reconciler's polls (Workers).
        services.TryAddSingleton<TwilioProvisioning>();
        // Plan 5 Task 8: bring-your-own Twilio (adopts a dealer-owned account's existing messaging service and numbers; ops actions, API).
        services.TryAddSingleton<TwilioAdoption>();
        // Plan 4 Task 11: the SendGrid email adapter (keyed under ProviderKind.SendGrid). The suppression sync runs from the crm-email-suppression
        // consumer (Workers).
        services.TryAddSingleton<ISuppressionSync, SendGridSuppressionSync>();
        services.AddEmailAdapter<SendGridEmailProvider>(ProviderKind.SendGrid);
        // Plan 4 Task 13: SendGrid onboarding provisioning (ops actions, API) and the reconciler's domain validation polls (Workers). The DNS zone
        // client (Azure DNS, managed identity) only when AzureDns:* is configured; without it the subdomain action answers 503 dns-not-configured.
        services.TryAddSingleton<SendGridProvisioning>();
        services.TryAddSingleton<SendGridAdoption>();
        // Fix round 1 (M1): the DMARC check before a dealer's own domain goes live (spec 7.9).
        services.TryAddSingleton<IDmarcChecker, DnsClientDmarcChecker>();
        if (AzureDnsOptions.From(configuration) is { } dns)
            services.TryAddSingleton<IDnsZoneClient>(_ => new AzureDnsZoneClient(dns));
    }

    /// <summary>
    /// The provider HTTP clients (Plan 4 Tasks 9, 11-13; global constraints), one named client each, and the singletons that use them
    /// (<see cref="TwilioClient"/>, <see cref="TwilioProvisioningClient"/>, <see cref="SendGridClient"/>, <see cref="SendGridProvisioningClient"/>):
    /// <list type="bullet">
    /// <item>sends (<see cref="TwilioClient.SendClientName"/>, <see cref="SendGridClient.SendClientName"/>): 10 s, and NO retrying handler: a send
    /// POST is never retried automatically (an unknown outcome is the send path's business, never resent);</item>
    /// <item>lookups and the idempotent suppression DELETEs (<see cref="TwilioClient.LookupClientName"/>, <see cref="SendGridClient.ApiClientName"/>):
    /// 30 s; their callers may retry;</item>
    /// <item>provisioning (<see cref="TwilioProvisioningClient.ClientName"/>, <see cref="SendGridProvisioningClient.ClientName"/>): 30 s, no retrying
    /// handler (creates are not idempotent: the provisioning services look objects up before creating them).</item>
    /// </list>
    /// None logs its requests (final fix wave F3: the default handler logs each URI, which can carry a customer's address).
    /// No client follows redirects (fix round 1, M7: a redirected POST could be replayed elsewhere; the providers never redirect their APIs), and
    /// base URLs are fixed per region enum in the clients themselves. Used by both hosts and by the live smoke tests.
    /// </summary>
    public static IServiceCollection AddProviderHttpClients(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (var (name, timeout) in new[]
                 {
                     (TwilioClient.SendClientName, TwilioClient.SendTimeout), (TwilioClient.LookupClientName, TwilioClient.LookupTimeout),
                     (TwilioProvisioningClient.ClientName, TwilioProvisioningClient.Timeout),
                     (SendGridClient.SendClientName, SendGridClient.SendTimeout), (SendGridClient.ApiClientName, SendGridClient.ApiTimeout),
                     (SendGridProvisioningClient.ClientName, SendGridProvisioningClient.Timeout),
                 })
        {
            // Final fix wave (F3): no IHttpClientFactory request logging: its Information lines carry the request URI, and a suppression
            // DELETE or a Twilio lookup puts a customer's address or number in the path or query.
            services.AddHttpClient(name, c => c.Timeout = timeout)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
                .RemoveAllLoggers();
        }

        services.TryAddSingleton<TwilioClient>();
        services.TryAddSingleton<TwilioProvisioningClient>();
        services.TryAddSingleton<SendGridClient>();
        services.TryAddSingleton<SendGridProvisioningClient>();
        return services;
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
        // Tenant availability (Plan 5 Task 2; final review C5: registered in both hosts, each has ITenantSettingsCache): cached, for website
        // serving. The uncached read for the send, lead and inbound gates is the static TenantAvailability.StatusAsync.
        services.TryAddSingleton<ITenantAvailability, TenantAvailabilityService>();
        // Task 13: enrollments (stateless; lead processing enrolls new leads, staff and terminal states stop them). The Task 12 stop hook
        // (customer reply, opt-out) stops automated steps through it.
        services.TryAddSingleton<EnrollmentService>();
        services.TryAddSingleton<IEnrollmentStopper, ProcessEnrollmentStopper>();
        // Task 12: possible revocations (API, inbound webhooks and the auto-convert job).
        services.TryAddSingleton<RevocationService>();
        // Inbound SMS and crm email replies (Task 12). The IInboundEmailHandler that uses it is registered by the API host
        // (AddPublicIntake), because it needs the API's pre-tenant routing to open the routed tenant's context. Plan 5 Task 5: the
        // Workers' crm-leads consumer uses it too, to attach a message held while the dealer was suspended once its lead is released.
        services.TryAddSingleton<InboundMessageService>();
        // Task 16 (ruling R6): unsubscribe tokens, HMAC keyed by Crm:Unsubscribe:SigningKey (env or user secrets; checked at startup by
        // UnsubscribeOptions.Validate in the Api and Workers hosts). Read from the host's configuration when first resolved.
        services.TryAddSingleton(sp => new UnsubscribeTokens(UnsubscribeOptions.From(sp.GetRequiredService<IConfiguration>())));
        // Plan 4 Task 5: provider connections (stateless; on the caller's context) and the only decryptor of their secrets, in the API and the
        // Workers (used by the provider adapters and webhook verification from later tasks). The reader needs IFieldEncryptor and the host's
        // Func<Guid, PlatformDbContext> (new dp_app contexts per tenant); its decrypted-credential cache is the shared IMemoryCache.
        services.AddMemoryCache();
        services.TryAddSingleton<ProviderConnectionService>();
        // Plan 5 Task 7: verifies a dealer's own provider keys before they are stored (over the provisioning clients of AddProviderHttpClients,
        // which both hosts register through AddCrmMessaging).
        services.TryAddSingleton<ProviderKeyVerifier>();
        services.TryAddSingleton<ConnectionSecretReader>();
        // Plan 4 Task 10: the onboarding state machine (stateless, on the caller's context; needs IFieldEncryptor for the business profile) and
        // the computed channel liveness the sending gate (Task 6) reads.
        services.TryAddSingleton<OnboardingService>();
        services.TryAddSingleton<IChannelLiveStatus, ChannelLiveStatus>();
    }
}
