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
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Task Called => _called.Task;

        public Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            _called.TrySetResult();
            return Task.FromException(new AccountEmailSendException("sendgrid-http-503"));
        }
    }

    /// <summary>A provider that does not answer until the test releases it.</summary>
    private sealed class BlockedSender : IAccountEmailSender
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CapturingAccountEmailSender Delivered { get; } = new();

        public async Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            await Release.Task;
            await Delivered.SendAsync(email, ct);
        }
    }

    private async Task<(ApiFactory Api, SignedInUser User, HttpClient Client)> ForgotSetupAsync(IAccountEmailSender sender)
    {
        var api = Api(services => services.AddSingleton(sender));
        var (tenantId, _) = await TestData.SeedTenantAsync(platform.Sql, "Api " + Guid.NewGuid().ToString("N")[..10]);
        var user = await TestSignIn.CreateAsync(platform.Sql, api.NewClient, tenantId, api.Time);
        var client = api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(client);
        return (api, user, client);
    }

    [Fact]
    public async Task Forgot_password_answers_alike_for_known_and_unknown_addresses_when_the_provider_fails()
    {
        var failing = new FailingSender();
        var (_, user, client) = await ForgotSetupAsync(failing);
        var unknownEmail = TestSignIn.NewEmail();

        var known = await client.PostAsJsonAsync("/api/account/password/forgot", new { email = user.Email });
        var unknown = await client.PostAsJsonAsync("/api/account/password/forgot", new { email = unknownEmail });

        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.Equal(known.Content.Headers.ContentType?.MediaType, unknown.Content.Headers.ContentType?.MediaType);
        await failing.Called.WaitAsync(TimeSpan.FromSeconds(30)); // hang guard only
        Assert.Equal(1, failing.Calls);
    }

    [Fact]
    public async Task Forgot_password_answers_an_existing_address_without_waiting_for_the_provider()
    {
        var blocked = new BlockedSender();
        var (api, user, client) = await ForgotSetupAsync(blocked);

        // The provider has not answered (and will not until released), yet the 202 comes. The timeout only guards against a hung test.
        var response = await client.PostAsJsonAsync("/api/account/password/forgot", new { email = user.Email }).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(blocked.Delivered.Sent);

        // Once the provider answers, the email still goes.
        blocked.Release.SetResult();
        var sent = await blocked.Delivered.WaitForAsync(AccountEmailKind.PasswordReset, user.Email);
        Assert.Contains("token=", sent.Link, StringComparison.Ordinal);
        Assert.DoesNotContain(api.Logs.Entries, l => l.AllText.Contains(sent.Link!, StringComparison.Ordinal));
    }
}
