using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Xml.Linq;
using Azure;
using Azure.Identity;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Migrator;
using DealerPlatform.Platform.Tests.Api;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>
/// Task 16: the Azure Key Vault KEK provider, offline. <see cref="FakeKeyVault"/> stands in for Key Vault behind the
/// <see cref="IKeyVaultKeyClient"/> seam with real in-process RSA 3072 keys and real RSA-OAEP-256, several versions per key,
/// and Azure's own exception types for 404, 400 and transient failures.
/// </summary>
[Collection("platform")]
public sealed class KeyVaultKekTests(PlatformFixture platform)
{
    private const string Vault = "https://fake-vault.vault.azure.net";
    private const string KeyName = "dp-kek";
    private static readonly string KeyUri = $"{Vault}/keys/{KeyName}";

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static AzureKeyVaultKeyEncryptionKeyProvider Provider(FakeKeyVault vault, TimeProvider? clock = null, string? keyId = null) =>
        new(new AzureKeyVaultKekOptions(KeyVaultKeyIdentifier.Parse(keyId ?? KeyUri), null, TimeSpan.FromHours(1)), vault, clock ?? new ShiftableTimeProvider());

    private static readonly Guid Row = Guid.NewGuid();
    private static readonly DataKeyContext Ctx = DataKeyContext.ForTenant(Guid.NewGuid(), "dek-20261205000000-0a1b2c3d");

    [Fact]
    public void Wrap_unwrap_round_trip()
    {
        using var vault = new FakeKeyVault();
        var kek = Provider(vault);
        var dek = RandomNumberGenerator.GetBytes(32);

        var wrapped = kek.Wrap(dek, Ctx);

        Assert.Equal(vault.CurrentKid, wrapped.KekId);
        Assert.Matches("^https://fake-vault\\.vault\\.azure\\.net/keys/dp-kek/[0-9a-f]{32}$", wrapped.KekId);
        Assert.Equal(384, wrapped.WrappedKey.Length); // RSA 3072 ciphertext
        Assert.DoesNotContain(Convert.ToHexString(dek), Convert.ToHexString(wrapped.WrappedKey), StringComparison.Ordinal);
        Assert.Equal(dek, kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx));
        // The 64-byte payload Key Vault saw: dek ‖ SHA-256("dp-kek-v1|" + Scope + "|" + KeyId).
        var payload = vault.Decrypt(wrapped.KekId, wrapped.WrappedKey);
        Assert.Equal(64, payload.Length);
        Assert.Equal(dek, payload[..32]);
        Assert.Equal(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"dp-kek-v1|{Ctx.Scope}|{Ctx.KeyId}")), payload[32..]);
        Assert.Throws<ArgumentException>(() => kek.Wrap(new byte[16], Ctx));
    }

    [Fact]
    public void Unwrap_with_wrong_scope_or_keyid_throws_CryptographicException()
    {
        using var vault = new FakeKeyVault();
        var kek = Provider(vault);
        var wrapped = kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx);

        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx with { Scope = "tenant:" + Guid.NewGuid().ToString("N") }));
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx with { KeyId = "dek-other" }));
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, new DataKeyContext("dataprotection", Ctx.KeyId)));
    }

    [Fact]
    public void Tampered_wrapped_key_throws()
    {
        using var vault = new FakeKeyVault();
        var kek = Provider(vault);
        var wrapped = kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx);

        var flipped = (byte[])wrapped.WrappedKey.Clone();
        flipped[100] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, flipped, Ctx));
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey[..200], Ctx));
        // Validly wrapped by the same KEK, but not a 64-byte payload: refused after unwrap.
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, vault.Encrypt(wrapped.KekId, new byte[32]), Ctx));
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, vault.Encrypt(wrapped.KekId, new byte[65]), Ctx));
    }

    [Fact]
    public void Rotation_new_wraps_use_new_version_old_ones_still_unwrap()
    {
        using var vault = new FakeKeyVault();
        var clock = new ShiftableTimeProvider();
        var kek = Provider(vault, clock);
        var dek1 = RandomNumberGenerator.GetBytes(32);
        var first = kek.Wrap(dek1, Ctx);
        var v1 = vault.CurrentKid;

        var v2 = vault.Rotate();
        // Within the refresh interval the provider keeps wrapping under v1 (still a valid version), with no extra Key Vault call.
        Assert.Equal(v1, kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId);
        Assert.Equal(1, vault.ResolveCalls);

        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        var dek2 = RandomNumberGenerator.GetBytes(32);
        var second = kek.Wrap(dek2, Ctx);

        Assert.Equal(v1, first.KekId);
        Assert.Equal(v2, second.KekId);
        Assert.Equal(2, vault.ResolveCalls);
        Assert.Equal(dek1, kek.Unwrap(first.KekId, first.WrappedKey, Ctx));
        Assert.Equal(dek2, kek.Unwrap(second.KekId, second.WrappedKey, Ctx));
        // A new provider (another process) unwraps both too.
        Assert.Equal(dek1, Provider(vault).Unwrap(first.KekId, first.WrappedKey, Ctx));
    }

    [Fact]
    public void Pinned_key_version_never_resolves_the_current_version()
    {
        using var vault = new FakeKeyVault();
        var v1 = vault.CurrentKid;
        vault.Rotate();
        var kek = Provider(vault, keyId: v1);

        Assert.Equal(v1, kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId);
        Assert.Equal(0, vault.ResolveCalls);
    }

    [Fact]
    public async Task KekId_matches_the_version_actually_used_during_rotation()
    {
        // Deterministic: rotation (and refresh) lands while a Wrap is inside Key Vault. The kid returned is still the version
        // that wrapped, never the version that became current meanwhile.
        using var vault = new FakeKeyVault();
        var clock = new ShiftableTimeProvider();
        var kek = Provider(vault, clock);
        var v1 = vault.CurrentKid;
        string? v2 = null;
        vault.BeforeWrap = _ =>
        {
            vault.BeforeWrap = null;
            v2 = vault.Rotate();
            clock.Advance(TimeSpan.FromHours(2));
            Assert.Equal(v2, kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId); // a concurrent Wrap sees the new version
        };

        var dek = RandomNumberGenerator.GetBytes(32);
        var raced = kek.Wrap(dek, Ctx);

        Assert.Equal(v1, raced.KekId);
        Assert.Equal(v1, vault.WrappedBy(raced.WrappedKey));
        Assert.Equal(dek, kek.Unwrap(raced.KekId, raced.WrappedKey, Ctx));
        Assert.NotNull(v2);

        // Stress: eight threads wrapping while every tenth wrap rotates the key and jumps the clock past the refresh interval.
        var wraps = 0;
        vault.BeforeWrap = _ =>
        {
            if (Interlocked.Increment(ref wraps) % 10 == 0)
            {
                vault.Rotate();
                clock.Advance(TimeSpan.FromHours(2));
            }
        };
        var results = new ConcurrentBag<WrappedDataKey>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
                results.Add(kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx));
        })));

        Assert.Equal(200, results.Count);
        Assert.True(results.Select(r => r.KekId).Distinct().Count() > 1, "rotation should have happened during the run");
        foreach (var r in results)
            Assert.Equal(vault.WrappedBy(r.WrappedKey), r.KekId);
    }

    [Theory]
    [InlineData("https://evil-vault.vault.azure.net/keys/dp-kek/{v}")]
    [InlineData("https://fake-vault.vault.azure.net.evil.example/keys/dp-kek/{v}")]
    [InlineData("https://fake-vault.vault.azure.net/keys/other-key/{v}")]
    [InlineData("https://fake-vault.vault.azure.net/secrets/dp-kek/{v}")]
    [InlineData("http://fake-vault.vault.azure.net/keys/dp-kek/{v}")]
    [InlineData("https://fake-vault.vault.azure.net:8443/keys/dp-kek/{v}")]
    [InlineData("https://user@fake-vault.vault.azure.net/keys/dp-kek/{v}")]
    [InlineData("https://fake-vault.vault.azure.net/keys/dp-kek/{v}?api-version=1")]
    [InlineData("https://fake-vault.vault.azure.net/keys/dp-kek/{v}/extra")]
    [InlineData("https://fake-vault.vault.azure.net/keys/dp-kek")]
    [InlineData("https://fake-vault.vault.azure.net/keys/dp-kek/")]
    [InlineData("local-0123456789abcdef")]
    [InlineData("")]
    public void Kid_from_another_vault_or_key_is_refused(string template)
    {
        using var vault = new FakeKeyVault();
        var kek = Provider(vault);
        var wrapped = kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx);
        var version = wrapped.KekId[(wrapped.KekId.LastIndexOf('/') + 1)..];

        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(template.Replace("{v}", version), wrapped.WrappedKey, Ctx));
        Assert.Equal(0, vault.UnwrapCalls); // never sent anywhere
    }

    [Fact]
    public void Same_key_with_different_host_case_is_accepted()
    {
        using var vault = new FakeKeyVault();
        var kek = Provider(vault);
        var dek = RandomNumberGenerator.GetBytes(32);
        var wrapped = kek.Wrap(dek, Ctx);

        Assert.Equal(dek, kek.Unwrap(wrapped.KekId.Replace("fake-vault", "FAKE-Vault"), wrapped.WrappedKey, Ctx));
    }

    [Fact]
    public void Unknown_version_404_is_CryptographicException()
    {
        using var vault = new FakeKeyVault();
        var kek = Provider(vault);
        var wrapped = kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx);

        var unknown = $"{KeyUri}/{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";
        var e = Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(unknown, wrapped.WrappedKey, Ctx));
        Assert.Equal(1, vault.UnwrapCalls);
        Assert.IsType<RequestFailedException>(e.InnerException);
    }

    public static TheoryData<string> TransientFailures => ["429", "500", "503", "network", "socket", "auth", "timeout", "403", "retries-exhausted"];

    private static Exception Failure(string kind) => kind switch
    {
        "429" => new RequestFailedException(429, "Too Many Requests", "Throttled", null),
        "500" => new RequestFailedException(500, "Internal Server Error"),
        "503" => new RequestFailedException(503, "Service Unavailable"),
        // Azure.Core reports transport failures as RequestFailedException with status 0.
        "network" => new RequestFailedException("No such host is known.", new HttpRequestException("No such host is known.")),
        "socket" => new HttpRequestException("Connection refused"),
        "auth" => new CredentialUnavailableException("No managed identity endpoint found."),
        "timeout" => new TaskCanceledException("The operation was canceled.", new TimeoutException()),
        // Missing role assignment or a disabled key version: an operator must fix it; the ciphertext is not at fault.
        "403" => new RequestFailedException(403, "Forbidden", "Forbidden", null),
        // Azure.Core's retry policy, once every attempt failed.
        "retries-exhausted" => new AggregateException("Retry failed after 3 tries.", new TaskCanceledException("timeout"), new TaskCanceledException("timeout")),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(TransientFailures))]
    public void Transient_failure_is_not_CryptographicException(string kind)
    {
        using var vault = new FakeKeyVault();
        var kek = Provider(vault);
        var dek = RandomNumberGenerator.GetBytes(32);
        var wrapped = kek.Wrap(dek, Ctx);

        vault.Failure = () => Failure(kind);
        var wrap = Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Wrap(dek, Ctx));
        var resolve = Assert.Throws<KeyEncryptionUnavailableException>(() => Provider(vault).Wrap(dek, Ctx));
        var unwrap = Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx));
        foreach (var e in new Exception[] { unwrap, wrap, resolve })
        {
            Assert.IsNotAssignableFrom<CryptographicException>(e);
            Assert.NotNull(e.InnerException);
            Assert.DoesNotContain("fake-vault", e.Message, StringComparison.Ordinal);
        }

        vault.Failure = null;
        Assert.Equal(dek, kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx));
    }

    [Fact]
    public void Refresh_failure_keeps_wrapping_under_the_last_known_version()
    {
        using var vault = new FakeKeyVault();
        var clock = new ShiftableTimeProvider();
        var kek = Provider(vault, clock);
        var v1 = kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId;

        vault.Rotate();
        clock.Advance(TimeSpan.FromHours(2));
        vault.ResolveFailure = () => new RequestFailedException(503, "Service Unavailable");
        Assert.Equal(v1, kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId);
        // Not retried on every call while Key Vault is struggling: one attempt per minute.
        kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx);
        Assert.Equal(2, vault.ResolveCalls);

        vault.ResolveFailure = null;
        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(vault.CurrentKid, kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId);
    }

    [Fact]
    public void Resolved_version_from_another_key_is_refused()
    {
        using var vault = new FakeKeyVault { ResolveOverride = $"https://evil-vault.vault.azure.net/keys/{KeyName}/0123456789abcdef0123456789abcdef" };
        Assert.Throws<KeyEncryptionUnavailableException>(() => Provider(vault).Wrap(RandomNumberGenerator.GetBytes(32), Ctx));
    }

    // ---- configuration: Security:Kek:Provider and Security:AllowLocalKek ----

    private static readonly Dictionary<string, string?> ValidApi = new()
    {
        ["Redis:ConnectionString"] = "redis.internal:6380,password=s3cret-redis,ssl=true",
        ["Redis:Environment"] = "prod",
        ["Account:PasswordResetUrl"] = "https://app.dealer.example/account/reset-password",
        ["Account:InviteUrl"] = "https://app.dealer.example/account/accept-invite",
        ["Crm:Webhooks:SigningKey"] = "s3cret-webhook-signing-key-0123456789abcdef",
        ["Crm:Unsubscribe:SigningKey"] = "s3cret-unsubscribe-signing-key-0123456789abcdef",
        ["Crm:Unsubscribe:PublicBaseUrl"] = "https://app.dealer.example",
    };

    private static IConfiguration Config(Dictionary<string, string?> values, params (string Key, string? Value)[] extra)
    {
        var copy = new Dictionary<string, string?>(values);
        foreach (var (key, value) in extra) copy[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(copy).Build();
    }

    [Theory]
    [InlineData("Production", null, null, "Security:Kek:Provider")]
    [InlineData("Staging", null, "true", "Security:Kek:Provider")] // AllowLocalKek does not choose the provider
    [InlineData("Production", "Local", null, "Security:AllowLocalKek")]
    [InlineData("Production", "Local", "yes", "Security:AllowLocalKek")]
    [InlineData("Production", "HashiCorp", null, "Security:Kek:Provider")]
    [InlineData("Production", "AzureKeyVault", null, "Security:Kek:AzureKeyVault:KeyId")]
    public void Production_without_AzureKeyVault_provider_fails_startup(string environment, string? provider, string? allowLocal, string named)
    {
        var config = Config(ValidApi, ("Security:Kek:Provider", provider), ("Security:AllowLocalKek", allowLocal));

        var e = Assert.Throws<InvalidOperationException>(() => StartupValidation.Validate(config, new Env(environment)));

        Assert.Contains($"'{named}'", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", e.Message, StringComparison.Ordinal);
        if (provider is { Length: > 3 } and not "Local" and not "AzureKeyVault")
            Assert.DoesNotContain(provider, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://kv.vault.azure.net/keys/k")]
    [InlineData("https://kv.vault.azure.net/secrets/k")]
    [InlineData("https://kv.vault.azure.net/keys/")]
    [InlineData("https://kv.vault.azure.net/keys/k/v/x")]
    [InlineData("kv.vault.azure.net/keys/k")]
    public void Malformed_key_vault_key_id_fails_startup_without_echoing_it(string keyId)
    {
        var config = Config(ValidApi, ("Security:Kek:Provider", "AzureKeyVault"), ("Security:Kek:AzureKeyVault:KeyId", keyId));

        var e = Assert.Throws<InvalidOperationException>(() => StartupValidation.Validate(config, new Env("Production")));

        Assert.Contains("'Security:Kek:AzureKeyVault:KeyId'", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("kv.vault", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Security:Kek:AzureKeyVault:ManagedIdentityClientId", "not-a-guid")]
    [InlineData("Security:Kek:AzureKeyVault:RefreshInterval", "soon")]
    [InlineData("Security:Kek:AzureKeyVault:RefreshInterval", "00:00:05")]
    [InlineData("Security:Kek:AzureKeyVault:RefreshInterval", "2.00:00:00")]
    [InlineData("Security:Kek:AzureKeyVault:NetworkTimeout", "00:00:00.500")]
    [InlineData("Security:Kek:AzureKeyVault:NetworkTimeout", "00:01:00")]
    [InlineData("Security:Kek:AzureKeyVault:NetworkTimeout", "fast")]
    [InlineData("Security:Kek:AzureKeyVault:MaxRetries", "6")]
    [InlineData("Security:Kek:AzureKeyVault:MaxRetries", "-1")]
    [InlineData("Security:Kek:AzureKeyVault:MaxRetries", "two")]
    public void Invalid_optional_key_vault_settings_fail_startup(string key, string value)
    {
        var config = Config(ValidApi, ("Security:Kek:Provider", "AzureKeyVault"), ("Security:Kek:AzureKeyVault:KeyId", KeyUri), (key, value));

        var e = Assert.Throws<InvalidOperationException>(() => StartupValidation.Validate(config, new Env("Production")));

        Assert.Contains($"'{key}'", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production", "AzureKeyVault", null)]
    [InlineData("Production", "azurekeyvault", "false")] // AllowLocalKek is irrelevant once Key Vault is chosen
    [InlineData("Staging", "Local", "true")]
    [InlineData("Development", "AzureKeyVault", null)]
    public void Accepted_provider_settings(string environment, string provider, string? allowLocal)
    {
        var config = Config(ValidApi, ("Security:Kek:Provider", provider), ("Security:AllowLocalKek", allowLocal),
            ("Security:Kek:AzureKeyVault:KeyId", KeyUri), ("Security:Kek:AzureKeyVault:RefreshInterval", "00:30:00"));

        StartupValidation.Validate(config, new Env(environment));
        var settings = KeyEncryptionSetup.Read(config, new Env(environment));

        Assert.Equal(provider.Equals("Local", StringComparison.OrdinalIgnoreCase) ? KeyEncryptionSetup.LocalProvider : KeyEncryptionSetup.AzureKeyVaultProvider, settings.Provider);
        if (settings.AzureKeyVault is { } kv)
        {
            Assert.Equal(TimeSpan.FromMinutes(30), kv.RefreshInterval);
            Assert.Equal(KeyName, kv.KeyId.Name);
            Assert.Null(kv.KeyId.Version);
        }
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    public void Development_defaults_to_local_provider(string environment)
    {
        var config = Config(new() { ["Encryption:LocalKek"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });

        Assert.Equal(KeyEncryptionSetup.LocalProvider, KeyEncryptionSetup.Read(config, new Env(environment)).Provider);
        Assert.Null(KeyEncryptionSetup.Read(config, new Env(environment)).AzureKeyVault);

        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new Env(environment));
        services.AddKeyEncryption(config);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<LocalKeyEncryptionKeyProvider>(provider.GetRequiredService<IKeyEncryptionKeyProvider>());
    }

    [Fact]
    public void Key_vault_provider_is_registered_when_configured()
    {
        using var vault = new FakeKeyVault();
        var config = Config([], ("Security:Kek:Provider", "AzureKeyVault"), ("Security:Kek:AzureKeyVault:KeyId", KeyUri));
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new Env("Production"));
        services.AddKeyEncryption(config);
        services.AddSingleton<IKeyVaultKeyClient>(vault);
        using var provider = services.BuildServiceProvider();

        var kek = Assert.IsType<AzureKeyVaultKeyEncryptionKeyProvider>(provider.GetRequiredService<IKeyEncryptionKeyProvider>());
        Assert.Equal(vault.CurrentKid, kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId);

        // Without the test double, the real client is built (no network until first use) from the configured vault.
        var real = new ServiceCollection();
        real.AddSingleton<IHostEnvironment>(new Env("Production"));
        real.AddKeyEncryption(config);
        using var realProvider = real.BuildServiceProvider();
        Assert.IsType<AzureKeyVaultKeyClient>(realProvider.GetRequiredService<IKeyVaultKeyClient>());
        Assert.IsType<AzureKeyVaultKeyEncryptionKeyProvider>(realProvider.GetRequiredService<IKeyEncryptionKeyProvider>());
    }

    [Fact]
    public async Task Production_api_host_without_kek_provider_fails_to_start()
    {
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("Account:PasswordResetUrl", "https://app.dealer.example/account/reset-password");
            b.UseSetting("Account:InviteUrl", "https://app.dealer.example/account/accept-invite");
            b.UseSetting("Crm:Unsubscribe:PublicBaseUrl", "https://api.dealer.example");
        });

        var e = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("'Security:Kek:Provider'", e.ToString(), StringComparison.Ordinal);
    }

    // ---- migrator: --create-operator checks the KEK before migrating (M8) ----

    private static Func<string, string?> Variables(params (string Key, string? Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        return k => map.GetValueOrDefault(k);
    }

    [Fact]
    public void Migrator_key_check_covers_the_key_vault_provider()
    {
        using var vault = new FakeKeyVault();
        var production = Variables(("Security__Kek__Provider", "AzureKeyVault"), ("Security__Kek__AzureKeyVault__KeyId", KeyUri));

        Assert.Null(OperatorAccounts.KeyProblem(production, vault));
        Assert.True(vault.WrapCalls >= 1 && vault.UnwrapCalls >= 1, "the check proves wrap and unwrap work");

        vault.Failure = () => new RequestFailedException(403, "Forbidden", "Forbidden", null);
        var refused = OperatorAccounts.KeyProblem(production, vault);
        Assert.NotNull(refused);
        Assert.Contains("Key Vault", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-vault", refused, StringComparison.Ordinal);

        var missing = OperatorAccounts.KeyProblem(Variables(("Security__Kek__Provider", "AzureKeyVault")), vault);
        Assert.NotNull(missing);
        Assert.Contains("Security__Kek__AzureKeyVault__KeyId", missing, StringComparison.Ordinal);

        var none = OperatorAccounts.KeyProblem(Variables(("Encryption__LocalKek", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))), vault);
        Assert.NotNull(none);
        Assert.Contains("Security__Kek__Provider", none, StringComparison.Ordinal);
    }

    // ---- what callers do with each failure ----

    private static ServiceProvider DataProtectionHost(FakeKeyVault vault, IXmlRepository repository)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IKeyEncryptionKeyProvider>(Provider(vault));
        services.AddDataProtection().SetApplicationName(IdentitySetup.ApplicationName);
        services.AddOptions<KeyManagementOptions>().Configure<IKeyEncryptionKeyProvider>((o, kek) =>
        {
            o.XmlRepository = repository;
            o.XmlEncryptor = new KekXmlEncryptor(kek);
        });
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Key_vault_outage_does_not_make_data_protection_discard_keys()
    {
        using var vault = new FakeKeyVault();
        var repository = new InMemoryXmlRepository();
        string payload;
        using (var first = DataProtectionHost(vault, repository))
            payload = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("p").Protect("hello");
        var stored = repository.GetAllElements().Select(e => e.ToString()).ToList();
        Assert.Single(stored);
        Assert.Contains(vault.CurrentKid, stored[0], StringComparison.Ordinal);

        // A process that starts during a full outage cannot use the ring, and fails with the outage, not "not authentic"...
        vault.Failure = () => new RequestFailedException(503, "Service Unavailable");
        using var during = DataProtectionHost(vault, repository);
        var protector = during.GetRequiredService<IDataProtectionProvider>().CreateProtector("p");
        var e = Assert.ThrowsAny<Exception>(() => protector.Unprotect(payload));
        Assert.Contains(Chain(e), x => x is KeyEncryptionUnavailableException);
        // ...and nothing in the repository was replaced, removed or added.
        Assert.Equal(stored, repository.GetAllElements().Select(x => x.ToString()).ToList());

        // When Key Vault is back, the same process recovers without a restart.
        vault.Failure = null;
        Assert.Equal("hello", protector.Unprotect(payload));
        Assert.Equal(stored, repository.GetAllElements().Select(x => x.ToString()).ToList());
    }

    [Fact]
    public void Partial_key_vault_outage_does_not_replace_the_data_protection_key_ring()
    {
        // Unwrap fails while wrap still works (throttled unwraps, or the SDK wrapping locally with a cached public key). Data
        // Protection would find no usable key, write a new one and cache that degraded ring; the provider holds wraps back right
        // after an unavailable unwrap, so the ring load fails instead and is retried once Key Vault answers again.
        using var vault = new FakeKeyVault();
        var repository = new InMemoryXmlRepository();
        string payload;
        using (var first = DataProtectionHost(vault, repository))
            payload = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("p").Protect("hello");
        var stored = repository.GetAllElements().Select(e => e.ToString()).ToList();

        vault.UnwrapFailure = () => new RequestFailedException(429, "Too Many Requests", "Throttled", null);
        using var during = DataProtectionHost(vault, repository);
        var protector = during.GetRequiredService<IDataProtectionProvider>().CreateProtector("p");
        var e = Assert.ThrowsAny<Exception>(() => protector.Unprotect(payload));
        Assert.Contains(Chain(e), x => x is KeyEncryptionUnavailableException);
        Assert.Equal(stored, repository.GetAllElements().Select(x => x.ToString()).ToList());

        vault.UnwrapFailure = null;
        Assert.Equal("hello", protector.Unprotect(payload));
        Assert.Equal(stored, repository.GetAllElements().Select(x => x.ToString()).ToList());
    }

    private static readonly DataKeyContext DpCtx = new(DataKeyContext.DataProtectionScope, Guid.NewGuid().ToString("N"));

    [Fact]
    public void Data_protection_wraps_are_held_for_30_seconds_after_an_unavailable_unwrap()
    {
        Assert.Equal("dataprotection", DataKeyContext.DataProtectionScope);
        Assert.Equal(DataKeyContext.DataProtectionScope, KekXmlEncryptor.Scope);
        using var vault = new FakeKeyVault();
        var clock = new ShiftableTimeProvider();
        var kek = Provider(vault, clock);
        var dek = RandomNumberGenerator.GetBytes(32);
        var wrapped = kek.Wrap(dek, Ctx);

        vault.UnwrapFailure = () => new RequestFailedException(429, "Too Many Requests", "Throttled", null);
        Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx));
        vault.UnwrapFailure = null;

        // Only Data Protection wraps are held: tenant data keys are created only when none is active, never because of a failed unwrap.
        Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Wrap(dek, DpCtx));
        kek.Wrap(dek, Ctx);

        // Not cleared early: a successful unwrap (e.g. Data Protection's fallback key in the same ring load) or a "not authentic" one.
        Assert.Equal(dek, kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx));
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx with { KeyId = "x" }));
        Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Wrap(dek, DpCtx));

        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Wrap(dek, DpCtx));
        clock.Advance(TimeSpan.FromSeconds(2));
        kek.Wrap(dek, DpCtx); // expires on its own
    }

    [Fact]
    public void Two_key_ring_with_only_the_newest_key_unavailable_generates_no_new_key()
    {
        // Finding 1: the preferred default key (newest) fails to unwrap as unavailable while the older one unwraps fine in the same
        // ring load. Data Protection falls back to the old key and asks for a new one; that wrap must be refused.
        using var vault = new FakeKeyVault();
        var repository = new InMemoryXmlRepository();
        string payload;
        Guid newest;
        using (var first = DataProtectionHost(vault, repository))
        {
            var keys = first.GetRequiredService<IKeyManager>();
            var now = DateTimeOffset.UtcNow;
            keys.CreateNewKey(now.AddDays(-2), now.AddDays(90));
            newest = keys.CreateNewKey(now.AddDays(-1), now.AddDays(90)).KeyId;
            payload = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("p").Protect("hello");
        }

        var stored = repository.GetAllElements().Select(e => e.ToString()).ToList();
        Assert.Equal(2, stored.Count);
        var newestWrapped = Convert.FromBase64String(repository.GetAllElements()
            .Single(e => (string?)e.Attribute("id") == newest.ToString()).Descendants("wrappedKey").Single().Value);

        vault.UnwrapFailureWhen = w => w.AsSpan().SequenceEqual(newestWrapped)
            ? new RequestFailedException(429, "Too Many Requests", "Throttled", null) : null;
        using var during = DataProtectionHost(vault, repository);
        var protector = during.GetRequiredService<IDataProtectionProvider>().CreateProtector("p");
        try { protector.Unprotect(payload); } catch (Exception) { /* the outage may surface; what matters is the repository */ }
        try { during.GetRequiredService<IDataProtectionProvider>().CreateProtector("q").Protect("x"); } catch (Exception) { }
        Assert.Equal(stored, repository.GetAllElements().Select(x => x.ToString()).ToList()); // nothing generated or persisted

        vault.UnwrapFailureWhen = null;
        Assert.Equal("hello", protector.Unprotect(payload));
        Assert.Equal(stored, repository.GetAllElements().Select(x => x.ToString()).ToList());
    }

    [Fact]
    public async Task Concurrent_first_resolve_callers_fail_fast_on_a_cached_failure()
    {
        // Finding 2: with no version resolved yet, callers must not queue up one full Key Vault attempt each.
        using var vault = new FakeKeyVault { ResolveDelay = TimeSpan.FromMilliseconds(400) };
        vault.ResolveFailure = () => new RequestFailedException(503, "Service Unavailable");
        var kek = Provider(vault);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            Record.Exception(() => kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx)))));

        Assert.All(results, e => Assert.IsType<KeyEncryptionUnavailableException>(e));
        Assert.Equal(1, vault.ResolveCalls);
        Assert.True(started.Elapsed < TimeSpan.FromMilliseconds(1600), $"took {started.Elapsed}");

        // The failure is remembered for a few seconds only, then Key Vault is asked again.
        vault.ResolveFailure = null;
        vault.ResolveDelay = TimeSpan.Zero;
        Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx));
        Assert.Equal(1, vault.ResolveCalls);
    }

    [Fact]
    public void Cached_first_resolve_failure_expires()
    {
        using var vault = new FakeKeyVault { ResolveFailure = () => new RequestFailedException(503, "Service Unavailable") };
        var clock = new ShiftableTimeProvider();
        var kek = Provider(vault, clock);
        Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx));
        vault.ResolveFailure = null;
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Throws<KeyEncryptionUnavailableException>(() => kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(vault.CurrentKid, kek.Wrap(RandomNumberGenerator.GetBytes(32), Ctx).KekId);
        Assert.Equal(2, vault.ResolveCalls);
    }

    private sealed class StubHandler(Func<CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return respond(cancellationToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private sealed class StubCredential : Azure.Core.TokenCredential
    {
        public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("stub", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private static AzureKeyVaultKekOptions Options(TimeSpan networkTimeout, int maxRetries) =>
        new(KeyVaultKeyIdentifier.Parse(KeyUri), null, TimeSpan.FromHours(1)) { NetworkTimeout = networkTimeout, MaxRetries = maxRetries };

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Azure_client_honours_the_configured_retry_budget(int maxRetries)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        var options = Options(TimeSpan.FromSeconds(3), maxRetries);
        var client = new AzureKeyVaultKeyClient(options, new StubCredential(), new Azure.Core.Pipeline.HttpClientTransport(handler));

        var e = Assert.Throws<KeyEncryptionUnavailableException>(() => new AzureKeyVaultKeyEncryptionKeyProvider(options, client).Wrap(RandomNumberGenerator.GetBytes(32), Ctx));

        Assert.Equal(1 + maxRetries, handler.Requests);
        Assert.Contains("HTTP 503", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Azure_client_honours_the_network_timeout()
    {
        var handler = new StubHandler(ct =>
        {
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        });
        var options = Options(TimeSpan.FromSeconds(1), 1);
        var client = new AzureKeyVaultKeyClient(options, new StubCredential(), new Azure.Core.Pipeline.HttpClientTransport(handler));
        var started = System.Diagnostics.Stopwatch.StartNew();

        Assert.Throws<KeyEncryptionUnavailableException>(() => new AzureKeyVaultKeyEncryptionKeyProvider(options, client).Wrap(RandomNumberGenerator.GetBytes(32), Ctx));

        Assert.Equal(2, handler.Requests);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(6), $"took {started.Elapsed}");
    }

    [Fact]
    public void Default_latency_budget_is_bounded()
    {
        var settings = KeyEncryptionSetup.Read(Config([], ("Security:Kek:Provider", "AzureKeyVault"), ("Security:Kek:AzureKeyVault:KeyId", KeyUri)), new Env("Production"));
        Assert.Equal(TimeSpan.FromSeconds(3), settings.AzureKeyVault!.NetworkTimeout);
        Assert.Equal(2, settings.AzureKeyVault.MaxRetries);

        var tuned = KeyEncryptionSetup.Read(Config([], ("Security:Kek:Provider", "AzureKeyVault"), ("Security:Kek:AzureKeyVault:KeyId", KeyUri),
            ("Security:Kek:AzureKeyVault:NetworkTimeout", "00:00:05"), ("Security:Kek:AzureKeyVault:MaxRetries", "0")), new Env("Production"));
        Assert.Equal(TimeSpan.FromSeconds(5), tuned.AzureKeyVault!.NetworkTimeout);
        Assert.Equal(0, tuned.AzureKeyVault.MaxRetries);
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Test", false)]
    [InlineData("Development", true)]
    public void Developer_credentials_are_excluded_outside_development(string environment, bool developer)
    {
        var o = AzureKeyVaultKeyClient.CredentialOptions("00000000-0000-0000-0000-000000000001", KeyEncryptionSetup.AllowDeveloperCredentials(new Env(environment)),
            TimeSpan.FromSeconds(3), 2);

        Assert.True(o.ExcludeInteractiveBrowserCredential);
        Assert.Equal(!developer, o.ExcludeAzureCliCredential);
        Assert.Equal(!developer, o.ExcludeAzurePowerShellCredential);
        Assert.Equal(!developer, o.ExcludeAzureDeveloperCliCredential);
        Assert.Equal(!developer, o.ExcludeVisualStudioCredential);
        Assert.Equal(!developer, o.ExcludeVisualStudioCodeCredential);
        Assert.False(o.ExcludeManagedIdentityCredential);
        Assert.False(o.ExcludeWorkloadIdentityCredential);
        Assert.Equal("00000000-0000-0000-0000-000000000001", o.ManagedIdentityClientId);
        Assert.Equal(2, o.Retry.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(3), o.Retry.NetworkTimeout);
    }

    [Fact]
    public async Task Key_vault_outage_is_not_cached_by_the_data_key_store()
    {
        using var vault = new FakeKeyVault();
        var clock = new ShiftableTimeProvider();
        var kek = Provider(vault, clock);
        var t = (await TestData.SeedTenantAsync(platform.Sql, "Kv " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        var value = await new AesGcmFieldEncryptor(new DataKeyStore(id => TenantScope.Create(platform.Sql, id), kek, clock))
            .EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);

        using var store = new DataKeyStore(id => TenantScope.Create(platform.Sql, id), kek, clock); // cold cache: must unwrap
        var encryptor = new AesGcmFieldEncryptor(store);
        vault.Failure = () => new RequestFailedException(429, "Too Many Requests");
        var e = await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default));
        Assert.IsNotAssignableFrom<CryptographicException>(e);

        vault.Failure = null;
        clock.Advance(DataKeyStore.UnavailableWindow); // the store remembers an outage for this long (Task 5), never longer
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default));
    }

    [Fact]
    public async Task Data_protection_and_tenant_keys_work_through_key_vault_provider()
    {
        using var vault = new FakeKeyVault();
        var repository = new InMemoryXmlRepository(); // this host's own key ring: the shared database's ring is wrapped by the test's local KEK
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Security:Kek:Provider", "AzureKeyVault");
            b.UseSetting("Security:Kek:AzureKeyVault:KeyId", KeyUri);
            b.UseSetting("Encryption:LocalKek", null);
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IKeyVaultKeyClient>(vault);
                s.Configure<KeyManagementOptions>(o => o.XmlRepository = repository);
            });
        });
        using var client = factory.NewClientFor();
        Assert.IsType<AzureKeyVaultKeyEncryptionKeyProvider>(factory.Services.GetRequiredService<IKeyEncryptionKeyProvider>());

        // Data Protection: the ring's key is wrapped by the Key Vault KEK and protects/unprotects.
        var protector = factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("kv-e2e");
        Assert.Equal("hello", protector.Unprotect(protector.Protect("hello")));
        var element = Assert.Single(repository.GetAllElements());
        Assert.Equal(vault.CurrentKid, element.Descendants("kekId").Single().Value);

        // Tenant data keys: wrapped under the current version, rotated, and the old one still decrypts.
        var t = (await TestData.SeedTenantAsync(platform.Sql, "Kv " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        var fields = factory.Services.GetRequiredService<IFieldEncryptor>();
        var value = await fields.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        var v1 = vault.CurrentKid;
        Assert.Equal(v1, (await KeyRowsAsync(t)).Single().KekId);

        var v2 = vault.Rotate();
        api.Time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1)); // past the version refresh and the DEK cache
        await factory.Services.GetRequiredService<DataKeyStore>().RotateAsync(t, default);
        var rows = await KeyRowsAsync(t);
        Assert.Equal(new[] { v1, v2 }, rows.Select(r => r.KekId).ToArray());
        var unwrapsBefore = vault.UnwrapCalls;
        Assert.Equal("123-45-6789", await fields.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default));
        Assert.True(vault.UnwrapCalls > unwrapsBefore, "the retired data key was unwrapped by Key Vault under v1");
        var fresh = await fields.EncryptAsync(t, Purposes.CustomerSsn, Row, "987-65-4321", default);
        Assert.Equal(rows[1].KeyId, fresh.KeyId);
    }

    private async Task<List<TenantDataKey>> KeyRowsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(platform.Sql, tenantId);
        return await db.Set<TenantDataKey>().AsNoTracking().Where(k => k.TenantId == tenantId).OrderBy(k => k.ActivatedAt).ToListAsync();
    }

    private static IEnumerable<Exception> Chain(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            yield return x;
            if (x is AggregateException a)
                foreach (var inner in a.InnerExceptions.SelectMany(Chain))
                    yield return inner;
        }
    }

    // ---- live (opt-in) ----

    [KeyVaultLiveFact]
    public void Live_key_vault_round_trip()
    {
        var settings = KeyEncryptionSetup.Read(Config([], ("Security:Kek:Provider", "AzureKeyVault"),
            ("Security:Kek:AzureKeyVault:KeyId", Environment.GetEnvironmentVariable(KeyVaultLiveFactAttribute.Variable)),
            ("Security:Kek:AzureKeyVault:ManagedIdentityClientId", Environment.GetEnvironmentVariable("DEALERPLATFORM_TEST_KEYVAULT_MI_CLIENT_ID"))),
            new Env("Test"));
        var kv = settings.AzureKeyVault!;
        var kek = new AzureKeyVaultKeyEncryptionKeyProvider(kv,
            new AzureKeyVaultKeyClient(kv, AzureKeyVaultKeyClient.CreateCredential(kv, allowDeveloperCredentials: true)), TimeProvider.System);
        var dek = RandomNumberGenerator.GetBytes(32);

        var wrapped = kek.Wrap(dek, Ctx);

        Assert.Equal(dek, kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx));
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId, wrapped.WrappedKey, Ctx with { KeyId = "dek-other" }));
        var version = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(wrapped.KekId[..(wrapped.KekId.LastIndexOf('/') + 1)] + version, wrapped.WrappedKey, Ctx));
    }
}

/// <summary>Runs only when <c>DEALERPLATFORM_TEST_KEYVAULT_KEY_ID</c> names a real key the developer can use (e.g. after <c>az login</c>); skipped otherwise.</summary>
public sealed class KeyVaultLiveFactAttribute : FactAttribute
{
    public const string Variable = "DEALERPLATFORM_TEST_KEYVAULT_KEY_ID";

    public KeyVaultLiveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to a Key Vault key URI to run the live Key Vault test.";
    }
}

internal static class ApiFactoryExtensions
{
    public static HttpClient NewClientFor(this WebApplicationFactory<ApiEntryPoint> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
}

/// <summary>In-memory Data Protection key repository.</summary>
public sealed class InMemoryXmlRepository : IXmlRepository
{
    private readonly List<XElement> _elements = [];
    private readonly Lock _gate = new();

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock (_gate) return _elements.Select(e => new XElement(e)).ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        lock (_gate) _elements.Add(new XElement(element));
    }
}

/// <summary>
/// Key Vault in a box: one RSA 3072 key with several versions, RSA-OAEP-256 wrap/unwrap, and Key Vault's failure shapes
/// (404 for an unknown version, 400 when a ciphertext does not decrypt, injected transient failures).
/// </summary>
public sealed class FakeKeyVault : IKeyVaultKeyClient, IDisposable
{
    private const string Vault = "https://fake-vault.vault.azure.net";
    private const string KeyName = "dp-kek";
    // RSA 3072 key generation is slow: versions draw from a pool generated once per test run (distinct within the first six versions).
    private static readonly Lazy<RSA[]> Pool = new(() => Enumerable.Range(0, 6).AsParallel().Select(_ =>
    {
        var rsa = RSA.Create(3072);
        rsa.ExportParameters(false); // generate now
        return rsa;
    }).ToArray());
    private static int _next;
    private readonly ConcurrentDictionary<string, RSA> _versions = new();
    private readonly ConcurrentDictionary<string, string> _wrappedBy = new();
    private volatile string _current;
    private int _resolveCalls, _wrapCalls, _unwrapCalls;

    public FakeKeyVault() => _current = NewVersion();

    public string CurrentKid => $"{Vault}/keys/{KeyName}/{_current}";

    public int ResolveCalls => Volatile.Read(ref _resolveCalls);
    public int WrapCalls => Volatile.Read(ref _wrapCalls);
    public int UnwrapCalls => Volatile.Read(ref _unwrapCalls);

    /// <summary>Thrown by every operation while set.</summary>
    public Func<Exception>? Failure { get; set; }

    /// <summary>Thrown by unwraps of the matching wrapped keys only while set (null = no failure for that key).</summary>
    public Func<byte[], Exception?>? UnwrapFailureWhen { get; set; }

    /// <summary>How long each current-version lookup takes.</summary>
    public TimeSpan ResolveDelay { get; set; }

    /// <summary>Thrown by unwraps only while set.</summary>
    public Func<Exception>? UnwrapFailure { get; set; }

    /// <summary>Thrown by current-version lookups only while set.</summary>
    public Func<Exception>? ResolveFailure { get; set; }

    public string? ResolveOverride { get; set; }

    /// <summary>Runs inside WrapKey, after the version was chosen by the caller and before wrapping.</summary>
    public Action<Uri>? BeforeWrap { get; set; }

    public string Rotate()
    {
        _current = NewVersion();
        return CurrentKid;
    }

    public string WrappedBy(byte[] wrapped) => _wrappedBy[Convert.ToBase64String(wrapped)];

    public Uri GetCurrentKeyId(string keyName)
    {
        Interlocked.Increment(ref _resolveCalls);
        if (ResolveDelay > TimeSpan.Zero) Thread.Sleep(ResolveDelay);
        if ((ResolveFailure ?? Failure)?.Invoke() is { } failure) throw failure;
        if (keyName != KeyName) throw new RequestFailedException(404, "KeyNotFound");
        return new Uri(ResolveOverride ?? CurrentKid);
    }

    public byte[] WrapKey(Uri keyId, byte[] key)
    {
        Interlocked.Increment(ref _wrapCalls);
        if (Failure?.Invoke() is { } failure) throw failure;
        BeforeWrap?.Invoke(keyId);
        var wrapped = Encrypt(keyId.AbsoluteUri, key);
        _wrappedBy[Convert.ToBase64String(wrapped)] = keyId.AbsoluteUri;
        return wrapped;
    }

    public byte[] UnwrapKey(Uri keyId, byte[] encryptedKey)
    {
        Interlocked.Increment(ref _unwrapCalls);
        if ((UnwrapFailure ?? Failure)?.Invoke() is { } failure) throw failure;
        if (UnwrapFailureWhen?.Invoke(encryptedKey) is { } targeted) throw targeted;
        try { return Decrypt(keyId.AbsoluteUri, encryptedKey); }
        catch (CryptographicException) { throw new RequestFailedException(400, "Bad Request", "BadParameter", null); }
    }

    public byte[] Encrypt(string kid, byte[] data) => Key(kid).Encrypt(data, RSAEncryptionPadding.OaepSHA256);

    public byte[] Decrypt(string kid, byte[] data) => Key(kid).Decrypt(data, RSAEncryptionPadding.OaepSHA256);

    public void Dispose() => _versions.Clear(); // pooled keys live for the test run

    private RSA Key(string kid)
    {
        var uri = new Uri(kid);
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (!string.Equals(uri.Host, "fake-vault.vault.azure.net", StringComparison.OrdinalIgnoreCase) || segments is not ["keys", KeyName, var version]
            || !_versions.TryGetValue(version, out var rsa))
            throw new RequestFailedException(404, "Not Found", "KeyNotFound", null);
        return rsa;
    }

    private string NewVersion()
    {
        var version = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _versions[version] = Pool.Value[(Interlocked.Increment(ref _next) & int.MaxValue) % Pool.Value.Length];
        return version;
    }
}
