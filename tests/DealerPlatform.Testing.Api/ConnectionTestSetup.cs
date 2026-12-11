using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Settings;
using Xunit;

namespace DealerPlatform.Testing.Api;

/// <summary>
/// Provider connection set-up for API tests (Plan 7 Task 1: promoted from the private helpers of <c>AdminEndpointTests</c>). Connections are
/// created and keyed through the real staff endpoints (<c>/ops/tenants/{tenantId}/connections</c>); a dealer-owned connection needs the
/// channel's dealer-owned entitlement first (<see cref="GrantEntitlementAsync"/>). Every key the callers pass must be obviously fake.
/// </summary>
public static class ConnectionTestSetup
{
    /// <summary>The start of every entitlement period these helpers grant (well before any test clock).</summary>
    public static readonly DateTime EntitledSince = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Grants <paramref name="key"/> = <paramref name="value"/> at the tenant level, open-ended, as an operator (the platform login).</summary>
    public static async Task GrantEntitlementAsync(SqlServerFixture sql, Guid tenantId, string key, string value = "true")
    {
        ArgumentNullException.ThrowIfNull(sql);
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(sql, tenantId, connectionString: sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, null, key, value, EntitledSince, null, "TEST-CONTRACT-ADMIN", "test grant reason", default));
    }

    /// <summary>Creates a connection as staff (<paramref name="ownership"/> <c>Platform</c> or <c>Dealer</c>); returns its id and ETag.</summary>
    public static async Task<(Guid Id, string ETag)> CreateConnectionAsync(HttpClient staff, Guid tenantId, string provider, string ownership, object? config)
    {
        ArgumentNullException.ThrowIfNull(staff);
        var response = await staff.PostAsJsonAsync($"/ops/tenants/{tenantId}/connections",
            new { provider, channel = provider == "Twilio" ? "Sms" : "Email", ownership, config });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"create connection: expected 201, got {(int)response.StatusCode}: {text}");
        return (JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid(), response.Headers.ETag!.Tag);
    }

    /// <summary>Puts a connection's secret as staff (If-Match <paramref name="etag"/>); asserts 204 and returns the new ETag.</summary>
    public static async Task<string> OpsPutSecretAsync(HttpClient staff, Guid tenantId, Guid connectionId, object credentials, string etag)
    {
        ArgumentNullException.ThrowIfNull(staff);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/ops/tenants/{tenantId}/connections/{connectionId}/secret")
        {
            Content = JsonContent.Create(new { credentials }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        var response = await staff.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"put secret: expected 204, got {(int)response.StatusCode}: {text}");
        return response.Headers.ETag!.Tag;
    }
}
