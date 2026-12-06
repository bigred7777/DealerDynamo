using System.Text;
using System.Text.RegularExpressions;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// How a possible revocation's flagged message is shown to staff (Task 12 fix round 1, user decision U7): only that one inbound message,
/// with every run of 7 or more digits (spaces and hyphens allowed inside the run) masked as <c>•••</c> plus its last two digits, then cut to
/// <see cref="MaxLength"/> characters with <see cref="Ellipsis"/> appended. Masking runs first, so a number is never half-shown at the cut.
/// </summary>
public static partial class RevocationText
{
    public const int MaxLength = 300;
    public const string Ellipsis = "…";
    public const string Mask = "•••";

    // A digit, then 6 or more more digits each optionally preceded by spaces or hyphens. Non-backtracking: linear in the input.
    [GeneratedRegex(@"[0-9](?:[ \-]*[0-9]){6,}", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex DigitRun();

    /// <summary>The text to show for <paramref name="body"/> (null stays null).</summary>
    public static string? Display(string? body)
    {
        if (body is null)
            return null;
        var masked = DigitRun().Replace(body, m =>
        {
            var digits = new StringBuilder(2);
            for (var i = m.Value.Length - 1; i >= 0 && digits.Length < 2; i--)
            {
                if (char.IsAsciiDigit(m.Value[i]))
                    digits.Insert(0, m.Value[i]);
            }

            return Mask + digits;
        });
        if (masked.Length <= MaxLength)
            return masked;
        var keep = char.IsHighSurrogate(masked[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return string.Concat(masked.AsSpan(0, keep), Ellipsis);
    }
}
