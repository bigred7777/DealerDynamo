using System.Security.Claims;
using System.Text;
using DealerPlatform.Api.Chat;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Auth;

public sealed class AccountLinkOptions
{
    public const string SectionName = "Account";

    /// <summary>The SPA page that completes a password reset; the emailed link adds <c>?email=…&amp;token=…</c>.</summary>
    public string PasswordResetUrl { get; set; } = "https://localhost/account/reset-password";

    /// <summary>The SPA page that accepts an invite; the emailed link adds <c>?token=…</c> (the operator console sends it).</summary>
    public string InviteUrl { get; set; } = "https://localhost/account/accept-invite";

    /// <summary>Issuer shown by authenticator apps.</summary>
    public string AuthenticatorIssuer { get; set; } = "DealerPlatform";
}

/// <summary>
/// <c>/api/account</c>: sign-in (password, then TOTP or a recovery code), sign-out, invite acceptance, authenticator enrollment,
/// password reset and antiforgery tokens. JSON in and out, problem details on failure, never a redirect. Failures that could tell
/// an attacker whether an address has an account answer identically for known and unknown addresses (the one exception is the
/// required 423 for a locked account). Every attempt counts against the per-email/account limit; failed attempts also count
/// against the per-IP failure ceiling (ruling R17: successful sign-ins from a store's shared IP are never limited).
/// </summary>
public static partial class AccountEndpoints
{
    public sealed record LoginRequest(string? Email, string? Password);

    public sealed record LoginResponse(bool RequiresTwoFactor, bool MfaEnrollmentRequired);

    public sealed record TwoFactorRequest(string? Code, bool RememberMachine);

    public sealed record CodeRequest(string? Code);

    public sealed record AcceptInviteRequest(string? Token, string? Password);

    public sealed record EmailRequest(string? Email);

    public sealed record ResetPasswordRequest(string? Email, string? Token, string? NewPassword);

    public sealed record AntiforgeryResponse(string Token);

    public sealed record AuthenticatorResponse(string SharedKey, string AuthenticatorUri);

    public sealed record RecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);

    public const int RecoveryCodeCount = 10;

    private const int MaxInputLength = 512;

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/account").WithTags("Account");
        // Names are the OpenAPI operation ids (Plan 5 Task 12); Produces documents the success response (the handlers return IResult).
        Anonymous(group.MapGet("/antiforgery", GetAntiforgery).WithName("getAntiforgeryToken").Produces<AntiforgeryResponse>());
        Anonymous(group.MapPost("/login", LoginAsync).WithName("login").Produces<LoginResponse>());
        Anonymous(group.MapPost("/login/2fa", TwoFactorAsync).WithName("loginTwoFactor").Produces(StatusCodes.Status204NoContent));
        Anonymous(group.MapPost("/login/recovery", RecoveryAsync).WithName("loginRecovery").Produces(StatusCodes.Status204NoContent));
        Anonymous(group.MapPost("/logout", LogoutAsync).WithName("logout").Produces(StatusCodes.Status204NoContent));
        Anonymous(group.MapPost("/invites/accept", AcceptInviteAsync).WithName("acceptInvite").Produces(StatusCodes.Status204NoContent));
        Anonymous(group.MapPost("/password/forgot", ForgotPasswordAsync).WithName("forgotPassword").Produces(StatusCodes.Status202Accepted));
        Anonymous(group.MapPost("/password/reset", ResetPasswordAsync).WithName("resetPassword").Produces(StatusCodes.Status204NoContent));

        // Reachable in the restricted (MFA pending) state; still tenant-checked, so a disabled user cannot enroll.
        group.MapGet("/authenticator", GetAuthenticatorAsync).RequireAuthorization(AuthSetup.EnrollmentPolicy).WithMetadata(AllowMfaPendingMetadata.Instance)
            .WithName("getAuthenticator").Produces<AuthenticatorResponse>();
        group.MapPost("/authenticator/verify", VerifyAuthenticatorAsync).RequireAuthorization(AuthSetup.EnrollmentPolicy).WithMetadata(AllowMfaPendingMetadata.Instance)
            .WithName("verifyAuthenticator").Produces<RecoveryCodesResponse>();
        return app;
    }

    private static void Anonymous(RouteHandlerBuilder endpoint) => endpoint.AllowAnonymous().SkipTenantResolution();

    private static IResult InvalidCredentials() =>
        Problems.Result(StatusCodes.Status401Unauthorized, ProblemTypes.InvalidCredentials, "Sign-in failed.", "The email address or password is incorrect.");

    private static IResult Locked() =>
        Problems.Result(StatusCodes.Status423Locked, ProblemTypes.AccountLocked, "The account is locked.", "Too many failed attempts. Try again later.");

    private static IResult InvalidCode(int status) =>
        Problems.Result(status, ProblemTypes.InvalidCode, "The code is not valid.");

    private static IResult NoTwoFactorStep() =>
        Problems.Result(StatusCodes.Status401Unauthorized, ProblemTypes.Unauthenticated, "Sign in with your password first.");

    private static IResult AlreadyEnrolled() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.MfaAlreadyEnrolled, "An authenticator is already enrolled.");

    private static IResult InvalidToken() =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.InvalidToken, "The reset link is not valid.", "The link is invalid or has expired. Request a new one.");

    /// <summary>Counts a failed attempt against the client IP's failure bucket, then answers <paramref name="result"/>.</summary>
    private static async Task<IResult> FailedAsync(AccountRateLimiter limits, HttpContext context, string action, IResult result)
    {
        await limits.RecordFailureAsync(context, action);
        return result;
    }

    private static bool Missing(string? value) => string.IsNullOrWhiteSpace(value) || value.Length > MaxInputLength;

    private static string NormalizeTotp(string code) => code.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);

    private static IResult GetAntiforgery(HttpContext context, IAntiforgery antiforgery)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new AntiforgeryResponse(tokens.RequestToken!));
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest body, HttpContext context, SignInManager<IdentityAccount> signIn, UserManager<IdentityAccount> users,
        AccountRateLimiter limits, ILoggerFactory loggers)
    {
        if (Missing(body.Email) || body.Password is null || body.Password.Length > MaxInputLength)
            return Problems.Validation("Email and password are required.");
        var email = body.Email!.Trim();
        if (await limits.HitAsync(context, "login", email) is { } limited)
            return limited;

        // A new sign-in replaces whatever session (full or half-way through two-factor) this browser had.
        if (context.Request.Cookies.ContainsKey(AuthSetup.ApplicationCookieName) || context.Request.Cookies.ContainsKey(AuthSetup.TwoFactorCookieName))
            await signIn.SignOutAsync();

        var user = await users.FindByEmailAsync(email);
        if (user is null)
        {
            // Same work as a wrong password, so response time does not reveal whether the address has an account.
            DummyPasswordCheck(users, body.Password);
            return await FailedAsync(limits, context, "login", InvalidCredentials());
        }

        var result = await signIn.PasswordSignInAsync(user, body.Password, isPersistent: false, lockoutOnFailure: true);
        var log = loggers.CreateLogger(typeof(AccountEndpoints).FullName!);
        if (result.Succeeded)
        {
            LogSignedIn(log, user.Id, user.TwoFactorEnabled ? "complete" : "restricted to authenticator enrollment");
            return TypedResults.Ok(new LoginResponse(false, !user.TwoFactorEnabled));
        }
        if (result.RequiresTwoFactor)
            return TypedResults.Ok(new LoginResponse(true, false));
        if (result.IsLockedOut)
        {
            LogLocked(log, user.Id);
            return await FailedAsync(limits, context, "login", Locked());
        }
        return await FailedAsync(limits, context, "login", InvalidCredentials()); // Failed, or NotAllowed (unconfirmed): the same answer.
    }

    private static readonly Lazy<string> DummyHash = new(() => new PasswordHasher<IdentityAccount>().HashPassword(new IdentityAccount(), Guid.NewGuid().ToString()));

    private static void DummyPasswordCheck(UserManager<IdentityAccount> users, string password) =>
        users.PasswordHasher.VerifyHashedPassword(new IdentityAccount(), DummyHash.Value, password);

    private static async Task<IResult> TwoFactorAsync(
        TwoFactorRequest body, HttpContext context, SignInManager<IdentityAccount> signIn, UserManager<IdentityAccount> users, AccountRateLimiter limits)
    {
        if (Missing(body.Code))
            return Problems.Validation("A code is required.");
        if (body.RememberMachine)
            return Problems.Validation("Remembering this machine is not supported: every sign-in requires the second factor.");
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null)
            return NoTwoFactorStep();
        if (await limits.HitAsync(context, "2fa", user.Id.ToString("N")) is { } limited)
            return limited;

        // Checks the lockout first and counts a wrong code towards it.
        var result = await signIn.TwoFactorAuthenticatorSignInAsync(NormalizeTotp(body.Code!), isPersistent: false, rememberClient: false);
        if (result.Succeeded)
            return TypedResults.NoContent();
        if (result.IsLockedOut || await users.IsLockedOutAsync(user))
            return await FailedAsync(limits, context, "2fa", Locked());
        return await FailedAsync(limits, context, "2fa", InvalidCode(StatusCodes.Status401Unauthorized));
    }

    private static async Task<IResult> RecoveryAsync(
        CodeRequest body, HttpContext context, SignInManager<IdentityAccount> signIn, UserManager<IdentityAccount> users, AccountRateLimiter limits)
    {
        if (Missing(body.Code))
            return Problems.Validation("A recovery code is required.");
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null)
            return NoTwoFactorStep();
        if (await limits.HitAsync(context, "recovery", user.Id.ToString("N")) is { } limited)
            return limited;

        // Identity's recovery-code sign-in neither checks nor counts towards the lockout; this endpoint does both, so the
        // recovery path cannot bypass a lockout earned on the TOTP path (or be brute-forced on its own).
        if (await users.IsLockedOutAsync(user))
            return await FailedAsync(limits, context, "recovery", Locked());
        var failuresBefore = user.AccessFailedCount;
        var result = await signIn.TwoFactorRecoveryCodeSignInAsync(body.Code!.Trim());
        if (result.Succeeded)
        {
            await users.ResetAccessFailedCountAsync(user);
            return TypedResults.NoContent();
        }
        if (result.IsLockedOut)
            return await FailedAsync(limits, context, "recovery", Locked());
        if (user.AccessFailedCount == failuresBefore)
            await users.AccessFailedAsync(user);
        return await FailedAsync(limits, context, "recovery", await users.IsLockedOutAsync(user) ? Locked() : InvalidCode(StatusCodes.Status401Unauthorized));
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, SignInManager<IdentityAccount> signIn, ChatSignOut chat)
    {
        // Chat plan Task 3: the user's chat status goes at once (bounded and never failing: see ChatSignOut).
        await chat.ClearAsync(context.User, context.RequestAborted);
        await signIn.SignOutAsync();
        return TypedResults.NoContent();
    }

    private static async Task<IResult> AcceptInviteAsync(
        AcceptInviteRequest body, HttpContext context, InviteService invites, AccountRateLimiter limits)
    {
        if (Missing(body.Token) || body.Password is null || body.Password.Length > MaxInputLength)
            return Problems.Validation("Token and password are required.");
        if (await limits.HitAsync(context, "invite", null) is { } limited)
            return limited;

        var result = await invites.AcceptAsync(body.Token!.Trim(), body.Password, context.RequestAborted);
        return result.Status switch
        {
            InviteAcceptanceStatus.Accepted => TypedResults.NoContent(),
            InviteAcceptanceStatus.PasswordRejected => Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.PasswordRejected,
                "The password does not meet the requirements.", extensions: new Dictionary<string, object?> { ["errors"] = result.Errors.Select(e => e.Description).ToArray() }),
            InviteAcceptanceStatus.EmailInUse => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.EmailInUse, "An account already uses this email address."),
            _ => await FailedAsync(limits, context, "invite",
                Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.InvalidInvite, "The invitation is not valid.", "The invitation is invalid, used or expired.")),
        };
    }

    /// <summary>
    /// Account recovery fix round 1 (C1): the account behind an enrollment request, or null after the stale session was signed out. The cookie's
    /// security stamp is checked against the database now, not at the cookie's next revalidation (up to 60 s away): a session opened before a
    /// two-factor reset (or a password reset) must never reach enrollment, because enrolling re-issues the cookie with the new stamp and would
    /// let that old session choose the authenticator. Then only a session restricted to enrollment (issued by a password sign-in to an account
    /// without an authenticator) may enroll: a full session of an account whose two-factor is off can only be one from before a reset.
    /// </summary>
    private static async Task<IdentityAccount?> EnrollingAccountAsync(HttpContext context, SignInManager<IdentityAccount> signIn)
    {
        var user = await signIn.ValidateSecurityStampAsync(context.User);
        if (user is not null && (user.TwoFactorEnabled || context.User.IsMfaPending()))
            return user;
        await signIn.SignOutAsync();
        // Final fix S4: when the stamp did not match there is no account object, so the id comes from the cookie (ids only, never an address).
        LogStaleEnrollment(signIn.Logger, user?.Id ?? CookieAccountId(signIn, context.User));
        return null;
    }

    /// <summary>The account id the cookie names (its NameIdentifier claim), or null when it names none.</summary>
    private static Guid? CookieAccountId(SignInManager<IdentityAccount> signIn, ClaimsPrincipal principal) =>
        Guid.TryParse(signIn.UserManager.GetUserId(principal), out var id) ? id : null;

    /// <summary>
    /// Final fix S3: an enrollment write the store refused (for example the account changed under this request: a concurrent reset or a second
    /// tab enrolling) ends this session as a stale one does, so it never shows a key or codes that were not saved.
    /// </summary>
    private static async Task<IResult> RefusedEnrollmentWriteAsync(SignInManager<IdentityAccount> signIn, IdentityAccount user)
    {
        await signIn.SignOutAsync();
        LogEnrollmentWriteRefused(signIn.Logger, user.Id);
        return StaleSession();
    }

    private static IResult StaleSession() =>
        Problems.Result(StatusCodes.Status401Unauthorized, ProblemTypes.Unauthenticated, "Sign in again.",
            "This session ended because the account changed. Sign in with your password.");

    private static async Task<IResult> GetAuthenticatorAsync(
        HttpContext context, SignInManager<IdentityAccount> signIn, UserManager<IdentityAccount> users, IOptions<AccountLinkOptions> links)
    {
        if (await EnrollingAccountAsync(context, signIn) is not { } user)
            return StaleSession();
        // Only while enrolling: an enrolled key is never shown again (re-enrollment needs a step-up flow, not built yet).
        if (user.TwoFactorEnabled)
            return AlreadyEnrolled();

        var key = await users.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key))
        {
            if (!(await users.ResetAuthenticatorKeyAsync(user)).Succeeded)
                return await RefusedEnrollmentWriteAsync(signIn, user);
            key = (await users.GetAuthenticatorKeyAsync(user))!;
            // Creating the key changed the security stamp: re-issue this session's cookie so it survives revalidation.
            await signIn.RefreshSignInAsync(user);
        }

        var issuer = Uri.EscapeDataString(links.Value.AuthenticatorIssuer);
        var label = issuer + ":" + Uri.EscapeDataString(user.Email ?? user.Id.ToString("D"));
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new AuthenticatorResponse(key, $"otpauth://totp/{label}?secret={key}&issuer={issuer}&digits=6&period=30"));
    }

    private static async Task<IResult> VerifyAuthenticatorAsync(
        CodeRequest body, HttpContext context, SignInManager<IdentityAccount> signIn, UserManager<IdentityAccount> users, AccountRateLimiter limits,
        ILoggerFactory loggers)
    {
        if (await EnrollingAccountAsync(context, signIn) is not { } user)
            return StaleSession();
        if (Missing(body.Code))
            return Problems.Validation("A code is required.");
        if (user.TwoFactorEnabled)
            return AlreadyEnrolled();
        if (await limits.HitAsync(context, "enroll", user.Id.ToString("N")) is { } limited)
            return limited;
        if (string.IsNullOrEmpty(await users.GetAuthenticatorKeyAsync(user)))
            return Problems.Validation("Fetch the authenticator key first.");

        if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, NormalizeTotp(body.Code!)))
            return await FailedAsync(limits, context, "enroll", InvalidCode(StatusCodes.Status400BadRequest));

        if (!(await users.SetTwoFactorEnabledAsync(user, true)).Succeeded)
            return await RefusedEnrollmentWriteAsync(signIn, user);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))!.ToArray();
        // Password + a verified code from the new authenticator: re-issue the session as a full (MFA done) one.
        await signIn.SignInWithClaimsAsync(user, new AuthenticationProperties { IsPersistent = false }, [new Claim("amr", "mfa")]);
        LogEnrolled(loggers.CreateLogger(typeof(AccountEndpoints).FullName!), user.Id);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new RecoveryCodesResponse(codes));
    }

    private static async Task<IResult> ForgotPasswordAsync(
        EmailRequest body, HttpContext context, UserManager<IdentityAccount> users, AccountEmailQueue emails, AccountRateLimiter limits,
        IOptions<AccountLinkOptions> links)
    {
        if (Missing(body.Email))
            return Problems.Validation("An email address is required.");
        var email = body.Email!.Trim();
        if (await limits.HitAsync(context, "forgot", email) is { } limited)
            return limited;
        // The answer never says whether an email went out, so there is no failure to tell apart: every request counts against the
        // IP's ceiling (each one can send an email; staff do not ask for a hundred resets in a window).
        await limits.RecordFailureAsync(context, "forgot");

        var user = await users.FindByEmailAsync(email);
        if (user is { EmailConfirmed: true, Email: { } address })
        {
            var token = await users.GeneratePasswordResetTokenAsync(user);
            var link = QueryHelpers.AddQueryString(links.Value.PasswordResetUrl, new Dictionary<string, string?>
            {
                ["email"] = address,
                ["token"] = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token)),
            });
            // User management Task 1, fix round 1: queued and sent outside the request, so the answer neither waits on the provider (its time
            // would tell an existing address from an unknown one) nor fails with it. A full queue drops it (logged with the kind only).
            emails.TryEnqueue(new AccountEmail(AccountEmailKind.PasswordReset, address, link));
        }
        // The same answer whether or not the address has an account.
        return TypedResults.Accepted((string?)null);
    }

    private static async Task<IResult> ResetPasswordAsync(
        ResetPasswordRequest body, HttpContext context, UserManager<IdentityAccount> users, AccountRateLimiter limits)
    {
        if (Missing(body.Email) || Missing(body.Token) || body.NewPassword is null || body.NewPassword.Length > MaxInputLength)
            return Problems.Validation("Email, token and new password are required.");
        var email = body.Email!.Trim();
        if (await limits.HitAsync(context, "reset", email) is { } limited)
            return limited;

        var user = await users.FindByEmailAsync(email);
        string token;
        try
        {
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(body.Token!.Trim()));
        }
        catch (FormatException)
        {
            return await FailedAsync(limits, context, "reset", InvalidToken());
        }
        if (user is null)
            return await FailedAsync(limits, context, "reset", InvalidToken());

        // Changes the security stamp: every existing session of the account ends at its next revalidation (≤ 60 s).
        var result = await users.ResetPasswordAsync(user, token, body.NewPassword);
        if (result.Succeeded)
            return TypedResults.NoContent();
        // Password rules are only checked after the token is accepted, so this answer needs a valid link.
        return result.Errors.All(e => e.Code.StartsWith("Password", StringComparison.Ordinal))
            ? Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.PasswordRejected, "The password does not meet the requirements.",
                extensions: new Dictionary<string, object?> { ["errors"] = result.Errors.Select(e => e.Description).ToArray() })
            : await FailedAsync(limits, context, "reset", InvalidToken());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} signed in ({State})")]
    private static partial void LogSignedIn(ILogger logger, Guid accountId, string state);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId} is locked out")]
    private static partial void LogLocked(ILogger logger, Guid accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Enrollment refused to a stale session of account {AccountId}; the session was signed out")]
    private static partial void LogStaleEnrollment(ILogger logger, Guid? accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Enrollment write refused for account {AccountId} (the account changed); the session was signed out")]
    private static partial void LogEnrollmentWriteRefused(ILogger logger, Guid accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} enrolled an authenticator")]
    private static partial void LogEnrolled(ILogger logger, Guid accountId);
}
