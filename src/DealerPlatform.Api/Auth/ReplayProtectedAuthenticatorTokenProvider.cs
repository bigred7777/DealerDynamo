using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// The authenticator (TOTP) provider, replacing Identity's: RFC 6238 (HMAC-SHA1, 6 digits, 30 s steps), accepting one step either
/// side for clock drift, and refusing a code whose time step is not later than the last accepted one, so an observed code cannot be
/// replayed while it is still valid. The last accepted step is stored as an account token (protected at rest like the key).
/// Two concurrent uses of one code race on the account's concurrency stamp; the loser is refused.
/// </summary>
public sealed class ReplayProtectedAuthenticatorTokenProvider(TimeProvider time) : AuthenticatorTokenProvider<IdentityAccount>
{
    public const string LoginProvider = "[DealerPlatform]";
    public const string LastStepTokenName = "TotpLastStep";
    private const int StepSeconds = 30;
    private const int AllowedDriftSteps = 1;

    public override async Task<bool> ValidateAsync(string purpose, string token, UserManager<IdentityAccount> manager, IdentityAccount user)
    {
        ArgumentNullException.ThrowIfNull(manager);
        if (token is not { Length: 6 } || !token.All(char.IsAsciiDigit))
            return false;
        var key = await manager.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key) || !TryFromBase32(key, out var keyBytes))
            return false;

        var lastUsed = long.TryParse(await manager.GetAuthenticationTokenAsync(user, LoginProvider, LastStepTokenName), NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? l : -1;
        var current = time.GetUtcNow().ToUnixTimeSeconds() / StepSeconds;
        var expected = int.Parse(token, CultureInfo.InvariantCulture);
        try
        {
            for (var step = current - AllowedDriftSteps; step <= current + AllowedDriftSteps; step++)
            {
                // Constant work per candidate; the comparison result alone decides.
                if (step <= lastUsed || Compute(keyBytes, step) != expected)
                    continue;
                var stored = await manager.SetAuthenticationTokenAsync(user, LoginProvider, LastStepTokenName, step.ToString(CultureInfo.InvariantCulture));
                return stored.Succeeded;
            }
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static int Compute(byte[] key, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, counter, hash);
        var offset = hash[^1] & 0x0F;
        return (BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7FFFFFFF) % 1_000_000;
    }

    private static bool TryFromBase32(string input, out byte[] bytes)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new List<byte>(input.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in input.TrimEnd('='))
        {
            var value = alphabet.IndexOf(char.ToUpperInvariant(c), StringComparison.Ordinal);
            if (value < 0)
            {
                bytes = [];
                return false;
            }
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }
        bytes = [.. output];
        return bytes.Length > 0;
    }
}
