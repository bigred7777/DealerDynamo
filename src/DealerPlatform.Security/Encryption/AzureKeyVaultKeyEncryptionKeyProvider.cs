using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Security.Encryption;

/// <summary>Settings for <see cref="AzureKeyVaultKeyEncryptionKeyProvider"/> (section <c>Security:Kek:AzureKeyVault</c>, read by <see cref="KeyEncryptionSetup"/>).</summary>
/// <param name="KeyId">The key: unversioned (use the current version, re-resolved every <paramref name="RefreshInterval"/>) or versioned (pinned).</param>
/// <param name="ManagedIdentityClientId">Client id of a user-assigned managed identity; null for the system-assigned one or other ambient credentials.</param>
/// <param name="RefreshInterval">How often the key's current version is re-resolved.</param>
public sealed record AzureKeyVaultKekOptions(KeyVaultKeyIdentifier KeyId, string? ManagedIdentityClientId, TimeSpan RefreshInterval)
{
    /// <summary>Per-attempt timeout of a Key Vault (and token) request. Default 3 s.</summary>
    public TimeSpan NetworkTimeout { get; init; } = KeyEncryptionSetup.DefaultNetworkTimeout;

    /// <summary>Retries after the first attempt. Default 2: a call takes at most (1 + MaxRetries) × NetworkTimeout plus backoff.</summary>
    public int MaxRetries { get; init; } = KeyEncryptionSetup.DefaultMaxRetries;
}

/// <summary>
/// Production KEK: an RSA 3072 key in Azure Key Vault (<c>RSA</c>, or <c>RSA-HSM</c> on Premium / Managed HSM), used through
/// <c>WrapKey</c>/<c>UnwrapKey</c> with RSA-OAEP-256. The private key never leaves Key Vault and the data key never leaves this
/// process unwrapped.
/// <para>
/// Context binding (RSA-OAEP has no associated data): the wrapped payload is 64 bytes,
/// <c>dek(32) ‖ SHA-256(UTF-8("dp-kek-v1|" + Scope + "|" + KeyId))</c>. Unwrap checks the length is exactly 64 and compares the
/// hash for the supplied <see cref="DataKeyContext"/> in constant time, so a wrapped key copied to another tenant, scope or key id
/// does not unwrap. The payload buffer is zeroed after use.
/// </para>
/// <para>
/// KEK ids are versioned key identifiers (<c>https://{vault}/keys/{name}/{version}</c>, canonical lower-case host).
/// <see cref="Wrap"/> uses one snapshot of the current version for both the wrap and the id it returns, so a rotation can never
/// mislabel a wrapped key. <see cref="Unwrap"/> uses the stored version, so keys wrapped under older versions keep working; a
/// stored id whose vault host, port or key name differs from the configured key is refused before any call (an attacker who can
/// write the column cannot redirect unwraps to a vault of theirs).
/// </para>
/// <para>
/// Error mapping. Unwrap: 404 (unknown key or version), 400 (the ciphertext does not decrypt) and a context mismatch throw
/// <see cref="CryptographicException"/> ("not authentic / unknown KEK"). Everything else (network failures, timeouts, 429, 5xx,
/// 401/403 such as a missing role assignment or a disabled version, credential failures, exhausted retries) throws
/// <see cref="KeyEncryptionUnavailableException"/>, for Wrap too. Messages carry the HTTP status only, never the vault name.
/// </para>
/// <para>
/// The current version is resolved on first use and then every <see cref="AzureKeyVaultKekOptions.RefreshInterval"/>; while one
/// thread refreshes, others keep wrapping under the version they have. If a refresh fails, the last known version (still valid)
/// is kept and the refresh retried after a minute. With no known version yet, Wrap throws <see cref="KeyEncryptionUnavailableException"/>,
/// and that failure is remembered for 5 seconds: callers that arrive (or were waiting) meanwhile fail at once instead of each
/// spending a full Key Vault attempt in turn on a request thread.
/// </para>
/// <para>
/// Data Protection wrap hold: for 30 seconds after any unwrap failed as unavailable, a wrap for
/// <see cref="DataKeyContext.DataProtectionScope"/> throws <see cref="KeyEncryptionUnavailableException"/>. The hold is never
/// cleared early: within one key-ring load Data Protection may fail on its newest key, succeed on an older fallback key and then ask
/// for a new key, and a successful unwrap must not let that through. Without the hold, a partial outage (unwraps failing while wraps
/// succeed, e.g. throttled unwraps or the SDK wrapping locally with a cached public key) makes Data Protection write a new key and
/// cache that degraded key ring until its next refresh (up to a day); with it the ring load fails and is retried. Tenant data
/// keys are not held: <see cref="DataKeyStore"/> creates one only when a tenant has no active key, never because an unwrap failed.
/// </para>
/// </summary>
public sealed class AzureKeyVaultKeyEncryptionKeyProvider : IKeyEncryptionKeyProvider
{
    private const string ContextLabel = "dp-kek-v1|";
    private const int DataKeySize = 32;
    private const int PayloadSize = DataKeySize + SHA256.HashSizeInBytes;
    private static readonly TimeSpan RetryAfterFailedRefresh = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WrapHoldAfterUnavailableUnwrap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstResolveFailureMemory = TimeSpan.FromSeconds(5);

    private readonly KeyVaultKeyIdentifier _key;
    private readonly IKeyVaultKeyClient _client;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _refreshInterval;
    private readonly ILogger _logger;
    private readonly Lock _refreshGate = new();
    private volatile CurrentVersion? _current;
    private long _wrapsHeldUntilTicks; // UTC ticks; Data Protection wraps only
    private volatile ResolveFailure? _resolveFailure; // last failed resolve while no version was known

    public AzureKeyVaultKeyEncryptionKeyProvider(AzureKeyVaultKekOptions options, IKeyVaultKeyClient client, TimeProvider? clock = null,
        ILogger<AzureKeyVaultKeyEncryptionKeyProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _key = options.KeyId ?? throw new ArgumentException("A key identifier is required.", nameof(options));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _clock = clock ?? TimeProvider.System;
        _refreshInterval = options.RefreshInterval > TimeSpan.Zero ? options.RefreshInterval : KeyEncryptionSetup.DefaultRefreshInterval;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        if (_key.Version is not null)
            _current = new CurrentVersion(_key, _key.ToString(), DateTimeOffset.MaxValue); // pinned: never re-resolved
    }

    /// <summary>
    /// The versioned KEK id the next <see cref="Wrap"/> would use, resolving it if needed (a Key Vault call). For diagnostics and
    /// start-up checks only: never store it beside a wrap made separately (use <see cref="WrappedDataKey.KekId"/>).
    /// </summary>
    public string CurrentKekId => Current().KekId;

    public WrappedDataKey Wrap(byte[] dek, DataKeyContext context)
    {
        ArgumentNullException.ThrowIfNull(dek);
        ArgumentNullException.ThrowIfNull(context);
        if (dek.Length != DataKeySize)
            throw new ArgumentException($"A data key is exactly {DataKeySize} bytes.", nameof(dek));

        if (context.Scope == DataKeyContext.DataProtectionScope && _clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _wrapsHeldUntilTicks))
            throw new KeyEncryptionUnavailableException(
                "Key Vault could not unwrap a data key moments ago; new Data Protection keys are held back so that none is created while existing ones cannot be read.");

        var current = Current(); // one snapshot: the version that wraps is the version returned
        var payload = new byte[PayloadSize];
        try
        {
            dek.CopyTo(payload, 0);
            ContextHash(context, payload.AsSpan(DataKeySize));
            var wrapped = Call(() => _client.WrapKey(current.Id.Uri, payload), "wrap", unwrapping: false);
            return new WrappedDataKey(current.KekId, wrapped);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        ArgumentNullException.ThrowIfNull(context);
        if (!KeyVaultKeyIdentifier.TryParse(kekId, out var id) || id.Version is null || !id.IsSameKey(_key))
            throw new CryptographicException("The data key was wrapped by a key-encryption key this provider does not hold.");

        byte[] payload;
        try
        {
            payload = Call(() => _client.UnwrapKey(id.Uri, wrapped), "unwrap", unwrapping: true);
        }
        catch (KeyEncryptionUnavailableException)
        {
            // Never cleared early (see the class remarks): only extended, and it expires on its own.
            Interlocked.Exchange(ref _wrapsHeldUntilTicks, (_clock.GetUtcNow() + WrapHoldAfterUnavailableUnwrap).UtcTicks);
            throw;
        }

        try
        {
            if (payload.Length != PayloadSize)
                throw new CryptographicException("The unwrapped data key is malformed.");
            Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
            ContextHash(context, expected);
            if (!CryptographicOperations.FixedTimeEquals(payload.AsSpan(DataKeySize), expected))
                throw new CryptographicException("The wrapped data key does not belong to this context.");
            return payload.AsSpan(0, DataKeySize).ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static void ContextHash(DataKeyContext context, Span<byte> destination) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(ContextLabel + context.Scope + "|" + context.KeyId), destination);

    private CurrentVersion Current()
    {
        var current = _current;
        if (current is not null && _clock.GetUtcNow() < current.RefreshAt)
            return current;

        // One refresher at a time; while it talks to Key Vault the others keep the version they have (it is still valid).
        if (current is not null)
        {
            if (!_refreshGate.TryEnter())
                return current;
        }
        else
        {
            ThrowIfFirstResolveFailedRecently(); // fail fast instead of queueing for another full attempt
            _refreshGate.Enter();
        }

        try
        {
            current = _current;
            var now = _clock.GetUtcNow();
            if (current is not null && now < current.RefreshAt)
                return current;
            if (current is null)
                ThrowIfFirstResolveFailedRecently(); // waited behind an attempt that just failed
            try
            {
                var resolved = Call(() => _client.GetCurrentKeyId(_key.Name), "resolve the current version of", unwrapping: false);
                if (!KeyVaultKeyIdentifier.TryParse(resolved.AbsoluteUri, out var id) || id.Version is null || !id.IsSameKey(_key))
                    throw new KeyEncryptionUnavailableException("Key Vault returned a key identifier that is not a version of the configured key.");
                _resolveFailure = null;
                return _current = new CurrentVersion(id, id.ToString(), now + _refreshInterval);
            }
            catch (KeyEncryptionUnavailableException e) when (current is null)
            {
                _resolveFailure = new ResolveFailure(e, _clock.GetUtcNow() + FirstResolveFailureMemory);
                throw;
            }
            catch (KeyEncryptionUnavailableException e) when (current is not null)
            {
                // Keep wrapping under the last known version (still valid for wrap and unwrap); try again in a minute.
                _logger.LogWarning("Could not refresh the key-encryption key's current version from Key Vault ({Reason}); keeping the previous version.", e.Message);
                return _current = current with { RefreshAt = now + RetryAfterFailedRefresh };
            }
        }
        finally
        {
            _refreshGate.Exit();
        }
    }

    /// <summary>Maps Key Vault failures onto the provider contract (see the class remarks). Messages never include the vault.</summary>
    private static T Call<T>(Func<T> operation, string what, bool unwrapping)
    {
        try
        {
            return operation();
        }
        catch (RequestFailedException e) when (unwrapping && e.Status == 404)
        {
            throw new CryptographicException("Key Vault does not hold the key-encryption key version this data key was wrapped with.", e);
        }
        catch (RequestFailedException e) when (unwrapping && e.Status == 400)
        {
            throw new CryptographicException("Key Vault could not unwrap the data key: it is not authentic.", e);
        }
        catch (RequestFailedException e)
        {
            var reason = e.Status == 0 ? "the request did not reach Key Vault" : $"HTTP {e.Status}";
            throw new KeyEncryptionUnavailableException($"Key Vault could not {what} the key-encryption key ({reason}).", e);
        }
        catch (AuthenticationFailedException e)
        {
            throw new KeyEncryptionUnavailableException($"Could not authenticate to Key Vault to {what} the key-encryption key.", e);
        }
        catch (AggregateException e)
        {
            // Azure.Core throws this when its retries are exhausted (each attempt timed out or failed transiently); 404/400 are not retried.
            throw new KeyEncryptionUnavailableException($"Key Vault could not {what} the key-encryption key (retries exhausted).", e);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            throw new KeyEncryptionUnavailableException($"Key Vault could not {what} the key-encryption key (the request failed or timed out).", e);
        }
    }

    private void ThrowIfFirstResolveFailedRecently()
    {
        if (_resolveFailure is { } failure && _clock.GetUtcNow() < failure.Until)
            throw new KeyEncryptionUnavailableException(failure.Exception.Message, failure.Exception);
    }

    private sealed record ResolveFailure(KeyEncryptionUnavailableException Exception, DateTimeOffset Until);

    private sealed record CurrentVersion(KeyVaultKeyIdentifier Id, string KekId, DateTimeOffset RefreshAt);
}
