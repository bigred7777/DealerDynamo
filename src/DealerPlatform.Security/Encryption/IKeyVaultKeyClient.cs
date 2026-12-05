using System.Collections.Concurrent;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace DealerPlatform.Security.Encryption;

/// <summary>
/// The Key Vault operations <see cref="AzureKeyVaultKeyEncryptionKeyProvider"/> needs: a seam so the provider (and its error
/// mapping) is tested offline. Implementations throw Azure's own exceptions (<see cref="Azure.RequestFailedException"/>,
/// <see cref="AuthenticationFailedException"/>, ...) unchanged; the provider maps them.
/// </summary>
public interface IKeyVaultKeyClient
{
    /// <summary>The versioned key identifier (kid) of <paramref name="keyName"/>'s current version.</summary>
    Uri GetCurrentKeyId(string keyName);

    /// <summary>Wraps <paramref name="key"/> with RSA-OAEP-256 under the versioned key <paramref name="keyId"/>.</summary>
    byte[] WrapKey(Uri keyId, byte[] key);

    /// <summary>Unwraps <paramref name="encryptedKey"/> with RSA-OAEP-256 under the versioned key <paramref name="keyId"/>.</summary>
    byte[] UnwrapKey(Uri keyId, byte[] encryptedKey);
}

/// <summary>
/// <see cref="IKeyVaultKeyClient"/> over the Azure SDK: one <see cref="KeyClient"/> for the vault and one
/// <see cref="CryptographyClient"/> per versioned kid, cached, so keys wrapped under older versions keep unwrapping after a
/// rotation. Synchronous, because <see cref="IKeyEncryptionKeyProvider"/> is. Retries are short (3 retries, exponential from
/// 200 ms up to 2 s, 10 s network timeout): unwrapped data keys are cached by the callers, so a caller waits on Key Vault rarely,
/// and should not hang when it is down.
/// </summary>
public sealed class AzureKeyVaultKeyClient : IKeyVaultKeyClient
{
    private readonly TokenCredential _credential;
    private readonly KeyClient _keys;
    private readonly ConcurrentDictionary<Uri, CryptographyClient> _crypto = new();

    public AzureKeyVaultKeyClient(Uri vaultUri, TokenCredential credential)
    {
        ArgumentNullException.ThrowIfNull(vaultUri);
        _credential = credential ?? throw new ArgumentNullException(nameof(credential));
        _keys = new KeyClient(vaultUri, credential, Configure(new KeyClientOptions()));
    }

    /// <summary>
    /// <see cref="DefaultAzureCredential"/> without the interactive (browser) credential, so a server never waits on a sign-in
    /// prompt; uses the user-assigned managed identity <paramref name="managedIdentityClientId"/> when given (system-assigned
    /// otherwise). No client secret is ever read from configuration.
    /// </summary>
    public static TokenCredential CreateCredential(string? managedIdentityClientId)
    {
        var options = new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true };
        if (!string.IsNullOrWhiteSpace(managedIdentityClientId))
            options.ManagedIdentityClientId = managedIdentityClientId;
        return new DefaultAzureCredential(options);
    }

    public Uri GetCurrentKeyId(string keyName) => _keys.GetKey(keyName).Value.Id;

    public byte[] WrapKey(Uri keyId, byte[] key) => Crypto(keyId).WrapKey(KeyWrapAlgorithm.RsaOaep256, key).EncryptedKey;

    public byte[] UnwrapKey(Uri keyId, byte[] encryptedKey) => Crypto(keyId).UnwrapKey(KeyWrapAlgorithm.RsaOaep256, encryptedKey).Key;

    private CryptographyClient Crypto(Uri keyId) =>
        _crypto.GetOrAdd(keyId, id => new CryptographyClient(id, _credential, Configure(new CryptographyClientOptions())));

    private static T Configure<T>(T options) where T : Azure.Core.ClientOptions
    {
        options.Retry.Mode = RetryMode.Exponential;
        options.Retry.MaxRetries = 3;
        options.Retry.Delay = TimeSpan.FromMilliseconds(200);
        options.Retry.MaxDelay = TimeSpan.FromSeconds(2);
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(10);
        return options;
    }
}

/// <summary>
/// A Key Vault (or Managed HSM) key identifier: <c>https://{host}/keys/{name}</c> or <c>https://{host}/keys/{name}/{version}</c>,
/// nothing else (no user info, query or fragment; names and versions are letters, digits and dashes). <see cref="ToString"/> is
/// the canonical form (lower-case host), used as the stored KEK id.
/// </summary>
public sealed record KeyVaultKeyIdentifier(string Authority, string Name, string? Version)
{
    /// <summary>The vault, e.g. <c>https://{vault}.vault.azure.net/</c>.</summary>
    public Uri VaultUri => new($"https://{Authority}/");

    public Uri Uri => new(ToString());

    public KeyVaultKeyIdentifier WithVersion(string version) => this with { Version = version };

    /// <summary>The same vault and key name (host compared case-insensitively, port exactly), any version.</summary>
    public bool IsSameKey(KeyVaultKeyIdentifier other) =>
        string.Equals(Authority, other.Authority, StringComparison.Ordinal) && string.Equals(Name, other.Name, StringComparison.Ordinal);

    public override string ToString() => Version is null ? $"https://{Authority}/keys/{Name}" : $"https://{Authority}/keys/{Name}/{Version}";

    public static KeyVaultKeyIdentifier Parse(string value) =>
        TryParse(value, out var id) ? id : throw new FormatException("Not a Key Vault key identifier.");

    public static bool TryParse(string? value, out KeyVaultKeyIdentifier id)
    {
        id = null!;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.HostNameType != UriHostNameType.Dns)
            return false;
        var path = uri.AbsolutePath;
        if (!path.StartsWith('/'))
            return false;
        var segments = path[1..].Split('/');
        if (segments.Length is < 2 or > 3 || segments[0] != "keys" || !segments.Skip(1).All(IsName))
            return false;
        var authority = uri.IsDefaultPort ? uri.IdnHost.ToLowerInvariant() : $"{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";
        id = new KeyVaultKeyIdentifier(authority, segments[1], segments.Length == 3 ? segments[2] : null);
        return true;
    }

    private static bool IsName(string segment) =>
        segment.Length is > 0 and <= 127 && segment.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
