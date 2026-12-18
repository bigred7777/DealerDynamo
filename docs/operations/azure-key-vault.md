# Azure Key Vault: the key-encryption key (KEK)

DealerPlatform encrypts sensitive fields with per-tenant data keys (DEKs, `platform.TenantDataKey`, scope `tenant:{id:N}`), and
encrypts the ASP.NET Core Data Protection key ring (`identity.DataProtectionKey`, scope `dataprotection`). Each dealership also has a
fingerprint key for its people's addresses (`platform.TenantFingerprintKey`, scope `tenant-fingerprint:{id:N}`,
[people-data-encryption.md](people-data-encryption.md)). All of these keys are stored only in wrapped form. In production they are wrapped by an RSA key held in Azure Key Vault. The private key never
leaves Key Vault, and an unwrapped data key never leaves the process.

Code: `src/DealerPlatform.Security/Encryption/` (`AzureKeyVaultKeyEncryptionKeyProvider`, `IKeyVaultKeyClient`,
`KeyEncryptionSetup`).

> The repository is public. Never commit a vault name, key URI, tenant id, subscription id or client id. Set them in the
> deployment's environment (App Service / Container Apps settings, Key Vault references, pipeline variables).

## How it works

- **Key and algorithm.** An RSA 3072 key, used through `WrapKey`/`UnwrapKey` with **RSA-OAEP-256**.
- **Context binding.** RSA-OAEP has no associated data, so the context is bound inside the wrapped payload. The provider
  wraps 64 bytes: `dek(32) ‖ SHA-256(UTF-8("dp-kek-v1|" + Scope + "|" + KeyId))`. On unwrap it checks the length and compares
  the hash in constant time. A wrapped key copied to another tenant, scope or key id therefore fails as "not authentic".
- **KEK id.** Each wrapped key is stored with the **versioned** key identifier that wrapped it
  (`https://<vault>.vault.azure.net/keys/<name>/<version>`). That identifier goes in `platform.TenantDataKey.KekId`, and in the
  `<kekId>` element inside `identity.DataProtectionKey.Xml`. `Wrap` returns the identifier it actually used, so a rotation that
  lands during a wrap can never mislabel a key.
- **Unwrap.** Uses the stored version, so keys wrapped under older versions keep working after a rotation. A stored id whose
  vault host, port or key name differs from the configured key is refused before any network call. Someone who can write the
  column therefore cannot point unwraps at their own vault.
- **Current version.** Resolved on first use, then re-resolved every `RefreshInterval` (default 1 hour). If a refresh fails,
  the last known version stays in use (it is still valid) and the refresh is retried a minute later.

## Configuration (`Security:Kek`)

| Setting | Environment variable | Meaning |
|---|---|---|
| `Security:Kek:Provider` | `Security__Kek__Provider` | `AzureKeyVault` or `Local` (case-insensitive). |
| `Security:Kek:AzureKeyVault:KeyId` | `Security__Kek__AzureKeyVault__KeyId` | Key URI `https://<vault>.vault.azure.net/keys/<name>`. Unversioned means "use the current version". Add `/<version>` only to pin one version. |
| `Security:Kek:AzureKeyVault:ManagedIdentityClientId` | `Security__Kek__AzureKeyVault__ManagedIdentityClientId` | Optional client id (GUID) of a user-assigned managed identity. Leave it out to use the system-assigned identity. |
| `Security:Kek:AzureKeyVault:RefreshInterval` | `Security__Kek__AzureKeyVault__RefreshInterval` | Optional. How often the current version is re-resolved, from `00:01:00` to `1.00:00:00`. Default `01:00:00`. |
| `Security:Kek:AzureKeyVault:NetworkTimeout` | `Security__Kek__AzureKeyVault__NetworkTimeout` | Optional. Per-attempt timeout of a Key Vault or token request, from `00:00:01` to `00:00:30`. Default `00:00:03`. |
| `Security:Kek:AzureKeyVault:MaxRetries` | `Security__Kek__AzureKeyVault__MaxRetries` | Optional. Retries after the first attempt, `0` to `5`. Default `2`. |
| `Encryption:LocalKek` | `Encryption__LocalKek` | Local provider only: a base64 32-byte key (user secrets / environment, never committed). |
| `Security:AllowLocalKek` | `Security__AllowLocalKek` | Local provider only: `true` permits it outside Development/Test. |

### How `Provider` and `AllowLocalKek` interact

| Environment | `Provider` | `AllowLocalKek` | Result |
|---|---|---|---|
| Development, Test | unset | any | Local |
| Development, Test | `Local` | any | Local |
| any | `AzureKeyVault` | any (ignored) | Azure Key Vault (`KeyId` required) |
| anything else (Production, Staging, ...) | unset | any | **refused at startup**. `AllowLocalKek` never selects a provider by itself. |
| anything else | `Local` | `true` | Local (not for real deployments) |
| anything else | `Local` | unset / anything but `true` | **refused at startup** |
| any | another value | any | **refused at startup** |

These settings are checked at startup by the API (`StartupValidation`) and by the migrator's `--create-operator`. Neither check
contacts Key Vault, except as noted under "Migrator". Error messages name the setting and its environment variable, never a
value. The local provider also enforces its own allow-list (defence in depth).

### Authentication

The provider uses `DefaultAzureCredential`:
- The interactive browser credential is always excluded, so a server never waits on a sign-in prompt.
- Outside Development, the developer credentials are excluded too: Azure CLI, Azure PowerShell, Azure Developer CLI, Visual
  Studio and VS Code (ruling R23). Otherwise a managed-identity failure would fall through to credentials that spawn processes
  on a request thread. What remains is environment, workload identity and managed identity.
- `ManagedIdentityClientId` is applied when set. In Azure this means the app's managed identity.
- In Development, `az login` (or another developer credential) works. The live test opts in to developer credentials explicitly.
- Token requests use the same timeout and retry budget as Key Vault calls.
- No client secret is read from configuration.

### Local development

Nothing to configure for Key Vault. In Development and Test the provider defaults to `Local`. Set `Encryption__LocalKek` (user
secrets) to a random base64 32-byte key, for example `openssl rand -base64 32`. To exercise Key Vault locally, set
`Security__Kek__Provider=AzureKeyVault` and `Security__Kek__AzureKeyVault__KeyId`, and sign in with `az login`.

### Migrator

`DealerPlatform.Migrator --create-operator` reads the same settings from environment variables (`Security__Kek__Provider`,
`Security__Kek__AzureKeyVault__KeyId`, ...). It checks them **before migrating** (M8). For Key Vault the check is a live round
trip: it resolves the current version, then wraps and unwraps a throw-away key. A missing setting, an unreachable vault, a
missing role assignment or a missing key exits with code 3, and nothing is changed.

People data encryption ([people-data-encryption.md](people-data-encryption.md)) makes the key a go-live requirement of the migrator
itself, with the same settings and the same live check. It needs them while any dealership person is not converted yet, for the run that
applies rollout step (c) on a database with people (it checks every converted person against the plain columns first), for the run that
removes the plain name and address columns (rollout step (d), given `--remove-plain-people`, which verifies every person first), for
`--verify-people` and for `--seed-dev`. Without a usable key (missing or unusable settings, an unreachable vault) it exits with code 4 (2 for
`--seed-dev`) and changes nothing. A wrong key (another environment's: none of the existing dealership keys unwraps) is exit 4 only where
the backfill's pre-flight runs (people to convert, or step (c) to come); for `--verify-people` and at step (d) it is exit 5, with every
dealership listed under "Dealerships whose keys do not unwrap", nothing changed. An unknown argument beginning with `--` is refused with
exit 1 before anything else. After step
(c), a run without `--remove-plain-people` needs no key; once step (d) is applied, no ordinary migrator run does.

## Vault setup (required)

1. **Soft-delete and purge protection ON.** Purge protection is required: a purged KEK makes every tenant's encrypted data and
   the Data Protection key ring unrecoverable. Use a retention of 90 days.
2. **Permission model: Azure RBAC**, not access policies.
3. **Network:** a private endpoint is recommended, with public network access disabled. The app also needs to reach Microsoft
   Entra ID (or the managed identity endpoint) for tokens.
4. **Key:**
   - Key Vault Standard: `RSA`, 3072 bits. Premium or Managed HSM: `RSA-HSM`, 3072 bits.
   - Permitted operations: `wrapKey` and `unwrapKey` only.

   ```bash
   az keyvault key create --vault-name <vault> --name <key-name> --kty RSA-HSM --size 3072 --ops wrapKey unwrapKey
   ```

5. **Rotation policy:** for example, rotate yearly and notify 30 days before expiry. Each rotation creates a new version. Every
   instance starts wrapping under it within `RefreshInterval`. Existing wrapped keys keep using the version that wrapped them.

   ```bash
   az keyvault key rotation-policy update --vault-name <vault> --name <key-name> --value @rotation-policy.json
   ```

## Roles

| Who | Role | Scope |
|---|---|---|
| App identity (API, migrator) | **Key Vault Crypto User** | the key (`.../vaults/<vault>/keys/<key-name>`), not the vault |
| Operators who rotate or manage the key | **Key Vault Crypto Officer** | the key or the vault |

```bash
az role assignment create --assignee <app-identity-object-id> --role "Key Vault Crypto User" \
  --scope "<vault-resource-id>/keys/<key-name>"
```

## Never disable or delete an old version while ciphertext references it

A disabled version cannot unwrap; Key Vault answers 403, and the app reports it as "KEK unavailable". A deleted version cannot
unwrap at all. Before disabling a version, confirm that nothing references it.

Find the referenced versions. The dealerships' key rows (data keys and the people fingerprint keys of
[people-data-encryption.md](people-data-encryption.md)) are under row-level security, which hides every row from a session without a
dealership in `SESSION_CONTEXT`, whatever the login. So the query visits each dealership, with the dealership list read as a temporary
member of `dp_platform` inside a transaction that is rolled back. Read only; run it as the database owner with `sqlcmd -I`.

```sql
SET NOCOUNT ON;
DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
BEGIN TRANSACTION;
CREATE USER [dp_runbook_tenant_list] WITHOUT LOGIN;
ALTER ROLE dp_platform ADD MEMBER [dp_runbook_tenant_list];
EXECUTE AS USER = N'dp_runbook_tenant_list';
INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
REVERT;
ROLLBACK TRANSACTION;  -- the table variable keeps its rows; the temporary user is gone

-- Tenant data keys (active and retired: both still decrypt data) and fingerprint keys.
DECLARE @Versions TABLE (Kind nvarchar(20) NOT NULL, KekId nvarchar(400) NOT NULL, Keys int NOT NULL);
DECLARE @T uniqueidentifier;
DECLARE dealerships CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM @Tenants;
OPEN dealerships;
FETCH NEXT FROM dealerships INTO @T;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @T;
    INSERT @Versions SELECT N'data key', KekId, COUNT(*) FROM platform.TenantDataKey WHERE TenantId = @T GROUP BY KekId;
    INSERT @Versions SELECT N'fingerprint key', KekId, COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @T GROUP BY KekId;
    FETCH NEXT FROM dealerships INTO @T;
END;
CLOSE dealerships;
DEALLOCATE dealerships;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
SELECT Kind, KekId, SUM(Keys) AS Keys FROM @Versions GROUP BY Kind, KekId ORDER BY Kind, KekId;

-- Data Protection key ring (every stored key, including expired ones, may still be needed to read old payloads).
SELECT k.KekId, COUNT(*) AS Keys
FROM [identity].DataProtectionKey d
CROSS APPLY (SELECT CAST(d.Xml AS xml).value('(//kekId)[1]', 'nvarchar(400)') AS KekId) k
GROUP BY k.KekId;
```

Key rows of a dealership that never existed (left by a failed "create dealer") are not listed by this query: `--verify-people` counts
them. They are wrapped under a version too; treat a count above 0 as "some version may still be referenced".

Retiring a version therefore needs a re-wrap first: unwrap with the old version and wrap with the current one. No re-wrap tool
exists yet, and **none is needed now: there is no production data yet**. Every key will be wrapped by Key Vault from the first
deployment. Build the tool before the first version ever has to be retired.

## Failure behaviour

| Key Vault answer | What the provider throws | What callers do |
|---|---|---|
| Unwrap: 404 (unknown key or version), 400 (ciphertext does not decrypt), wrong payload length, context hash mismatch, a kid for another vault or key | `CryptographicException` ("not authentic / unknown KEK"; permanent) | `DataKeyStore`: propagates, caches nothing. The field decrypt fails as a bad ciphertext would. Data Protection: that key is unusable for this key-ring load. |
| Network failure, timeout, 429, 5xx, 401/403 (missing role, disabled version), credential failure, for wrap, unwrap or version lookup | `KeyEncryptionUnavailableException` (transient or operator action needed; **not** a `CryptographicException`) | `DataKeyStore`: propagates, caches nothing, and the next call asks Key Vault again. Data Protection: see below. |

Data Protection never deletes stored keys because of a failure.

- If it cannot build a key ring, nothing is cached. The request fails with an exception whose inner exception is
  `KeyEncryptionUnavailableException`. The next request retries, and the process recovers by itself when Key Vault is back.
- During a partial outage, some unwraps fail while wraps would succeed. This can happen with throttled unwraps, or when the
  Azure SDK wraps locally with a cached public key. Left alone, Data Protection would find its newest key unreadable, fall back
  to an older key in the same ring load, write a new key and cache that degraded ring for up to a day. To prevent this, for
  30 seconds after **any** unwrap fails as unavailable, the provider refuses wraps in the `dataprotection` scope. The hold is
  never cleared early, not even by a successful unwrap (such as the fallback key's), and expires on its own. With the hold, the
  ring load fails and is retried instead.
- Tenant data keys are not held. `DataKeyStore` creates a key only when a tenant has no active key, never because an unwrap
  failed.
- A running process keeps the key ring it already has in memory. If a scheduled ring refresh fails, it keeps using the old
  ring.

### Latency on request threads

The provider's calls are synchronous, because the interface is, so they block a thread while Key Vault answers.
- **One Key Vault call** makes at most `1 + MaxRetries` attempts of up to `NetworkTimeout` each, plus backoff (exponential from
  200 ms, at most 2 s per wait). With the defaults (3 s, 2 retries) that is 3 × 3 s + about 0.6 s, roughly **10 s**.
- **Token acquisition** comes on top. It uses the same budget per request, so the worst case is about another 10 s when the
  managed identity endpoint does not answer.
- **The first wrap in a process** can make up to three Key Vault calls: the version lookup, the SDK's one-time download of the
  public key, and the wrap. The worst case is therefore about **30 s plus token acquisition**. Later wraps and unwraps make one
  call each.
- **Concurrent callers before any version is known** do not queue for an attempt each. One caller tries; the failure is then
  remembered for 5 seconds, and the others fail at once with `KeyEncryptionUnavailableException`.
- `DataKeyStore` caches unwrapped keys and Data Protection loads its ring rarely, so only cold paths wait on Key Vault. During a
  long outage, a burst of cold requests can still hold threads for up to the worst case above. Lower `NetworkTimeout` or
  `MaxRetries` if that matters more than riding out brief blips.

## Expected call volume

- **Tenant data keys:** unwrapped DEKs are cached per process for 10 minutes per (tenant, key id). The worst case is about one
  unwrap per active tenant key per instance every 10 minutes. For example, 500 busy tenants on 4 instances make at most about
  2,000 unwraps per 10 minutes. Wraps happen only when a tenant gets its first key or rotates.
- **Data Protection:** one unwrap per stored key per key-ring load, which happens at startup and then about daily. A wrap
  happens only when a new key is generated (every 90 days by default).
- **Version lookup:** one `GetKey` per instance per `RefreshInterval`, plus one per version when a `CryptographyClient` is
  first created for it.

This volume is far below Key Vault's per-vault throttling limits for RSA 3072 operations (see the Azure Key Vault service
limits). If throttling (429) does occur, it surfaces as `KeyEncryptionUnavailableException`.

## Live test (optional)

`KeyVaultKekTests.Live_key_vault_round_trip` runs only when `DEALERPLATFORM_TEST_KEYVAULT_KEY_ID` is set to a key URI that your
credential can use. Optionally set `DEALERPLATFORM_TEST_KEYVAULT_MI_CLIENT_ID` as well. Otherwise the test is reported as
skipped. Every other test uses an offline fake behind `IKeyVaultKeyClient`.
