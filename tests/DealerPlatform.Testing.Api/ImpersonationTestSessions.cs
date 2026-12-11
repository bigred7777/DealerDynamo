using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace DealerPlatform.Testing.Api;

/// <summary>
/// Impersonation sessions for API tests (Plan 7 Task 1: promoted from the private helpers of <c>AdminEndpointTests</c> and
/// <c>ImpersonationSessionTests</c>). Starts a session through the real <c>POST /ops/tenants/{tenantId}/impersonation</c>.
/// </summary>
public static class ImpersonationTestSessions
{
    /// <summary>A made-up reason, for tests that do not care which.</summary>
    public const string DefaultReason = "Ticket 4410: walking the dealer through their settings";

    /// <summary>Starts a session for <paramref name="op"/> on <paramref name="tenantId"/>; asserts 201 and returns its id and expiry (UTC).</summary>
    public static async Task<(Guid SessionId, DateTime ExpiresAt)> StartSessionAsync(Operator op, Guid tenantId, string reason = DefaultReason)
    {
        ArgumentNullException.ThrowIfNull(op);
        var response = await op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/impersonation", new { reason });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"start session: expected 201, got {(int)response.StatusCode}: {text}");
        var root = JsonDocument.Parse(text).RootElement;
        return (root.GetProperty("sessionId").GetGuid(), root.GetProperty("expiresAt").GetDateTime().ToUniversalTime());
    }
}
