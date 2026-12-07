using DealerPlatform.Identity;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DealerPlatform.Testing.Api;

/// <summary>A signed-in platform operator: the client carries a full (MFA-done) operator session.</summary>
public sealed record Operator(HttpClient Client, Guid AccountId);

/// <summary>
/// Creates platform operator accounts (as the migrator CLI does) and signs them in through the real account endpoints. Shared by the
/// Platform and Crm test projects (moved here from Platform.Tests in Plan 4 Task 5).
/// </summary>
public static class OperatorSignIn
{
    /// <summary>A platform operator account with an enrolled authenticator and a full session.</summary>
    public static async Task<Operator> CreateAsync(IServiceProvider services, Func<HttpClient> newClient, TimeProvider time)
    {
        var email = TestSignIn.NewEmail();
        Guid accountId;
        await using (var scope = services.CreateAsyncScope())
        {
            var account = new IdentityAccount
            {
                UserName = email, Email = email, EmailConfirmed = true, IsPlatformOperator = true, CreatedAt = DateTime.UtcNow,
            };
            var created = await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().CreateAsync(account, TestSignIn.Password);
            Assert.True(created.Succeeded);
            accountId = account.Id;
        }

        var client = newClient();
        Assert.True((await TestSignIn.LoginAsync(client, email, TestSignIn.Password)).MfaEnrollmentRequired);
        var key = await TestSignIn.GetAuthenticatorKeyAsync(client);
        await TestSignIn.VerifyAuthenticatorAsync(client, Totp.Code(key, time.GetUtcNow()));
        await TestSignIn.RefreshAntiforgeryAsync(client);
        return new Operator(client, accountId);
    }
}
