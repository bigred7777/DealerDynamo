using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Testing.Api.FakeProviders;

/// <summary>
/// Plan 4 Task 15: puts <see cref="FakeTwilio"/> and <see cref="FakeSendGrid"/> behind a host's own named provider HttpClients (the primary
/// handler of each client the CRM registers), so everything else about the clients stays as the host built it: names, timeouts, no retrying
/// handler. Register after the host's own services (ConfigureTestServices, or after <c>WorkersHost.CreateBuilder</c>): the last primary handler
/// configured wins. No live calls.
/// </summary>
public static class FakeProviderClients
{
    /// <summary>The CRM's Twilio clients (sends, lookups, provisioning).</summary>
    public static readonly string[] TwilioClientNames = [TwilioClient.SendClientName, TwilioClient.LookupClientName, TwilioProvisioningClient.ClientName];

    /// <summary>The CRM's SendGrid clients (sends, suppression API, provisioning).</summary>
    public static readonly string[] SendGridClientNames = [SendGridClient.SendClientName, SendGridClient.ApiClientName, SendGridProvisioningClient.ClientName];

    public static IServiceCollection UseFakeProviders(this IServiceCollection services, FakeTwilio? twilio, FakeSendGrid? sendGrid)
    {
        if (twilio is not null)
        {
            foreach (var name in TwilioClientNames)
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new Forwarding(twilio));
        }

        if (sendGrid is not null)
        {
            foreach (var name in SendGridClientNames)
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new Forwarding(sendGrid));
        }

        return services;
    }

    /// <summary>Hands requests to a shared fake; the client factory may dispose this wrapper when it rotates handlers, never the fake.</summary>
    private sealed class Forwarding(HttpMessageHandler fake) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(fake, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _invoker.SendAsync(request, cancellationToken);
    }
}
