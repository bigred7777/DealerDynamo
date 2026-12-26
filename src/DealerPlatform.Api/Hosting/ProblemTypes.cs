namespace DealerPlatform.Api.Hosting;

/// <summary>The <c>type</c> URIs of the API's RFC 9457 problem details.</summary>
public static class ProblemTypes
{
    private const string Base = "https://dealer-platform/errors/";

    public const string Unauthenticated = Base + "unauthenticated";
    public const string Forbidden = Base + "forbidden";
    public const string MfaEnrollmentRequired = Base + "mfa-enrollment-required";
    public const string MfaAlreadyEnrolled = Base + "mfa-already-enrolled";
    public const string TenantAccessDenied = Base + "tenant-access-denied";
    public const string InvalidCredentials = Base + "invalid-credentials";
    public const string InvalidCode = Base + "invalid-code";
    public const string AccountLocked = Base + "account-locked";
    public const string RateLimited = Base + "rate-limited";
    public const string AntiforgeryInvalid = Base + "antiforgery-invalid";
    public const string ValidationFailed = Base + "validation-failed";
    public const string InvalidToken = Base + "invalid-token";
    public const string InvalidInvite = Base + "invalid-invite";
    public const string PasswordRejected = Base + "password-rejected";
    public const string EmailInUse = Base + "email-in-use";
    public const string NotFound = Base + "not-found";
    public const string Conflict = Base + "conflict";
    public const string PreconditionFailed = Base + "precondition-failed";
    public const string PreconditionRequired = Base + "precondition-required";
    public const string ServerError = Base + "server-error";
    public const string InviteEmailFailed = Base + "invite-email-failed";
    public const string AdfRejected = Base + "adf-rejected";
    public const string PayloadTooLarge = Base + "payload-too-large";
    public const string UnsupportedMediaType = Base + "unsupported-media-type";
    public const string InvalidSignature = Base + "invalid-signature";
    public const string InvalidTransition = Base + "invalid-transition";
    public const string InvalidStage = Base + "invalid-stage";
    public const string SoldViaDealBooking = Base + "sold-via-deal-booking";
    public const string ServiceUnavailable = Base + "service-unavailable";
    public const string QuietHours = Base + "quiet-hours";
    public const string NoSenderAddress = Base + "no-sender-address";
    public const string NoSalespersonAvailable = Base + "no-salesperson-available";
    public const string VisitAlreadyEnded = Base + "visit-already-ended";

    /// <summary>
    /// The customer has an open visit at the store that is not known to be from an earlier store day: one from today, or any open one when the
    /// store has no time zone (CRM return visits Task 1). The <c>visitId</c>, <c>arrivedAt</c> and
    /// <c>salespersonId</c> extensions say which.
    /// </summary>
    public const string CustomerAlreadyInShowroom = Base + "customer-already-in-showroom";

    public const string Overlap = Base + "overlap";
    public const string InvalidStatus = Base + "invalid-status";
    public const string OptedOut = Base + "opted-out";
    public const string EntitlementOverlap = Base + "entitlement-overlap";

    /// <summary>
    /// The store has no time zone set, or not a known one, so its day cannot be worked out (CRM showroom Task 2: the showroom board).
    /// </summary>
    public const string NoTimeZone = Base + "no-time-zone";

    /// <summary>A Closed tenant's status cannot change (Plan 5 Task 2, <c>platform.usp_SetTenantStatus</c> error 50076).</summary>
    public const string TenantClosed = Base + "tenant-closed";

    /// <summary>An impersonation session has ended or reached its maximum lifetime and cannot be renewed (Plan 5 Task 6).</summary>
    public const string ImpersonationExpired = Base + "impersonation-expired";

    /// <summary>An onboarding step was set Done while an earlier step of its track is not Done (Plan 4 Task 10).</summary>
    public const string OnboardingOutOfOrder = Base + "onboarding-out-of-order";

    /// <summary>SmsBrand/business-profile set Done while the brand unit has no stored business profile (Plan 4 Task 10).</summary>
    public const string OnboardingProfileMissing = Base + "onboarding-profile-missing";

    /// <summary>A rooftop brand unit cannot be reverted once its brand is registered (Plan 4 Task 10).</summary>
    public const string OnboardingBrandRegistered = Base + "onboarding-brand-registered";

    /// <summary>
    /// A rooftop brand unit cannot be reverted while it holds provider objects or its brand is being registered (Plan 4 Task 12); the
    /// <c>reasonCode</c> extension says which.
    /// </summary>
    public const string OnboardingBrandSubmitted = Base + "onboarding-brand-submitted";

    /// <summary>An onboarding provisioning action could not run (Plan 4 Task 12); the <c>reasonCode</c> extension says why.</summary>
    public const string ProvisioningFailed = Base + "provisioning-failed";

    /// <summary>
    /// User management Task 3 (spec U5): the address is already used by a person of this dealership (case and surrounding spaces ignored); the
    /// <c>personId</c> extension names that person. Nothing is ever said about other dealerships.
    /// </summary>
    public const string PersonAddressInUse = Base + "person-address-in-use";

    /// <summary>User management Task 3 (spec U8 a): the change would leave the dealership without an Active administrator.</summary>
    public const string LastAdministrator = Base + "last-administrator";

    /// <summary>User management Task 3 (spec U8 b): an administrator cannot deactivate themselves or switch off their own Administrator.</summary>
    public const string CannotChangeYourself = Base + "cannot-change-yourself";

    /// <summary>User management Task 3 (spec U6): an invitation is sent only to a person who has not joined (Invited, or invitation withdrawn).</summary>
    public const string PersonNotInvitable = Base + "person-not-invitable";

    /// <summary>User management Task 3 (spec U7): only a person who joined (accepted an invitation) is reactivated; invite the others again.</summary>
    public const string PersonNotJoined = Base + "person-not-joined";

    /// <summary>
    /// Account recovery Task 2 (spec R1): staff make only an Active person an administrator; not an Invited person, a deactivated one or a
    /// withdrawn invitation.
    /// </summary>
    public const string PersonNotActive = Base + "person-not-active";

    /// <summary>The type URI for a fixed slug such as a consent-denial reason (<c>sms-no-optin</c>, <c>email-opted-out</c>, ...).</summary>
    public static string ForSlug(string slug) => Base + slug;
}
