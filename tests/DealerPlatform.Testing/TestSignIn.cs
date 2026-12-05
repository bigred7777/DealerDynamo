using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;

namespace DealerPlatform.Testing;

/// <summary>A tenant user signed in through the real account endpoints, with an enrolled authenticator.</summary>
public sealed record SignedInUser(
    HttpClient Client, Guid TenantId, Guid UserId, string Email, string Password, string AuthenticatorKey, IReadOnlyList<string> RecoveryCodes);

/// <summary>
/// Signs users in through the API exactly as the staff SPA does: invite → accept → password sign-in (restricted) → enroll the
/// authenticator (TOTP computed from the shared key) → sign out → password + TOTP sign-in. Every state change carries the
/// antiforgery header. Clients must use an https base address so the <c>__Host-</c> (Secure) cookies flow.
/// </summary>
public static class TestSignIn
{
    public const string Password = "Correct-Horse-9-Battery";
    public const string AntiforgeryHeader = "X-CSRF-TOKEN";

    public static string NewEmail() => $"u{Guid.NewGuid():N}@example.test";

    /// <summary>Creates a linked tenant user with an enrolled authenticator and returns a client carrying its full (MFA-done) session.</summary>
    /// <param name="time">The host's clock (TOTP codes are computed for the host's "now").</param>
    public static async Task<SignedInUser> CreateAsync(
        SqlServerFixture sql, Func<HttpClient> newClient, Guid tenantId, TimeProvider? time = null, string? email = null, string displayName = "Test User")
    {
        time ??= TimeProvider.System;
        var (userId, address) = await CreateInvitedUserAsync(sql, tenantId, email, displayName);
        var client = newClient();
        await AcceptInviteAsync(client, await InviteAsync(sql, tenantId, userId));

        var first = await LoginAsync(client, address, Password);
        if (first.RequiresTwoFactor || !first.MfaEnrollmentRequired)
            throw new InvalidOperationException("A new account must sign in to the restricted (enrollment) state.");
        var key = await GetAuthenticatorKeyAsync(client);
        var codes = await VerifyAuthenticatorAsync(client, Totp.Code(key, time.GetUtcNow()));

        // A fresh session through the two-factor path. The next time step's code: the enrollment code is spent (no replay).
        await PostAsync(client, "/api/account/logout", null, HttpStatusCode.NoContent);
        await SignInWithTotpAsync(client, address, Password, key, time.GetUtcNow().AddSeconds(30));
        return new SignedInUser(client, tenantId, userId, address, Password, key, codes);
    }

    /// <summary>Password then TOTP sign-in on <paramref name="client"/>; refreshes its antiforgery header.</summary>
    public static async Task SignInWithTotpAsync(HttpClient client, string email, string password, string key, DateTimeOffset codeTime)
    {
        var login = await LoginAsync(client, email, password);
        if (!login.RequiresTwoFactor)
            throw new InvalidOperationException("An enrolled account must require the second factor.");
        await PostAsync(client, "/api/account/login/2fa", new { code = Totp.Code(key, codeTime), rememberMachine = false }, HttpStatusCode.NoContent);
        await RefreshAntiforgeryAsync(client);
    }

    /// <summary>A platform.User awaiting an invite, inserted as dp_app in its tenant.</summary>
    public static async Task<(Guid UserId, string Email)> CreateInvitedUserAsync(SqlServerFixture sql, Guid tenantId, string? email = null, string displayName = "Test User")
    {
        email ??= NewEmail();
        await using var db = TenantScope.Create(sql, tenantId);
        var user = new User { TenantId = tenantId, Email = email, DisplayName = displayName, Status = UserStatus.Invited };
        db.Add(user);
        await db.SaveChangesAsync();
        return (user.Id, email);
    }

    public static async Task<string> InviteAsync(SqlServerFixture sql, Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(sql, tenantId);
        return await db.CreateInviteAsync(userId, default);
    }

    public static async Task AcceptInviteAsync(HttpClient client, string token, string password = Password)
    {
        await RefreshAntiforgeryAsync(client);
        await PostAsync(client, "/api/account/invites/accept", new { token, password }, HttpStatusCode.NoContent);
    }

    public sealed record LoginResult(bool RequiresTwoFactor, bool MfaEnrollmentRequired);

    /// <summary>Password sign-in (expects 200); refreshes the antiforgery header before and after (the token is bound to the signed-in user).</summary>
    public static async Task<LoginResult> LoginAsync(HttpClient client, string email, string password)
    {
        await RefreshAntiforgeryAsync(client);
        var response = await PostAsync(client, "/api/account/login", new { email, password }, HttpStatusCode.OK);
        var result = (await response.Content.ReadFromJsonAsync<LoginResult>(Json))!;
        await RefreshAntiforgeryAsync(client);
        return result;
    }

    public static async Task<string> GetAuthenticatorKeyAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/account/authenticator");
        await EnsureAsync(response, HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("sharedKey").GetString()!;
    }

    public static async Task<IReadOnlyList<string>> VerifyAuthenticatorAsync(HttpClient client, string code)
    {
        var response = await PostAsync(client, "/api/account/authenticator/verify", new { code }, HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return [.. doc.RootElement.GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!)];
    }

    /// <summary>Fetches an antiforgery token (and its cookie) and sets it as the client's default <see cref="AntiforgeryHeader"/>.</summary>
    public static async Task RefreshAntiforgeryAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/account/antiforgery");
        await EnsureAsync(response, HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove(AntiforgeryHeader);
        client.DefaultRequestHeaders.Add(AntiforgeryHeader, doc.RootElement.GetProperty("token").GetString());
    }

    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object? body, HttpStatusCode expected)
    {
        var response = await client.PostAsJsonAsync(path, body ?? new { });
        await EnsureAsync(response, expected);
        return response;
    }

    private static async Task EnsureAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
            throw new InvalidOperationException(
                $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath}: expected {(int)expected}, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}
