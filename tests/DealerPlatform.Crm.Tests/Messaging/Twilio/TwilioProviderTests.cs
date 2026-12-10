using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Data.Integration;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.Twilio;

/// <summary>
/// Plan 4 Task 9: the Twilio SMS adapter against <see cref="FakeTwilio"/> (no live calls): the signature scheme, the send request, error
/// classification (rulings R3/R4: anything after the request may have been written is Unknown), and the reaper's lookup.
/// </summary>
[Collection("platform")]
public sealed class TwilioProviderTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private TwilioSmsProvider Provider(FakeTwilio fake, string? publicBaseUrl = ApiFactory.WebhooksPublicBaseUrl) =>
        new(new TwilioClient(fake.Factory), _api.Services.GetRequiredService<ConnectionSecretReader>(),
            _api.Services.GetRequiredService<ProviderWebhookRouteService>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Webhooks:PublicBaseUrl"] = publicBaseUrl }).Build(),
            NullLogger<TwilioSmsProvider>.Instance);

    private static OutboundSms Sms(int? validity = 600, string body = "On my way") =>
        new(Guid.NewGuid(), "+15550000001", "+15550000002", body, validity);

    // ---------------------------------------------------------------- signature

    [Fact]
    public void Twilio_signature_valid_and_tampered()
    {
        // Twilio's documented example (Security: validating requests): auth token 12345, this URL and these POST parameters.
        const string token = "12345";
        const string url = "https://mycompany.com/myapp.php?foo=1&bar=2";
        var form = new Dictionary<string, string>
        {
            ["CallSid"] = "CA1234567890ABCDE", ["Caller"] = "+12349013030", ["Digits"] = "1234", ["From"] = "+12349013030", ["To"] = "+18005551212",
        };
        const string expected = "0/KCTR6DLpKmkAf8muzZqo1nDgQ=";

        Assert.Equal(expected, TwilioSignature.Compute(token, url, form));
        Assert.True(TwilioSignature.IsValid(token, url, form, expected));

        // Tampered: a parameter, the URL (query or scheme), the token or the signature itself.
        Assert.False(TwilioSignature.IsValid(token, url, new Dictionary<string, string>(form) { ["Digits"] = "1235" }, expected));
        Assert.False(TwilioSignature.IsValid(token, url, new Dictionary<string, string>(form) { ["Extra"] = "1" }, expected));
        Assert.False(TwilioSignature.IsValid(token, url.Replace("foo=1", "foo=2", StringComparison.Ordinal), form, expected));
        Assert.False(TwilioSignature.IsValid(token, url.Replace("https", "http", StringComparison.Ordinal), form, expected));
        Assert.False(TwilioSignature.IsValid("54321", url, form, expected));
        Assert.False(TwilioSignature.IsValid(token, url, form, "1/KCTR6DLpKmkAf8muzZqo1nDgQ="));
        Assert.False(TwilioSignature.IsValid(token, url, form, "not base64!"));
        Assert.False(TwilioSignature.IsValid(token, url, form, ""));
    }

    // ---------------------------------------------------------------- send

    [Fact]
    public async Task Send_sets_validity_period_and_status_callback()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql, apiKey: true);
        var fake = new FakeTwilio { Respond = _ => FakeTwilio.Json(HttpStatusCode.Created, FakeTwilio.MessageCreated("SMtest00000000000000000000000042", segments: 2)) };
        var sms = Sms(validity: 600);

        var result = await Provider(fake).SendAsync(t.Context, sms, default);

        Assert.Equal("SMtest00000000000000000000000042", result.ProviderMessageId);
        Assert.Equal(2, result.Segments);
        var seen = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Post, seen.Method);
        Assert.Equal($"https://api.twilio.com/2010-04-01/Accounts/{FakeTwilio.AccountSid}/Messages.json", seen.Uri.ToString());
        Assert.Equal(FakeTwilio.MessagingServiceSid, seen.Form["MessagingServiceSid"]);
        Assert.Equal(sms.To, seen.Form["To"]);
        Assert.Equal(sms.Body, seen.Form["Body"]);
        Assert.Equal("600", seen.Form["ValidityPeriod"]);
        Assert.Equal($"{ApiFactory.WebhooksPublicBaseUrl}/webhooks/twilio/{t.RouteKey}/status?m={sms.MessageId:N}#rc=5&rp=5xx,ct,rt", seen.Form["StatusCallback"]);
        // Fix round 1 (I1): the rooftop's own number goes along with the Messaging Service, so replies route back to it (R5).
        Assert.Equal(sms.From, seen.Form["From"]);
        // An API key pair is used when the connection has one (else the subaccount SID with its auth token).
        Assert.Equal(new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(TwilioTenant.ApiKeySid + ":" + TwilioTenant.ApiKeySecret))).ToString(), seen.Authorization);

        // Fix round 1 (M7): a trailing slash on Webhooks:PublicBaseUrl changes nothing (one normalised base for callbacks and verification).
        var slash = new FakeTwilio();
        await Provider(slash, ApiFactory.WebhooksPublicBaseUrl + "/ ").SendAsync(t.Context, sms, default);
        Assert.Equal($"{ApiFactory.WebhooksPublicBaseUrl}/webhooks/twilio/{t.RouteKey}/status?m={sms.MessageId:N}#rc=5&rp=5xx,ct,rt", Assert.Single(slash.Requests).Form["StatusCallback"]);

        // Twilio's ceiling is 36000 s; no validity (system texts) sends none.
        await Provider(fake).SendAsync(t.Context, Sms(validity: 50_000), default);
        await Provider(fake).SendAsync(t.Context, Sms(validity: null), default);
        var later = fake.Requests.Skip(1).ToList();
        Assert.Equal("36000", later[0].Form["ValidityPeriod"]);
        Assert.False(later[1].Form.ContainsKey("ValidityPeriod"));
    }

    [Fact]
    public async Task Send_uses_subaccount_and_auth_token_without_api_key()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var fake = new FakeTwilio();
        await Provider(fake).SendAsync(t.Context, Sms(), default);
        Assert.Equal(new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(FakeTwilio.AccountSid + ":" + TwilioTenant.Token))).ToString(), Assert.Single(fake.Requests).Authorization);
    }

    [Fact]
    public async Task Error_21610_maps_to_opted_out()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var fake = new FakeTwilio { Respond = _ => FakeTwilio.Json(HttpStatusCode.BadRequest, FakeTwilio.Error(21610, 400)) };
        var e = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(t.Context, Sms(), default));
        Assert.Equal(ProviderFailureKind.OptedOut, e.Kind);
        // The bare code: the third-party consent kill switch compares ProviderFailureCode with "21610"/"30007".
        Assert.Equal("21610", e.Code);
    }

    [Theory]
    [InlineData(400, 21211, ProviderFailureKind.Permanent, "21211")]
    [InlineData(400, 21614, ProviderFailureKind.Permanent, "21614")]
    [InlineData(400, 21612, ProviderFailureKind.Permanent, "21612")]
    [InlineData(400, 21606, ProviderFailureKind.Permanent, "21606")]
    [InlineData(401, 20003, ProviderFailureKind.Permanent, "20003")]
    [InlineData(429, 20429, ProviderFailureKind.Transient, "twilio-http-429")]
    [InlineData(500, 20500, ProviderFailureKind.Transient, "twilio-http-500")]
    [InlineData(503, 0, ProviderFailureKind.Transient, "twilio-http-503")]
    public async Task Http_errors_are_classified(int status, int code, ProviderFailureKind kind, string expectedCode)
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var fake = new FakeTwilio
        {
            Respond = _ => code == 0 ? new HttpResponseMessage((HttpStatusCode)status) : FakeTwilio.Json((HttpStatusCode)status, FakeTwilio.Error(code, status)),
        };
        var e = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(t.Context, Sms(), default));
        Assert.Equal(kind, e.Kind);
        Assert.Equal(expectedCode, e.Code);
        // Never the provider's message text.
        Assert.DoesNotContain("fake error text", e.Message, StringComparison.Ordinal);
    }

    /// <summary>Carried requirement 6 (R3/R4): once the request may have reached Twilio, the outcome is Unknown, never Transient.</summary>
    [Fact]
    public async Task Failures_after_the_request_was_written_are_unknown()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var cases = new Func<FakeTwilio.Seen, HttpResponseMessage>[]
        {
            _ => throw new TaskCanceledException("timeout", new TimeoutException()),
            _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset"),
            _ => throw new IOException("connection reset"),
            _ => FakeTwilio.Json(HttpStatusCode.Created, "<html>not json</html>"),
            _ => FakeTwilio.Json(HttpStatusCode.OK, """{"status":"accepted"}"""),
        };
        foreach (var respond in cases)
        {
            var e = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(new FakeTwilio { Respond = respond }).SendAsync(t.Context, Sms(), default));
            Assert.Equal(ProviderFailureKind.Unknown, e.Kind);
            Assert.True(ProviderCall.IsUnknownOutcome(e));
        }

        // Provably not sent: name resolution or connection failures are Transient.
        foreach (var error in new[] { HttpRequestError.NameResolutionError, HttpRequestError.ConnectionError })
        {
            var e = await Assert.ThrowsAsync<ProviderSendException>(() =>
                Provider(new FakeTwilio { Respond = _ => throw new HttpRequestException(error, "no route") }).SendAsync(t.Context, Sms(), default));
            Assert.Equal(ProviderFailureKind.Transient, e.Kind);
        }
    }

    [Fact]
    public async Task Problems_before_the_request_are_transient_and_send_nothing()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var fake = new FakeTwilio();
        var noBase = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake, publicBaseUrl: null).SendAsync(t.Context, Sms(), default));
        Assert.Equal((ProviderFailureKind.Transient, "twilio-no-public-base-url"), (noBase.Kind, noBase.Code));
        var badConfig = t.Context with { Config = System.Text.Json.JsonDocument.Parse("""{"subaccountSid":"AC/../x"}""").RootElement };
        var invalid = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(badConfig, Sms(), default));
        Assert.Equal((ProviderFailureKind.Transient, "twilio-config-invalid"), (invalid.Kind, invalid.Code));
        var noSecret = await Assert.ThrowsAsync<ProviderSendException>(() => Provider(fake).SendAsync(t.Context with { SecretVersion = 99 }, Sms(), default));
        Assert.Equal((ProviderFailureKind.Transient, "twilio-secret-unavailable"), (noSecret.Kind, noSecret.Code));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void Dealer_config_needs_the_verified_account()
    {
        // Final review B7: a dealer-owned connection's accountSid is used only when it is the account the keys were verified for.
        static TwilioConnectionConfig? Parse(string json, ConnectionOwnership ownership) =>
            TwilioConnectionConfig.TryParse(System.Text.Json.JsonDocument.Parse(json).RootElement, ownership);
        const string Account = "ACtest000000000000000000000000b7";
        const string Service = "MGtest000000000000000000000000b7";
        Assert.Equal(Account, Parse($$"""{"accountSid":"{{Account}}","verifiedAccountRef":"{{Account}}","messagingServiceSid":"{{Service}}"}""",
            ConnectionOwnership.Dealer)?.AccountSid);
        Assert.Null(Parse($$"""{"accountSid":"{{Account}}","messagingServiceSid":"{{Service}}"}""", ConnectionOwnership.Dealer));
        Assert.Null(Parse($$"""{"accountSid":"{{Account}}","verifiedAccountRef":"ACtest000000000000000000000000zz","messagingServiceSid":"{{Service}}"}""",
            ConnectionOwnership.Dealer));
        // The platform shape is unchanged (its subaccount is ours).
        Assert.Equal(Account, Parse($$"""{"subaccountSid":"{{Account}}","messagingServiceSid":"{{Service}}"}""", ConnectionOwnership.Platform)?.AccountSid);
    }

    // ---------------------------------------------------------------- lookup (carried requirement 1)

    /// <summary>Patch after re-review (N1): the caller's own cancellation of a lookup propagates; it is never turned into a refusal (Unknown).</summary>
    [Fact]
    public async Task Lookup_cancelled_by_the_caller_propagates()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var lookup = new SendLookup(Guid.NewGuid(), t.Number, "+15550000002", SHA256.HashData(Encoding.UTF8.GetBytes("x")),
            DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow);
        var fake = new FakeTwilio();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(fake).LookupAsync(t.Context, lookup, new CancellationToken(canceled: true)));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Lookup_matches_body_hash_single_found_multiple_unknown()
    {
        var t = await TwilioTenant.CreateAsync(_api, Sql);
        var claimed = new DateTime(2026, 7, 6, 16, 0, 0, DateTimeKind.Utc);
        const string body = "Your car is ready";
        var lookup = new SendLookup(Guid.NewGuid(), t.Number, "+15550000002", SHA256.HashData(Encoding.UTF8.GetBytes(body)),
            claimed.AddMinutes(-1), claimed.AddMinutes(15));
        string Item(string sid, string text, DateTime? at = null, string? from = null, string direction = "outbound-api") =>
            FakeTwilio.ListItem(sid, from ?? t.Number, lookup.To, text, at ?? claimed.AddSeconds(5), direction);
        async Task<SendLookupResult> RunAsync(params string[] pages)
        {
            var fake = new FakeTwilio();
            var queue = new Queue<string>(pages);
            fake.Respond = _ => FakeTwilio.Json(HttpStatusCode.OK, queue.Dequeue());
            var result = await Provider(fake).LookupAsync(t.Context, lookup, default);
            Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
            Assert.Contains("To=%2B15550000002", fake.Requests.First().Uri.Query, StringComparison.Ordinal);
            return result;
        }

        // One match (others outside the window or inbound are ignored) → Found.
        var found = await RunAsync(FakeTwilio.ListPage([
            Item("SMtest00000000000000000000000001", body),
            Item("SMtest00000000000000000000000002", body, at: claimed.AddHours(-3)),
            Item("SMtest00000000000000000000000003", body, direction: "inbound"),
        ]));
        Assert.Equal("SMtest00000000000000000000000001", Assert.IsType<SendLookupResult.Found>(found).ProviderMessageId);

        // A queued Messaging Service send has no "from" yet: still a match. Found on the second page.
        var next = $"/2010-04-01/Accounts/{FakeTwilio.AccountSid}/Messages.json?To=%2B15550000002&PageSize=100&Page=1&PageToken=PAtest";
        var paged = await RunAsync(FakeTwilio.ListPage([], next), FakeTwilio.ListPage([Item("SMtest00000000000000000000000004", body, from: "")]));
        Assert.Equal("SMtest00000000000000000000000004", Assert.IsType<SendLookupResult.Found>(paged).ProviderMessageId);

        // Two identical bodies in the window (identical reminders) → Unknown, never a guess.
        Assert.IsType<SendLookupResult.Unknown>(await RunAsync(FakeTwilio.ListPage([
            Item("SMtest00000000000000000000000005", body), Item("SMtest00000000000000000000000006", body, at: claimed.AddMinutes(2))])));

        // Another outbound text in the window whose body differs (Twilio may re-encode it) → Unknown, not NotFound.
        Assert.IsType<SendLookupResult.Unknown>(await RunAsync(FakeTwilio.ListPage([Item("SMtest00000000000000000000000007", "Your car is ready!")])));

        // Fix round 1 (I1): an outbound text from ANOTHER number in the window (a pooled sender) is never ruled out: Unknown, not
        // NotFound (which would requeue and resend), and never Found either (it is not provably ours).
        Assert.IsType<SendLookupResult.Unknown>(await RunAsync(FakeTwilio.ListPage([
            Item("SMtest00000000000000000000000009", body, from: "+15559999999")])));
        Assert.IsType<SendLookupResult.Unknown>(await RunAsync(FakeTwilio.ListPage([
            Item("SMtest00000000000000000000000011", "Something else", from: "+15559999999")])));

        // Nothing outbound to the number in the window, every page read → NotFound.
        Assert.IsType<SendLookupResult.NotFound>(await RunAsync(FakeTwilio.ListPage([
            Item("SMtest00000000000000000000000008", body, at: claimed.AddDays(-1)),
            Item("SMtest00000000000000000000000012", body, direction: "inbound")])));

        // Errors are Unknown: a 4xx, garbled JSON, or a next page outside the subaccount.
        var forbidden = new FakeTwilio { Respond = _ => FakeTwilio.Json(HttpStatusCode.Forbidden, FakeTwilio.Error(20003, 403)) };
        Assert.IsType<SendLookupResult.Unknown>(await Provider(forbidden).LookupAsync(t.Context, lookup, default));
        Assert.IsType<SendLookupResult.Unknown>(await RunAsync("not json"));
        Assert.IsType<SendLookupResult.Unknown>(await RunAsync(FakeTwilio.ListPage([], "/2010-04-01/Accounts/ACother/Messages.json?Page=1")));

        // A 5xx is retried once (GET), then answers.
        var flaky = new FakeTwilio();
        var calls = 0;
        flaky.Respond = _ => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : FakeTwilio.Json(HttpStatusCode.OK, FakeTwilio.ListPage([Item("SMtest00000000000000000000000010", body)]));
        Assert.IsType<SendLookupResult.Found>(await Provider(flaky).LookupAsync(t.Context, lookup, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Twilio_dates_parse()
    {
        Assert.Equal(new DateTime(2010, 8, 16, 3, 45, 1, DateTimeKind.Utc), TwilioSmsProvider.ParseDate("Mon, 16 Aug 2010 03:45:01 +0000"));
        Assert.Null(TwilioSmsProvider.ParseDate("yesterday"));
    }
}
