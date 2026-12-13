using System.Net;
using System.Net.Http.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management Task 1 (spec U16) on the real API host: the start-up check (outside Development, a host whose only account email sender
/// is the logging default refuses to start), the configured SendGrid sender wired by Program, and forgot-password answering alike for a
/// known and an unknown address when the provider fails.
/// </summary>
[Collection("platform")]
public sealed class AccountEmailHostTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string FakeKey = "fake-account-email-key-0000";

    private readonly List<IAsyncDisposable> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
    }

    /// <summary>Takes away the factory's capturing sender, so the host keeps what Program registered.</summary>
    private static void WithoutTestSender(IServiceCollection services) =>
        services.Remove(services.Last(d => d.ServiceType == typeof(IAccountEmailSender)));

    private ApiFactory Api(Action<IServiceCollection>? configure = null)
    {
        var api = new ApiFactory(platform) { ConfigureServices = configure };
        _hosts.Add(api);
        return api;
    }

    [Fact]
    public void A_host_outside_Development_without_a_sender_refuses_to_start()
    {
        var factory = Api(WithoutTestSender).WithWebHostBuilder(b => b.UseEnvironment("Test"));

        var e = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("No sender for account emails (invitations, password resets) outside Development", e.ToString(), StringComparison.Ordinal);
        Assert.Contains("'Account:Email:ApiKey'", e.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_outside_Development_with_the_settings_sends_through_sendgrid()
    {
        var fake = new FakeSendGrid();
        var factory = Api(services =>
        {
            WithoutTestSender(services);
            services.UseFakeProviders(twilio: null, sendGrid: fake);
        }).WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Test");
            b.UseSetting("Account:Email:Provider", "SendGrid");
            b.UseSetting("Account:Email:FromAddress", "accounts@dealer.example");
            b.UseSetting("Account:Email:ApiKey", FakeKey);
        });
        factory.CreateClient().Dispose();

        var sender = factory.Services.GetRequiredService<IAccountEmailSender>();
        Assert.IsType<SendGridAccountEmailSender>(sender);
        await sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, "pat.lee@example.com", "https://app.dealer.example/account/accept-invite?token=FAKE"), CancellationToken.None);

        var request = Assert.Single(fake.Requests);
        Assert.Equal("Bearer " + FakeKey, request.Authorization);
    }

    [Fact]
    public void A_bad_account_email_setting_refuses_to_start_in_every_environment()
    {
        var factory = Api().WithWebHostBuilder(b =>
        {
            b.UseSetting("Account:Email:Provider", "SendGrid");
            b.UseSetting("Account:Email:FromAddress", "accounts@dealer.example");
        });

        var e = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("'Account:Email:ApiKey'", e.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A provider that refuses every message, as <see cref="SendGridAccountEmailSender"/> does when SendGrid is down.</summary>
    private sealed class FailingSender : IAccountEmailSender
    {
        public int Calls;

        public Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromException(new AccountEmailSendException("sendgrid-http-503"));
        }
    }

    [Fact]
    public async Task Forgot_password_answers_alike_for_known_and_unknown_addresses_when_the_provider_fails()
    {
        var failing = new FailingSender();
        var api = Api(services => services.AddSingleton<IAccountEmailSender>(failing));
        var (tenantId, _) = await TestData.SeedTenantAsync(platform.Sql, "Api " + Guid.NewGuid().ToString("N")[..10]);
        var user = await TestSignIn.CreateAsync(platform.Sql, api.NewClient, tenantId, api.Time);
        var client = api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(client);
        var unknownEmail = TestSignIn.NewEmail();

        var known = await client.PostAsJsonAsync("/api/account/password/forgot", new { email = user.Email });
        var unknown = await client.PostAsJsonAsync("/api/account/password/forgot", new { email = unknownEmail });

        Assert.Equal(1, failing.Calls);
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.Equal(known.Content.Headers.ContentType?.MediaType, unknown.Content.Headers.ContentType?.MediaType);

        // Logged with the exception type only: never the address.
        var line = Assert.Single(api.Logs.Entries, l => l.Message.Contains("password reset email", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(nameof(AccountEmailSendException), line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(user.Email, line.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.Null(line.Exception);
    }
}
