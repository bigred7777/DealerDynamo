namespace DealerPlatform.Security.Encryption;

/// <summary>
/// The fixed purpose strings. A purpose is part of each ciphertext's associated data, so a value copied to another column
/// fails to decrypt. The last segment is the short field name written to the read audit ("Read:Ssn").
/// </summary>
public static class Purposes
{
    public const string CustomerSsn = "crm.CustomerSensitive.Ssn";
    public const string CustomerDateOfBirth = "crm.CustomerSensitive.DateOfBirth";
    public const string CustomerDriverLicenseNumber = "crm.CustomerSensitive.DriverLicenseNumber";
    public const string CreditApplicationIncome = "fi.CreditApplication.Income";
    public const string CreditApplicationEmployer = "fi.CreditApplication.Employer";
    public const string CreditApplicationResidence = "fi.CreditApplication.Residence";
    public const string CreditReport = "fi.CreditReport.Report";

    /// <summary>
    /// A messaging provider connection's credential JSON (Plan 4 Task 5, spec 7.3), one blob per <c>integration.ProviderConnectionSecret</c>
    /// row; the row id is that row's <c>Id</c> (new for every version). Read audit: <c>Read:Credentials</c>.
    /// </summary>
    public const string ProviderConnectionCredentials = "integration.ProviderConnectionSecret.Credentials";

    /// <summary>
    /// A brand unit's 10DLC business profile PII (Plan 4 Task 10, spec 7.7): the EIN and the authorized contact's name, email and phone, as one
    /// JSON blob per <c>integration.MessagingBusinessProfile</c> row; the row id is the brand unit's <c>business-profile</c>
    /// <c>integration.MessagingOnboarding</c> row id. Read audit: <c>Read:BusinessProfile</c>.
    /// </summary>
    public const string MessagingOnboardingBusinessProfile = "integration.MessagingOnboarding.BusinessProfile";

    /// <summary>
    /// A provider webhook route key (Plan 4 Task 9, spec 7.4), one per <c>integration.ProviderWebhookRoute</c> row (whose lookup column is the
    /// key's SHA-256); the row id is that row's <c>Id</c>. Read by the send adapter to build each message's status callback URL. No read audit:
    /// the key only routes a callback, whose provider signature is still verified.
    /// </summary>
    public const string ProviderWebhookRouteKey = "integration.ProviderWebhookRoute.Key";

    /// <summary>
    /// A dealership person's email address (people data encryption, Task 2), in <c>platform.User.EmailEncrypted</c>; the row id is the
    /// person's <c>User.Id</c>. Written by <c>PeopleWriter</c> and read only by <c>PeopleDirectory</c> (no read audit: the People pages and
    /// every name shown in the app read it).
    /// </summary>
    public const string PersonEmail = "platform.User.Email";

    /// <summary>A dealership person's name, in <c>platform.User.DisplayNameEncrypted</c>; bound like <see cref="PersonEmail"/>.</summary>
    public const string PersonDisplayName = "platform.User.DisplayName";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        CustomerSsn, CustomerDateOfBirth, CustomerDriverLicenseNumber,
        CreditApplicationIncome, CreditApplicationEmployer, CreditApplicationResidence, CreditReport,
        ProviderConnectionCredentials, MessagingOnboardingBusinessProfile, ProviderWebhookRouteKey,
        PersonEmail, PersonDisplayName,
    };

    internal static void EnsureKnown(string purpose)
    {
        ArgumentNullException.ThrowIfNull(purpose);
        if (!All.Contains(purpose))
            throw new ArgumentException("Unknown encryption purpose.", nameof(purpose));
    }

    /// <summary>"crm.CustomerSensitive.Ssn" gives "Ssn".</summary>
    public static string FieldName(string purpose) => purpose[(purpose.LastIndexOf('.') + 1)..];
}
