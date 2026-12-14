using System.Net;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Identity;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management Task 1 (spec U16): the production sender of account emails (invitations, password resets) through the platform's own
/// SendGrid account, its settings (<c>Account:Email:*</c>) and the start-up check. Against a fake SendGrid only: no live calls, no real waits.
/// The key and the link (which carries a token) never reach a log or an exception message.
/// </summary>
public sealed class AccountEmailSenderTests
{
    // Obviously fake (public repository): never a realistic provider key.
    private const string FakeKey = "fake-account-email-key-0000";
    private const string Recipient = "pat.lee@example.com";
    private const string Link = "https://app.dealer.example/account/accept-invite?email=pat.lee%40example.com&token=FAKE-TOKEN-a1b2c3d4";

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static readonly Dictionary<string, string?> Valid = new()
    {
        [AccountEmailOptions.ProviderKey] = "SendGrid",
        [AccountEmailOptions.FromAddressKey] = "accounts@dealer.example",
        [AccountEmailOptions.FromNameKey] = "DealerDynamo Accounts",
        [AccountEmailOptions.ApiKeyKey] = FakeKey,
    };

    private static IConfiguration Config(Dictionary<string, string?> values, string? key = null, string? value = null)
    {
        var copy = new Dictionary<string, string?>(values);
        if (key is not null) copy[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(copy).Build();
    }

    private static AccountEmailOptions Options(string? key = null, string? value = null) =>
        AccountEmailOptions.From(Config(Valid, key, value)) ?? throw new InvalidOperationException("expected settings");

    private static (SendGridAccountEmailSender Sender, CapturingLoggerProvider Logs) Sender(HttpMessageHandler handler, AccountEmailOptions? options = null)
    {
        var logs = new CapturingLoggerProvider();
        var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var sender = new SendGridAccountEmailSender(new SendGridClient(new HandlerFactory(handler)), options ?? Options(),
            factory.CreateLogger<SendGridAccountEmailSender>());
        return (sender, logs);
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>Throws what an HttpClient throws for its own timeout (a cancellation wrapping a TimeoutException), without waiting.</summary>
    private sealed class Throwing(Func<Exception> exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception());
    }

    private static void AssertNothingLeaked(CapturingLoggerProvider logs, Exception? thrown = null)
    {
        var text = string.Join("\n", logs.Entries.Select(e => e.AllText + " " + string.Join(" ", e.Values.Select(v => v.Key + "=" + v.Value)))) + "\n" + thrown;
        Assert.DoesNotContain(FakeKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKE-TOKEN", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Link, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Recipient, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pat.lee", text, StringComparison.OrdinalIgnoreCase);
        // People data encryption, Task 2 (spec E8): not even the recipient's mail domain.
        Assert.DoesNotContain("example.com", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fake error text", text, StringComparison.Ordinal);
    }

    // ---- sending ----

    public static TheoryData<AccountEmailKind, string> Subjects => new()
    {
        { AccountEmailKind.Invite, "You're invited to DealerDynamo" },
        { AccountEmailKind.PasswordReset, "Reset your DealerDynamo password" },
        { AccountEmailKind.EmailConfirmation, "Confirm your email address for DealerDynamo" },
    };

    public static TheoryData<SecurityNoticeKind, string, string> Notices => new()
    {
        { SecurityNoticeKind.TwoFactorReset, "Your DealerDynamo two-factor sign-in was reset", "and you are being signed out everywhere." },
        { SecurityNoticeKind.MadeAdministrator, "You are now an administrator on DealerDynamo", "Nothing else about your account has changed." },
    };

    [Fact]
    public void Every_kind_but_a_security_notice_needs_a_link_and_a_security_notice_carries_none()
    {
        foreach (var kind in new[] { AccountEmailKind.Invite, AccountEmailKind.PasswordReset, AccountEmailKind.EmailConfirmation })
        {
            Assert.ThrowsAny<ArgumentException>(() => new AccountEmail(kind, Recipient, null!));
            Assert.ThrowsAny<ArgumentException>(() => new AccountEmail(kind, Recipient, " "));
            Assert.Equal(Link, new AccountEmail(kind, Recipient, Link).Link);
        }
        // A security notice is made only without a link, and only as one of the known notices.
        Assert.ThrowsAny<ArgumentException>(() => new AccountEmail(AccountEmailKind.SecurityNotice, Recipient, Link));
        Assert.ThrowsAny<ArgumentException>(() => AccountEmail.ForSecurityNotice((SecurityNoticeKind)42, Recipient));
        Assert.ThrowsAny<ArgumentException>(() => AccountEmail.ForSecurityNotice(SecurityNoticeKind.TwoFactorReset, ""));
        var notice = AccountEmail.ForSecurityNotice(SecurityNoticeKind.TwoFactorReset, Recipient);
        Assert.Equal((AccountEmailKind.SecurityNotice, (string?)null, SecurityNoticeKind.TwoFactorReset), (notice.Kind, notice.Link, notice.Notice!.Value));
        // Printing names the kind and the notice, never the address.
        Assert.Equal("AccountEmail { Kind = SecurityNotice, Notice = TwoFactorReset }", notice.ToString());
    }

    [Theory]
    [MemberData(nameof(Notices))]
    public async Task Sends_each_security_notice_with_no_link_naming_nobody(SecurityNoticeKind kind, string subject, string reassurance)
    {
        var fake = new FakeSendGrid();
        var (sender, logs) = Sender(fake);

        await sender.SendAsync(AccountEmail.ForSecurityNotice(kind, Recipient), CancellationToken.None);

        using var json = JsonDocument.Parse(Assert.Single(fake.Requests).Body);
        var root = json.RootElement;
        Assert.Equal(Recipient, Assert.Single(Assert.Single(root.GetProperty("personalizations").EnumerateArray()).GetProperty("to").EnumerateArray())
            .GetProperty("email").GetString());
        Assert.Equal(subject, root.GetProperty("subject").GetString());
        var content = root.GetProperty("content").EnumerateArray().Select(c => c.GetProperty("value").GetString()!).ToList();
        Assert.Equal(2, content.Count);
        foreach (var body in content)
        {
            var plain = WebUtility.HtmlDecode(body);
            Assert.Contains(reassurance, plain, StringComparison.Ordinal);
            Assert.Contains("If you did not expect this, contact your dealership's administrator or DealerDynamo straight away.", plain, StringComparison.Ordinal);
            // No link of any kind, nobody named.
            Assert.DoesNotContain("http", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<a", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("open this link", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("staff", body, StringComparison.OrdinalIgnoreCase);
            // Sessions end within a minute, not at once (fix round 1, M3).
            Assert.DoesNotContain("have been signed out", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain('—', body);
        }
        AssertNothingLeaked(logs);
    }

    [Theory]
    [MemberData(nameof(Subjects))]
    public async Task Sends_the_recipient_subject_and_link_for_each_kind(AccountEmailKind kind, string subject)
    {
        var fake = new FakeSendGrid();
        var (sender, logs) = Sender(fake);

        await sender.SendAsync(new AccountEmail(kind, Recipient, Link), CancellationToken.None);

        var request = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri("https://api.sendgrid.com/v3/mail/send"), request.Uri);
        Assert.Equal("Bearer " + FakeKey, request.Authorization);
        Assert.Null(request.OnBehalfOf);
        using var json = JsonDocument.Parse(request.Body);
        var root = json.RootElement;
        var to = Assert.Single(Assert.Single(root.GetProperty("personalizations").EnumerateArray()).GetProperty("to").EnumerateArray());
        Assert.Equal(Recipient, to.GetProperty("email").GetString());
        Assert.Equal("accounts@dealer.example", root.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal("DealerDynamo Accounts", root.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal(subject, root.GetProperty("subject").GetString());

        // Plain text first, then HTML (SendGrid's required order); both carry the link (HTML-encoded in the HTML part).
        var content = root.GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(["text/plain", "text/html"], content.Select(c => c.GetProperty("type").GetString()));
        Assert.Contains(Link, content[0].GetProperty("value").GetString(), StringComparison.Ordinal);
        var html = content[1].GetProperty("value").GetString()!;
        Assert.Contains($"href=\"{WebUtility.HtmlEncode(Link)}\"", html, StringComparison.Ordinal);

        // The link is never rewritten through the provider's click tracker (it carries a token).
        var tracking = root.GetProperty("tracking_settings");
        Assert.False(tracking.GetProperty("click_tracking").GetProperty("enable").GetBoolean());
        Assert.False(tracking.GetProperty("click_tracking").GetProperty("enable_text").GetBoolean());
        Assert.False(tracking.GetProperty("open_tracking").GetProperty("enable").GetBoolean());
        // Fix round 1: nothing added to the message either (no unsubscribe footer, no analytics parameters on the link).
        Assert.False(tracking.GetProperty("subscription_tracking").GetProperty("enable").GetBoolean());
        Assert.False(tracking.GetProperty("ganalytics").GetProperty("enable").GetBoolean());

        // No em dashes in the platform's wording.
        Assert.DoesNotContain('—', request.Body);
        AssertNothingLeaked(logs);
    }

    [Fact]
    public async Task The_invitation_says_how_long_the_link_works_and_the_reset_does_not()
    {
        var fake = new FakeSendGrid();
        var (sender, _) = Sender(fake);

        await sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, Recipient, Link), CancellationToken.None);
        await sender.SendAsync(new AccountEmail(AccountEmailKind.PasswordReset, Recipient, Link), CancellationToken.None);

        var bodies = fake.Requests.Select(r => r.Body).ToList();
        Assert.Contains($"{IdentityInvite.Lifetime.Days} days", bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("days", bodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("hours", bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_eu_region_and_the_default_from_name()
    {
        var fake = new FakeSendGrid();
        var options = AccountEmailOptions.From(Config(Valid, AccountEmailOptions.RegionKey, "eu"))!;
        var noName = AccountEmailOptions.From(Config(Valid, AccountEmailOptions.FromNameKey, null))!;

        await Sender(fake, options).Sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, Recipient, Link), CancellationToken.None);
        await Sender(fake, noName).Sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, Recipient, Link), CancellationToken.None);

        var requests = fake.Requests.ToList();
        Assert.Equal(new Uri("https://api.eu.sendgrid.com/v3/mail/send"), requests[0].Uri);
        Assert.Equal(new Uri("https://api.sendgrid.com/v3/mail/send"), requests[1].Uri);
        using var json = JsonDocument.Parse(requests[1].Body);
        Assert.Equal(AccountEmailOptions.DefaultFromName, json.RootElement.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal("DealerDynamo", AccountEmailOptions.DefaultFromName);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task Any_2xx_is_sent(HttpStatusCode status)
    {
        var fake = new FakeSendGrid { Respond = _ => new HttpResponseMessage(status) };
        var (sender, logs) = Sender(fake);

        await sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, Recipient, Link), CancellationToken.None);

        Assert.Single(fake.Requests);
        AssertNothingLeaked(logs);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "sendgrid-http-400")]
    [InlineData(HttpStatusCode.Unauthorized, "sendgrid-http-401")]
    [InlineData(HttpStatusCode.Forbidden, "sendgrid-http-403")]
    [InlineData(HttpStatusCode.TooManyRequests, "sendgrid-http-429")]
    [InlineData(HttpStatusCode.InternalServerError, "sendgrid-http-500")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "sendgrid-http-503")]
    [InlineData(HttpStatusCode.Found, "sendgrid-http-302")]
    public async Task A_refusal_is_a_failure_with_a_code(HttpStatusCode status, string code)
    {
        var fake = new FakeSendGrid { Respond = _ => FakeSendGrid.Error(status) };
        var (sender, logs) = Sender(fake);

        var e = await Assert.ThrowsAsync<AccountEmailSendException>(() =>
            sender.SendAsync(new AccountEmail(AccountEmailKind.PasswordReset, Recipient, Link), CancellationToken.None));

        Assert.Equal(code, e.Code);
        Assert.Contains(code, e.Message, StringComparison.Ordinal);
        Assert.Null(e.InnerException);
        Assert.Contains(logs.Entries, l => l.Level == LogLevel.Warning && l.Message.Contains(code, StringComparison.Ordinal));
        AssertNothingLeaked(logs, e);
    }

    public static TheoryData<string, string> TransportFailures => new()
    {
        { "timeout", "sendgrid-timeout" },
        { "connect", "sendgrid-connect-failed" },
        { "reset", "sendgrid-no-response" },
        { "io", "sendgrid-no-response" },
    };

    private static Exception Failure(string name) => name switch
    {
        // HttpClient's own timeout: a TaskCanceledException (an OperationCanceledException) wrapping a TimeoutException.
        "timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 10 seconds elapsing.",
            new TimeoutException("A task was canceled.")),
        "connect" => new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (api.sendgrid.com:443)"),
        "reset" => new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely."),
        "io" => new IOException("Unable to read data from the transport connection."),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(TransportFailures))]
    public async Task A_timeout_or_transport_failure_is_a_failure_the_callers_catch(string failure, string code)
    {
        var (sender, logs) = Sender(new Throwing(() => Failure(failure)));

        var e = await Assert.ThrowsAsync<AccountEmailSendException>(() =>
            sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, Recipient, Link), CancellationToken.None));

        // Not an OperationCanceledException: the Ops callers catch everything but that.
        Assert.IsNotAssignableFrom<OperationCanceledException>(e);
        Assert.Equal(code, e.Code);
        Assert.Null(e.InnerException);
        AssertNothingLeaked(logs, e);
    }

    [Fact]
    public async Task The_callers_own_cancellation_propagates()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var (sender, _) = Sender(new Throwing(() => new TaskCanceledException("cancelled", null, cancelled.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, Recipient, Link), cancelled.Token));
    }

    [Fact]
    public void The_options_never_print_the_key()
    {
        var options = Options();
        Assert.DoesNotContain(FakeKey, options.ToString(), StringComparison.Ordinal);
    }

    // ---- settings ----

    [Fact]
    public void Without_a_provider_there_are_no_settings()
    {
        Assert.Null(AccountEmailOptions.From(Config([])));
        // The other settings alone choose nothing.
        Assert.Null(AccountEmailOptions.From(Config(Valid, AccountEmailOptions.ProviderKey, null)));
    }

    [Theory]
    [InlineData("SendGrid")]
    [InlineData("sendgrid")]
    [InlineData(" SENDGRID ")]
    public void The_provider_is_case_insensitive(string provider)
    {
        Assert.NotNull(AccountEmailOptions.From(Config(Valid, AccountEmailOptions.ProviderKey, provider)));
    }

    public static TheoryData<string, string?, string> Invalid => new()
    {
        { AccountEmailOptions.ProviderKey, "Logging", AccountEmailOptions.ProviderKey },
        { AccountEmailOptions.ProviderKey, "Mailgun", AccountEmailOptions.ProviderKey },
        { AccountEmailOptions.ApiKeyKey, null, AccountEmailOptions.ApiKeyKey },
        { AccountEmailOptions.ApiKeyKey, "  ", AccountEmailOptions.ApiKeyKey },
        { AccountEmailOptions.ApiKeyKey, "fake key with spaces", AccountEmailOptions.ApiKeyKey },
        { AccountEmailOptions.FromAddressKey, null, AccountEmailOptions.FromAddressKey },
        { AccountEmailOptions.FromAddressKey, "not-an-address", AccountEmailOptions.FromAddressKey },
        { AccountEmailOptions.FromAddressKey, "Accounts <accounts@dealer.example>", AccountEmailOptions.FromAddressKey },
        { AccountEmailOptions.FromNameKey, "Dealer\r\nBcc: someone@example.com", AccountEmailOptions.FromNameKey },
        { AccountEmailOptions.FromNameKey, new string('a', 201), AccountEmailOptions.FromNameKey },
        { AccountEmailOptions.RegionKey, "Mars", AccountEmailOptions.RegionKey },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void A_bad_setting_refuses_with_its_name_never_its_value(string key, string? value, string named)
    {
        var e = Assert.Throws<InvalidOperationException>(() => AccountEmailOptions.From(Config(Valid, key, value)));

        Assert.Contains($"'{named}'", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeKey, e.Message, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(value) && value.Length > 3)
            Assert.DoesNotContain(value.Trim(), e.Message, StringComparison.Ordinal);
    }

    // ---- registration and the start-up check ----

    private static ServiceProvider Services(IConfiguration configuration, string environment)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IAccountEmailSender, LoggingAccountEmailSender>(); // as AddAccountStore registers it
        services.AddAccountEmail(configuration);
        services.AddDevelopmentMailFolder(configuration, new Env(environment));
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Test")]
    [InlineData("Development")]
    public void With_the_settings_the_sendgrid_sender_is_registered(string environment)
    {
        using var services = Services(Config(Valid), environment);

        Assert.IsType<SendGridAccountEmailSender>(services.GetRequiredService<IAccountEmailSender>());
        AccountEmailSetup.EnsureSender(services, new Env(environment));
    }

    [Fact]
    public void In_Development_the_mail_folder_wins_over_the_settings()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dp-dev-mail-" + Guid.NewGuid().ToString("N"));
        using var services = Services(Config(Valid, DevelopmentMailFolder.SettingKey, folder), "Development");

        Assert.IsType<FolderAccountEmailSender>(services.GetRequiredService<IAccountEmailSender>());
    }

    [Fact]
    public void Development_without_settings_keeps_the_logging_sender()
    {
        using var services = Services(Config([]), "Development");

        Assert.IsType<LoggingAccountEmailSender>(services.GetRequiredService<IAccountEmailSender>());
        AccountEmailSetup.EnsureSender(services, new Env("Development"));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Test")]
    public void Outside_Development_only_the_logging_sender_refuses_to_start(string environment)
    {
        using var services = Services(Config([]), environment);

        var e = Assert.Throws<InvalidOperationException>(() => AccountEmailSetup.EnsureSender(services, new Env(environment)));

        Assert.Equal(
            "No sender for account emails (invitations, password resets) outside Development: set 'Account:Email:Provider' to 'SendGrid' "
            + "with 'Account:Email:FromAddress' and 'Account:Email:ApiKey' (Key Vault or environment).", e.Message);
    }

    [Fact]
    public void Outside_Development_a_test_double_passes_the_check()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IAccountEmailSender, LoggingAccountEmailSender>();
        services.AddAccountEmail(Config([]));
        services.AddSingleton<IAccountEmailSender>(new CapturingAccountEmailSender());
        using var provider = services.BuildServiceProvider();

        AccountEmailSetup.EnsureSender(provider, new Env("Production"));
    }
}
