using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// Plan 4 Task 15 (carried requirement 3): secrets that travel in request paths (provider webhook route keys, ADF intake tokens, unsubscribe
/// tokens) never reach a log line or a log scope, even with every ASP.NET Core category, including <c>Microsoft.AspNetCore.Hosting.Diagnostics</c>,
/// turned up to Trace by configuration. The request log the API writes itself (<see cref="RequestLoggingMiddleware"/>) shows those paths with
/// the secret segment redacted.
/// </summary>
[Collection("platform")]
public sealed class RequestLogRedactionTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private static string RouteKey() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    [Theory]
    [InlineData("/webhooks/twilio/{0}/status", "/webhooks/twilio/{redacted}/status")]
    [InlineData("/webhooks/twilio/{0}/sms", "/webhooks/twilio/{redacted}/sms")]
    [InlineData("/webhooks/sendgrid/{0}/events", "/webhooks/sendgrid/{redacted}/events")]
    [InlineData("/intake/adf/{0}", "/intake/adf/{redacted}")]
    [InlineData("/u/{0}", "/u/{redacted}")]
    [InlineData("/WEBHOOKS/Twilio/{0}/status", "/WEBHOOKS/Twilio/{redacted}/status")]
    public void Secret_path_segments_are_redacted(string template, string expected)
    {
        var path = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, RouteKey());
        Assert.Equal(expected, RequestLoggingMiddleware.Redact(new PathString(path)));
    }

    [Theory]
    [InlineData("/api/customers/3f1c0e4e-5a6b-4c1d-9e8f-0a1b2c3d4e5f")]
    [InlineData("/webhooks/sms/inbound")]
    [InlineData("/webhooks/email/inbound")]
    [InlineData("/health/ready")]
    [InlineData("/")]
    public void Other_paths_are_logged_as_they_are(string path) => Assert.Equal(path, RequestLoggingMiddleware.Redact(new PathString(path)));

    [Fact]
    public async Task Route_keys_and_tokens_in_paths_never_reach_the_logs()
    {
        var app = _api.WithWebHostBuilder(b =>
        {
            // A misconfiguration: everything, including the hosting diagnostics that log (and scope) the raw request path, at Trace.
            b.UseSetting("Logging:LogLevel:Default", "Trace");
            b.UseSetting("Logging:LogLevel:Microsoft", "Trace");
            b.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Trace");
            b.UseSetting("Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics", "Trace");
            b.UseSetting("Logging:LogLevel:Microsoft.AspNetCore.Routing", "Trace");
        });
        await using var _ = app;
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

        var secrets = new List<string>();
        foreach (var template in new[] { "/webhooks/twilio/{0}/status", "/webhooks/twilio/{0}/sms", "/webhooks/sendgrid/{0}/events", "/intake/adf/{0}", "/u/{0}" })
        {
            var secret = template.StartsWith("/intake", StringComparison.Ordinal) ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) : RouteKey();
            secrets.Add(secret);
            using var request = new HttpRequestMessage(HttpMethod.Post, string.Format(System.Globalization.CultureInfo.InvariantCulture, template, secret) + "?m=0123")
            {
                Content = new StringContent("From=%2B15550000000&Body=hi", Encoding.UTF8, "application/x-www-form-urlencoded"),
            };
            var response = await client.SendAsync(request);
            Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        }

        var entries = _api.Logs.Entries;
        Assert.NotEmpty(entries);
        foreach (var secret in secrets)
        {
            var leaks = entries.Where(e => e.AllText.Contains(secret, StringComparison.Ordinal)).ToList();
            Assert.True(leaks.Count == 0, "secret path segment logged:\n" + string.Join("\n", leaks.Select(e => e.Category + ": " + e.Message)));
        }

        // The API's own request log: method, redacted path, status, never the query.
        var requests = entries.Where(e => e.Category == typeof(RequestLoggingMiddleware).FullName).ToList();
        Assert.Contains(requests, e => e.Message.Contains("/webhooks/twilio/{redacted}/status", StringComparison.Ordinal));
        Assert.Contains(requests, e => e.Message.Contains("/webhooks/sendgrid/{redacted}/events", StringComparison.Ordinal));
        Assert.Contains(requests, e => e.Message.Contains("/intake/adf/{redacted}", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, e => e.AllText.Contains("m=0123", StringComparison.Ordinal));
        Assert.All(requests, e => Assert.Equal(LogLevel.Information, e.Level));
    }
}
