using System.Collections.Concurrent;
using Azure.Core;
using Azure.Core.Pipeline;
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
/// rotation. Synchronous, because <see cref="IKeyEncryptionKeyProvider"/> is, so calls run on request threads: the latency is
/// bounded by <see cref="AzureKeyVaultKekOptions.NetworkTimeout"/> (default 3 s) per attempt and
/// <see cref="AzureKeyVaultKekOptions.MaxRetries"/> (default 2) retries with exponential backoff from 200 ms (at most 2 s), which is
/// about 10 s per call with the defaults. The credential's token requests use the same budget.
/// </summary>
public sealed class AzureKeyVaultKeyClient : IKeyVaultKeyClient
{
    private readonly TokenCredential _credential;
    private readonly KeyClient _keys;
    private readonly AzureKeyVaultKekOptions _options;
    private readonly HttpPipelineTransport? _transport;
    private readonly ConcurrentDictionary<Uri, CryptographyClient> _crypto = new();

    /// <param name="transport">Replaces the HTTP transport (tests); null for the default.</param>
    public AzureKeyVaultKeyClient(AzureKeyVaultKekOptions options, TokenCredential credential, HttpPipelineTransport? transport = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _credential = credential ?? throw new ArgumentNullException(nameof(credential));
        _transport = transport;
        _keys = new KeyClient(options.KeyId.VaultUri, credential, Configure(new KeyClientOptions()));
    }

    /// <summary>
    /// <see cref="DefaultAzureCredential"/> options: never the interactive browser credential, and outside Development none of the
    /// developer credentials either (Azure CLI, Azure PowerShell, Azure Developer CLI, Visual Studio, VS Code), which would spawn
    /// processes on a request thread when managed identity fails. Environment, workload identity and managed identity stay; the
    /// user-assigned managed identity <paramref name="managedIdentityClientId"/> is used when given. No client secret is read from
    /// configuration. Token requests get the same retry budget as Key Vault calls.
    /// </summary>
    public static DefaultAzureCredentialOptions CredentialOptions(string? managedIdentityClientId, bool allowDeveloperCredentials,
        TimeSpan networkTimeout, int maxRetries)
    {
        var options = new DefaultAzureCredentialOptions
        {
            ExcludeInteractiveBrowserCredential = true,
            ExcludeAzureCliCredential = !allowDeveloperCredentials,
            ExcludeAzurePowerShellCredential = !allowDeveloperCredentials,
            ExcludeAzureDeveloperCliCredential = !allowDeveloperCredentials,
            ExcludeVisualStudioCredential = !allowDeveloperCredentials,
            ExcludeVisualStudioCodeCredential = !allowDeveloperCredentials,
        };
        if (!string.IsNullOrWhiteSpace(managedIdentityClientId))
            options.ManagedIdentityClientId = managedIdentityClientId;
        Configure(options, networkTimeout, maxRetries);
        return options;
    }

    /// <summary>The credential for <paramref name="options"/>; <paramref name="allowDeveloperCredentials"/> only in Development (see <see cref="KeyEncryptionSetup.AllowDeveloperCredentials"/>).</summary>
    public static TokenCredential CreateCredential(AzureKeyVaultKekOptions options, bool allowDeveloperCredentials = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new DefaultAzureCredential(CredentialOptions(options.ManagedIdentityClientId, allowDeveloperCredentials, options.NetworkTimeout, options.MaxRetries));
    }

    public Uri GetCurrentKeyId(string keyName) => _keys.GetKey(keyName).Value.Id;

    public byte[] WrapKey(Uri keyId, byte[] key) => Crypto(keyId).WrapKey(KeyWrapAlgorithm.RsaOaep256, key).EncryptedKey;

    public byte[] UnwrapKey(Uri keyId, byte[] encryptedKey) => Crypto(keyId).UnwrapKey(KeyWrapAlgorithm.RsaOaep256, encryptedKey).Key;

    private CryptographyClient Crypto(Uri keyId) =>
        _crypto.GetOrAdd(keyId, id => new CryptographyClient(id, _credential, Configure(new CryptographyClientOptions())));

    private T Configure<T>(T options) where T : ClientOptions
    {
        Configure(options, _options.NetworkTimeout, _options.MaxRetries);
        if (_transport is not null)
            options.Transport = _transport;
        return options;
    }

    private static void Configure(ClientOptions options, TimeSpan networkTimeout, int maxRetries)
    {
        options.Retry.Mode = RetryMode.Exponential;
        options.Retry.MaxRetries = maxRetries;
        options.Retry.Delay = TimeSpan.FromMilliseconds(200);
        options.Retry.MaxDelay = TimeSpan.FromSeconds(2);
        options.Retry.NetworkTimeout = networkTimeout;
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
