using System.Net;
using System.Text.Json;
using DealerPlatform.Crm;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Live;

/// <summary>
/// Plan 4 Task 15 (spec 9): optional live smoke tests against the real Twilio and SendGrid APIs, through the production HTTP clients (the same
/// named clients, timeouts and no-redirect handlers the hosts register, <see cref="CrmServiceCollectionExtensions.AddProviderHttpClients"/>).
/// Each is skipped unless every one of its <c>DP_LIVE_*</c> variables is set, so they never run in CI by default. They use test-only values:
/// Twilio's <b>test credentials</b> and magic numbers (nothing is sent or charged), and a SendGrid send in <b>sandbox mode</b> (validated, never
/// delivered). Nothing here prints a credential, an address or a provider message body: failures report status codes and error codes only.
/// <list type="bullet">
/// <item>Twilio: <c>DP_LIVE_TWILIO_ACCOUNT_SID</c> and <c>DP_LIVE_TWILIO_AUTH_TOKEN</c>, the account's <i>test</i> credentials (Console → API
/// keys &amp; tokens → Test credentials).</item>
/// <item>SendGrid: <c>DP_LIVE_SENDGRID_API_KEY</c> (a key with Mail Send), <c>DP_LIVE_SENDGRID_FROM</c> (a verified sender of that account) and
/// <c>DP_LIVE_SENDGRID_TO</c> (any address: sandbox mode delivers nothing).</item>
/// </list>
/// </summary>
public sealed class ProviderSmokeTests
{
    /// <summary>Twilio's magic From number for test credentials: a valid number that "sends".</summary>
    private const string MagicFrom = "+15005550006";

    /// <summary>Twilio's magic To numbers for test credentials: valid, and "invalid number" (21211).</summary>
    private const string MagicTo = "+15005550006";
    private const string MagicInvalidTo = "+15005550001";

    private static IServiceProvider Services() => new ServiceCollection().AddProviderHttpClients().BuildServiceProvider();

    private static string Env(string name) => Environment.GetEnvironmentVariable(name)!.Trim();

    [LiveTwilioFact]
    public async Task Twilio_test_credentials_accept_a_send_and_report_an_invalid_number()
    {
        var client = Services().GetRequiredService<TwilioClient>();
        var config = new TwilioConnectionConfig(Env(LiveTwilioFactAttribute.AccountSid), "MGunused", TwilioRegion.Us1);
        var credentials = new ProviderCredentials(Env(LiveTwilioFactAttribute.AuthToken), null, null, null);

        // Test credentials do not support Messaging Services, so the smoke send names From only (the adapter's MessagingServiceSid + From
        // precedence is a spec 12 item for a real subaccount, see the ops guide).
        using (var ok = await client.PostMessageAsync(config, credentials, Form(MagicTo), default))
        {
            var body = await ok.Content.ReadAsStringAsync();
            Assert.True(ok.StatusCode == HttpStatusCode.Created, $"Twilio answered {(int)ok.StatusCode} (code {Code(body)})");
            using var json = JsonDocument.Parse(body);
            Assert.StartsWith("SM", json.RootElement.GetProperty("sid").GetString(), StringComparison.Ordinal);
            Assert.True(json.RootElement.TryGetProperty("num_segments", out _), "num_segments on the send response");
        }

        using var invalid = await client.PostMessageAsync(config, credentials, Form(MagicInvalidTo), default);
        var error = await invalid.Content.ReadAsStringAsync();
        Assert.True(invalid.StatusCode == HttpStatusCode.BadRequest, $"Twilio answered {(int)invalid.StatusCode} (code {Code(error)})");
        Assert.Equal("21211", Code(error));
        Assert.Contains("21211", TwilioSmsProvider.InvalidRecipientCodes);
    }

    private static List<KeyValuePair<string, string>> Form(string to) =>
    [
        new("From", MagicFrom), new("To", to), new("Body", "DealerDynamo live smoke test (test credentials; nothing is delivered)."),
        new("ValidityPeriod", "600"),
    ];

    /// <summary>Twilio's numeric error code from an error body (never its message).</summary>
    private static string? Code(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number ? code.GetRawText() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LiveSendGridFact]
    public async Task SendGrid_accepts_a_sandbox_send_with_the_adapter_shape()
    {
        var client = Services().GetRequiredService<SendGridClient>();
        // The adapter's v3 shape (from with a display name, reply_to, custom_args with our id, the one-click unsubscribe headers), in sandbox mode.
        var mail = new Dictionary<string, object?>
        {
            ["personalizations"] = new[] { new Dictionary<string, object?> { ["to"] = new[] { new { email = Env(LiveSendGridFactAttribute.To) } } } },
            ["from"] = new { email = Env(LiveSendGridFactAttribute.From), name = "DealerDynamo Smoke Test" },
            ["reply_to"] = new { email = Env(LiveSendGridFactAttribute.From) },
            ["subject"] = "DealerDynamo live smoke test (sandbox)",
            ["content"] = new[] { new { type = "text/html", value = "<p>Sandbox mode: never delivered.</p>" } },
            ["custom_args"] = new Dictionary<string, string> { [SendGridEventTranslator.MessageIdArg] = Guid.NewGuid().ToString("N") },
            ["headers"] = new Dictionary<string, string>
            {
                ["List-Unsubscribe"] = "<https://links.dealer.example/u/smoke-test>", ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
            },
            ["mail_settings"] = new { sandbox_mode = new { enable = true } },
        };

        using var response = await client.PostMailAsync(SendGridRegion.Global, Env(LiveSendGridFactAttribute.ApiKey), JsonSerializer.SerializeToUtf8Bytes(mail), default);
        // Sandbox mode validates the request and answers 200 (a real send answers 202).
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"SendGrid answered {(int)response.StatusCode}");
    }
}

/// <summary>Runs only when the Twilio test-credential variables are set; skipped (with the reason) otherwise.</summary>
public sealed class LiveTwilioFactAttribute : FactAttribute
{
    public const string AccountSid = "DP_LIVE_TWILIO_ACCOUNT_SID";
    public const string AuthToken = "DP_LIVE_TWILIO_AUTH_TOKEN";

    public LiveTwilioFactAttribute()
    {
        var missing = new[] { AccountSid, AuthToken }.Where(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v))).ToList();
        if (missing.Count > 0)
            Skip = $"Live Twilio smoke test: set {string.Join(" and ", missing)} (the account's TEST credentials) to run it. Never run in CI by default.";
    }
}

/// <summary>Runs only when the SendGrid variables are set; skipped (with the reason) otherwise.</summary>
public sealed class LiveSendGridFactAttribute : FactAttribute
{
    public const string ApiKey = "DP_LIVE_SENDGRID_API_KEY";
    public const string From = "DP_LIVE_SENDGRID_FROM";
    public const string To = "DP_LIVE_SENDGRID_TO";

    public LiveSendGridFactAttribute()
    {
        var missing = new[] { ApiKey, From, To }.Where(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v))).ToList();
        if (missing.Count > 0)
            Skip = $"Live SendGrid smoke test (sandbox mode): set {string.Join(", ", missing)} to run it. Never run in CI by default.";
    }
}
