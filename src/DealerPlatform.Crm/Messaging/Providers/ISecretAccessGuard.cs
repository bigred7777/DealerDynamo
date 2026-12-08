namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// Whether the code running now may decrypt provider connection secrets (Plan 4 Task 9; spec 7.3: "impersonating operators never trigger
/// decrypts"). <see cref="ConnectionSecretReader"/> asks before every read. The Workers have no request and always may (the default,
/// <see cref="AlwaysAllowSecretAccess"/>); the API's guard refuses while the current request is an operator's impersonation. Webhook
/// verification runs on anonymous requests with no impersonation, so it is unaffected. Singleton.
/// </summary>
public interface ISecretAccessGuard
{
    /// <summary>True when the current caller may read secrets.</summary>
    bool MayReadSecrets { get; }
}

/// <summary>The guard for hosts without requests (the Workers): secrets may always be read.</summary>
public sealed class AlwaysAllowSecretAccess : ISecretAccessGuard
{
    public bool MayReadSecrets => true;
}

/// <summary>A secret read refused because an operator is impersonating (no decrypt was attempted). Carries no ids beyond the connection.</summary>
public sealed class SecretAccessDeniedException(Guid connectionId)
    : InvalidOperationException($"Reading the secret of connection {connectionId} is refused while an operator is impersonating.")
{
    public Guid ConnectionId { get; } = connectionId;
}
