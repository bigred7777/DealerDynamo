using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Platform.Tests.Security;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// People data encryption, Task 2: a key-encryption key that cannot be reached right now answers 503 <c>service-unavailable</c> (it was a
/// 500), wherever it surfaces in the exception chain; every other exception is left alone. The log line names the exception type only.
/// </summary>
[Collection("platform")]
public sealed class KeyUnavailableExceptionHandlerTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ServiceUnavailable = "https://dealer-platform/errors/service-unavailable";
    private const string KekMessage = "test: the key-encryption key is unreachable";

    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private ApiFactory? _api;

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_api is not null)
            await _api.DisposeAsync();
    }

    private static async Task<(bool Handled, int Status, JsonElement? Body, ListLogger<KeyUnavailableExceptionHandler> Log)> HandleAsync(Exception exception)
    {
        await using var services = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var body = new MemoryStream();
        context.Response.Body = body;
        var log = new ListLogger<KeyUnavailableExceptionHandler>();
        var handled = await new KeyUnavailableExceptionHandler(log).TryHandleAsync(context, exception, CancellationToken.None);
        if (!handled)
            return (false, context.Response.StatusCode, null, log);
        var text = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.DoesNotContain(KekMessage, text, StringComparison.Ordinal);
        return (true, context.Response.StatusCode, JsonDocument.Parse(text).RootElement.Clone(), log);
    }

    public static TheoryData<string> Unavailable => ["direct", "wrapped", "twice wrapped", "aggregate"];

    private static Exception Make(string shape)
    {
        var inner = new KeyEncryptionUnavailableException(KekMessage, new HttpRequestException("vault.example.com unreachable"));
        return shape switch
        {
            "direct" => inner,
            "wrapped" => new InvalidOperationException("outer", inner),
            "twice wrapped" => new DbUpdateException("save", new InvalidOperationException("middle", inner)),
            _ => new AggregateException(new InvalidOperationException("first"), inner),
        };
    }

    [Theory]
    [MemberData(nameof(Unavailable))]
    public async Task A_key_encryption_key_that_cannot_be_reached_answers_503_wherever_it_is_in_the_chain(string shape)
    {
        var (handled, status, body, log) = await HandleAsync(Make(shape));
        Assert.True(handled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
        Assert.Equal(ServiceUnavailable, body!.Value.GetProperty("type").GetString());
        Assert.Equal(KeyUnavailableExceptionHandler.Title, body.Value.GetProperty("title").GetString());
        Assert.Equal(KeyUnavailableExceptionHandler.Detail, body.Value.GetProperty("detail").GetString());
        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains(Make(shape).GetType().Name, line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(KekMessage, line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("vault", line.Text, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string> Others => ["invalid operation", "cryptographic", "impersonation", "bad request", "cancelled", "http"];

    [Theory]
    [MemberData(nameof(Others))]
    public async Task Every_other_exception_is_left_to_the_other_handlers(string kind)
    {
        Exception exception = kind switch
        {
            "invalid operation" => new InvalidOperationException("x", new InvalidOperationException("y")),
            "cryptographic" => new CryptographicException("The value could not be decrypted."),
            "impersonation" => new ImpersonationReadOnlyException(),
            "bad request" => new BadHttpRequestException("bad", 400),
            "cancelled" => new OperationCanceledException(),
            _ => new HttpRequestException("down"),
        };
        var (handled, _, _, log) = await HandleAsync(exception);
        Assert.False(handled);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task An_unreachable_key_answers_503_service_unavailable()
    {
        _api = new ApiFactory(platform)
        {
            ConfigureServices = services => services.AddSingleton<IKeyEncryptionKeyProvider>(_kek),
        };
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(Sql, "Kek " + Guid.NewGuid().ToString("N")[..10]);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        Guid customerId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var role = new Role { TenantId = tenantId, Name = "Kek " + Guid.NewGuid().ToString("N")[..10] };
            db.Add(role);
            foreach (var permissionId in await db.Set<Permission>().Where(p => p.Code == "customer.read" || p.Code == "customer.write").Select(p => p.Id).ToListAsync())
                db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permissionId });
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = user.UserId, RooftopId = rooftopId, RoleId = role.Id });
            var customer = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = "Kai", LastName = "Sample" };
            db.Add(customer);
            await db.SaveChangesAsync();
            customerId = customer.Id;
        }

        // The dealership's data key exists (its person was written encrypted) and the API unwrapped it when the invitation was accepted:
        // once that cached copy expires, saving sensitive data must unwrap it again, and the key-encryption key is unreachable.
        _api.Time.Advance(DataKeyStore.CacheLifetime + TimeSpan.FromMinutes(1));
        _kek.Unavailable = true;
        var response = await user.Client.PutAsJsonAsync($"/api/customers/{customerId}/sensitive", new { ssn = "219-47-8352" });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.ServiceUnavailable, $"expected 503, got {(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var root = JsonDocument.Parse(text).RootElement;
        Assert.Equal(ServiceUnavailable, root.GetProperty("type").GetString());
        Assert.Equal(KeyUnavailableExceptionHandler.Title, root.GetProperty("title").GetString());
        Assert.Equal(KeyUnavailableExceptionHandler.Detail, root.GetProperty("detail").GetString());
        Assert.True(root.TryGetProperty("correlationId", out _));
        Assert.DoesNotContain(KekMessage, text, StringComparison.Ordinal);

        var logs = _api.Logs.Entries;
        Assert.Contains(logs, l => l.Category == typeof(KeyUnavailableExceptionHandler).FullName && l.Level == LogLevel.Error
            && l.Message.Contains(nameof(KeyEncryptionUnavailableException), StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.AllText.Contains(KekMessage, StringComparison.Ordinal));

        // Nothing was remembered as a bad key: once the key-encryption key is back and the data-key store's short outage window
        // (DataKeyStore.UnavailableWindow, Task 5) has passed, the same request succeeds.
        _kek.Unavailable = false;
        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.PutAsJsonAsync($"/api/customers/{customerId}/sensitive", new { ssn = "219-47-8352" })).StatusCode);
    }
}
