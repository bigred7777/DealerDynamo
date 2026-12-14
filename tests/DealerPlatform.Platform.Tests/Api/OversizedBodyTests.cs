using System.Net;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Account recovery follow-up (N1/N4): a JSON body longer than the server's request body limit, sent to an ordinary endpoint, answers 413
/// <c>payload-too-large</c> with the fixed size detail, whichever route the framework takes to the 413, and logs no error. The API runs on a
/// real Kestrel listener with a small limit (this class's own host only), because TestServer does not enforce a request body limit.
/// </summary>
[Collection("platform")]
public sealed class OversizedBodyTests(PlatformFixture platform) : IAsyncLifetime
{
    private const long BodyLimit = 4 * 1024;

    private readonly ApiFactory _api = new(platform)
    {
        ConfigureServices = services => services.Configure<KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = BodyLimit),
    };

    private Uri _base = null!;

    public Task InitializeAsync()
    {
        _base = KestrelHubs.Start(_api);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _api.DisposeAsync();

    [Fact]
    public async Task A_json_body_over_the_limit_answers_413_payload_too_large_with_the_size_detail_and_logs_no_error()
    {
        using var client = KestrelHubs.NewClient(_base, new CookieContainer());
        await TestSignIn.RefreshAntiforgeryAsync(client);
        var json = JsonSerializer.Serialize(new { email = new string('a', (int)BodyLimit) + "@example.com" });
        Assert.True(Encoding.UTF8.GetByteCount(json) > BodyLimit);

        using var response = await client.PostAsync("/api/account/password/forgot", new StringContent(json, Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();

        Assert.True(HttpStatusCode.RequestEntityTooLarge == response.StatusCode, $"{(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(text).RootElement;
        Assert.Equal(ProblemTypes.PayloadTooLarge, problem.GetProperty("type").GetString());
        Assert.Equal(413, problem.GetProperty("status").GetInt32());
        Assert.Equal(ProblemDetailsSetup.PayloadTooLargeTitle, problem.GetProperty("title").GetString());
        Assert.Equal(ProblemDetailsSetup.PayloadTooLargeDetail, problem.GetProperty("detail").GetString());
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Level >= LogLevel.Error);
    }
}
