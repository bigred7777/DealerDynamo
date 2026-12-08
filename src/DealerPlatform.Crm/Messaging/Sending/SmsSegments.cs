using System.Buffers;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// How many SMS segments a body takes (Plan 4 Task 7, spec 7.6: SMS is metered in segments, as Twilio bills; used when the provider's
/// response carries no segment count). Pure and thread-safe.
/// <list type="bullet">
/// <item><b>GSM-7</b> (every character in the GSM 03.38 basic set or its extension table): one segment up to 160 septets, otherwise 153
/// per segment. An extension character (<c>^ { } \ [ ~ ] | €</c> and form feed) takes 2 septets (escape + character) and is never split
/// across two segments.</item>
/// <item><b>UCS-2</b> (any other character): one segment up to 70 UTF-16 code units, otherwise 67 per segment. A character outside the
/// BMP (an emoji) is a surrogate pair, 2 units, never split across two segments.</item>
/// </list>
/// An empty body is 1 segment (a sent message is billed as one).
/// </summary>
public static class SmsSegments
{
    public const int GsmSingle = 160;
    public const int GsmConcatenated = 153;
    public const int Ucs2Single = 70;
    public const int Ucs2Concatenated = 67;

    // GSM 03.38 basic character set (the escape 0x1B itself is not text).
    private static readonly SearchValues<char> Basic = SearchValues.Create(
        "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà");

    // GSM 03.38 extension table: each is sent as escape + character (2 septets).
    private static readonly SearchValues<char> Extension = SearchValues.Create("\f^{}\\[~]|€");

    /// <summary>The number of segments <paramref name="body"/> takes (at least 1).</summary>
    public static int Count(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.Length == 0)
            return 1;
        return IsGsm7(body) ? CountGsm(body) : CountUcs2(body);
    }

    /// <summary>Whether every character of <paramref name="body"/> is in the GSM-7 basic set or its extension table.</summary>
    public static bool IsGsm7(string body)
    {
        foreach (var c in body)
        {
            if (!Basic.Contains(c) && !Extension.Contains(c))
                return false;
        }

        return true;
    }

    private static int CountGsm(string body)
    {
        var septets = 0;
        foreach (var c in body)
            septets += Extension.Contains(c) ? 2 : 1;
        if (septets <= GsmSingle)
            return 1;

        var segments = 1;
        var used = 0;
        foreach (var c in body)
        {
            var size = Extension.Contains(c) ? 2 : 1;
            if (used + size > GsmConcatenated)
            {
                segments++;
                used = 0;
            }

            used += size;
        }

        return segments;
    }

    private static int CountUcs2(string body)
    {
        if (body.Length <= Ucs2Single)
            return 1;

        var segments = 1;
        var used = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var size = char.IsHighSurrogate(body[i]) && i + 1 < body.Length && char.IsLowSurrogate(body[i + 1]) ? 2 : 1;
            if (used + size > Ucs2Concatenated)
            {
                segments++;
                used = 0;
            }

            used += size;
            i += size - 1;
        }

        return segments;
    }
}
