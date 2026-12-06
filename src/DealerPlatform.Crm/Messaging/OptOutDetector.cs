using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Crm.Messaging;

/// <summary>What an inbound message asks for: a normal message, an opt-out, a re-opt-in, or the HELP reply.</summary>
public enum InboundIntent { Message, OptOut, OptIn, Help }

/// <summary>
/// Which revocation tier matched (user decision U4, ruling R35). <see cref="Tier1"/> and <see cref="Tier2"/> act automatically;
/// <see cref="Tier3"/> only flags a possible revocation for staff (<c>crm.PossibleRevocation</c>).
/// </summary>
public enum RevocationTier { None = 0, Tier1 = 1, Tier2 = 2, Tier3 = 3 }

/// <summary>
/// The detector's verdict. <see cref="Rule"/> is a fixed slug from <see cref="OptOutDetector.Rules"/> (safe to log), never message text.
/// <see cref="InboundIntent.OptOut"/> comes with Tier 1 or 2; <see cref="InboundIntent.OptIn"/> and <see cref="InboundIntent.Help"/>
/// with Tier 1; <see cref="InboundIntent.Message"/> with Tier 3 (append and flag) or <see cref="RevocationTier.None"/>.
/// </summary>
public sealed record Detection(InboundIntent Intent, RevocationTier Tier, string? Rule)
{
    public static readonly Detection None = new(InboundIntent.Message, RevocationTier.None, null);

    /// <summary>Tier 3: the message is a normal message and also a possible revocation.</summary>
    public bool IsFlag => Tier == RevocationTier.Tier3;

    /// <summary>
    /// For a Tier 3 flag, what raised it (fix round 1, U6): a demoted or long phrase → <see cref="PossibleRevocationTrigger.Phrase"/> (the
    /// only kind that auto-converts), a single opt-out word in a sentence → <see cref="PossibleRevocationTrigger.Word"/>,
    /// <c>wrong number</c> → <see cref="PossibleRevocationTrigger.WrongNumber"/>, <c>who is this</c> → <see cref="PossibleRevocationTrigger.WhoIsThis"/>.
    /// Null when the message is not a flag.
    /// </summary>
    public PossibleRevocationTrigger? Trigger => Tier != RevocationTier.Tier3 ? null : Rule switch
    {
        OptOutDetector.Rules.Phrase or OptOutDetector.Rules.PhraseLong or OptOutDetector.Rules.PhraseNegated or OptOutDetector.Rules.PhraseQuestion
            or OptOutDetector.Rules.PhraseWeak => PossibleRevocationTrigger.Phrase,
        OptOutDetector.Rules.KeywordInText => PossibleRevocationTrigger.Word,
        OptOutDetector.Rules.WrongNumber => PossibleRevocationTrigger.WrongNumber,
        OptOutDetector.Rules.WhoIsThis => PossibleRevocationTrigger.WhoIsThis,
        _ => null,
    };
}

/// <summary>
/// Pure opt-out / opt-in detection for inbound SMS bodies and email replies (Plan 3 Task 12; user decision U4, ruling R35). No I/O,
/// no state, linear in the input (token scans only; the few regexes are anchored line tests over single lines).
/// <para>
/// <b>Normalisation</b> (<see cref="Normalize"/>), in order: trim; Unicode NFKC (so full-width letters are plain ones), then invariant
/// casefold (lower-case); curly apostrophes and quotes straightened; hyphens and dashes become spaces; apostrophes are removed (so
/// <c>don't</c> → <c>dont</c>); variation selectors U+FE00-FE0F are dropped; a combining mark is kept only right after a kept letter or
/// digit (fix round 1, I2: an emoji's trailing marks never survive); every other character that is not a letter or digit (punctuation,
/// symbols, emoji, controls) becomes a space; whitespace is collapsed; tokens with no letter or digit are removed; leading and trailing
/// filler tokens (<c>please</c>, <c>pls</c>, <c>thanks</c>, <c>thank you</c>, <c>now</c>, <c>ok</c>) are dropped, repeatedly. For matching
/// only, accents are also folded (<c>envíes</c> → <c>envies</c>, U6); <see cref="Normalize"/> itself keeps them.
/// </para>
/// <para>
/// <b>Tier 1</b>: the whole normalised message equals a keyword. Opt-out: <c>stop</c>, <c>stopall</c>, <c>stop all</c>,
/// <c>unsubscribe</c>, <c>cancel</c>, <c>end</c>, <c>quit</c>, <c>revoke</c>, <c>opt out</c>, <c>optout</c>, and Spanish <c>alto</c>,
/// <c>parar</c>, <c>cancelar</c>, <c>baja</c>. Re-opt-in: <c>start</c>, <c>unstop</c>, <c>yes</c>. <c>help</c>: the HELP reply.
/// </para>
/// <para>
/// <b>Tier 2</b>: the normalised message is at most <see cref="MaxPhraseMessageLength"/> characters and contains an explicit revocation
/// phrase, matched on token boundaries (see <see cref="Phrases"/>; plus <c>revoke</c> within 3 tokens of <c>consent</c>). A hit is
/// demoted to Tier 3 when the original message ends with <c>?</c>, or when every hit is negated (<c>dont</c>, <c>do not</c>,
/// <c>never</c> or <c>not</c> immediately before it; <c>don't</c> normalises to <c>dont</c>). Spanish phrases (U6, accent- and
/// case-insensitive, same cap) are demoted the same way, with the Spanish negators <c>no</c> and <c>nunca</c> (which never demote an
/// English phrase: "No, stop texting me" opts out). A Spanish sending verb needs a messaging object (<c>mensajes</c>, <c>textos</c>,
/// <c>sms</c>, <c>mas …</c>, <c>nada</c>) for an automatic opt-out; <c>texteen</c> may stand alone, <c>escriban</c>/<c>escribirme</c> only at
/// the end of the message; any other bare sending verb is a Tier 3 phrase flag (<see cref="Rules.PhraseWeak"/>, fix round 2, NI2).
/// </para>
/// <para>
/// <b>Tier 3</b> (flag only): a phrase in a longer message, a demoted phrase, a Tier 1 opt-out word as a token inside a longer message
/// (except <c>stop</c> followed by <c>by</c>, <c>in</c>, <c>at</c>, <c>over</c> or <c>the deal</c>; and <c>end</c>, <c>cancel</c>,
/// <c>quit</c> unless followed by <c>texts</c> or <c>messages</c>; the Spanish <c>alto</c>, <c>baja</c>, <c>parar</c>, <c>cancelar</c> only
/// when the message also has a messaging noun <c>mensajes</c>/<c>textos</c>/<c>sms</c> or the word takes a messaging object such as
/// <c>parar de escribirme</c>, U6), <c>wrong number</c>, and <c>who is this</c> (or <c>whos this</c>) from a number that has sent no
/// earlier inbound message. <see cref="Detection.Trigger"/> says which.
/// </para>
/// <para>
/// <b>Email</b> (<see cref="DetectEmail"/>): quoted text and signatures are stripped first (<see cref="StripQuotedReply"/>). Tier 1
/// opt-out keywords apply to the subject (reply prefixes such as <c>Re:</c> removed) or to the first non-quoted line. A Tier 2 phrase in
/// the non-quoted body is only a flag. There are no email re-opt-in or HELP keywords.
/// </para>
/// </summary>
public static class OptOutDetector
{
    /// <summary>Longest normalised message (characters) in which a Tier 2 phrase opts out automatically.</summary>
    public const int MaxPhraseMessageLength = 160;

    /// <summary>The fixed rule slugs a <see cref="Detection"/> reports.</summary>
    public static class Rules
    {
        public const string Keyword = "keyword";
        public const string Phrase = "phrase";
        public const string PhraseLong = "phrase-long";
        public const string PhraseNegated = "phrase-negated";
        public const string PhraseQuestion = "phrase-question";
        public const string PhraseWeak = "phrase-weak";
        public const string KeywordInText = "keyword-in-text";
        public const string WrongNumber = "wrong-number";
        public const string WhoIsThis = "who-is-this";
    }

    private static readonly HashSet<string> OptOutKeywords = new(StringComparer.Ordinal)
    {
        "stop", "stopall", "stop all", "unsubscribe", "cancel", "end", "quit", "revoke", "opt out", "optout",
        "alto", "parar", "cancelar", "baja",
    };

    private static readonly HashSet<string> OptInKeywords = new(StringComparer.Ordinal) { "start", "unstop", "yes" };

    private const string HelpKeyword = "help";

    /// <summary>Single-token Tier 1 opt-out words looked for inside longer messages (Tier 3); <c>opt out</c> is checked as a pair.</summary>
    private static readonly HashSet<string> OptOutTokens = new(StringComparer.Ordinal)
    {
        "stop", "stopall", "unsubscribe", "cancel", "end", "quit", "revoke", "optout", "alto", "parar", "cancelar", "baja",
    };

    private static readonly string[][] Fillers = [["please"], ["pls"], ["thanks"], ["thank", "you"], ["now"], ["ok"]];

    private static readonly HashSet<string> StopExceptions = new(StringComparer.Ordinal) { "by", "in", "at", "over" };
    private static readonly HashSet<string> TextNouns = new(StringComparer.Ordinal) { "texts", "messages" };
    private static readonly HashSet<string> NegationTokens = new(StringComparer.Ordinal) { "dont", "never", "not" };

    /// <summary>
    /// The Tier 2 phrases, each a sequence of slots; a slot is a set of alternative token sequences. Matched on token boundaries over the
    /// normalised message.
    /// </summary>
    private static readonly PhraseSpec[] Phrases =
    [
        Phrase("stop|quit|cease", "texting|messaging|contacting|sending|these texts|the texts|these messages|the messages|all texts"),
        Phrase("do not|dont|never", "text|message|contact", "me|us|this number"),
        Phrase("no more", "texts|messages"),
        Phrase("remove|delete", "me|my number"),
        Phrase("take", "me|my number", "off"),
        Phrase("off", "your|the|this", "list"),
        Phrase("unsubscribe me"),
        Phrase("opt me out"),
        Phrase("i opt out"),
        Phrase("opt out of", "texts|messages"),
        Phrase("leave me alone"),
        Phrase("lose my number"),
        // Spanish (U6), on accent-folded tokens; an empty alternative makes a slot optional (tried last). Fix round 2 (NI2): after a
        // sending verb an automatic match needs a messaging object (MessagingObject); "texteen" may stand bare; "escriban" and
        // "escribirme" only at the very end of the message. Any other bare sending verb is a weak match: a Tier 3 phrase flag.
        Spanish("no me", "envie|envies|mande|mandes|escriba|escriban", MessagingObject),
        Spanish("no me", "texteen"),
        Spanish("no me", "escriban") with { AtEnd = true },
        Spanish("no", "quiero|deseo", "recibir|", "mas|", "mensajes|textos"),
        Spanish("ya no me", "manden|envien|escriban", MessagingObject),
        Spanish("ya no me", "texteen"),
        Spanish("ya no me", "escriban") with { AtEnd = true },
        Spanish("dejen|deje", "de", "enviar|mandar|escribir|enviarme|mandarme|escribirme", MessagingObject),
        Spanish("dejen|deje", "de", "escribirme") with { AtEnd = true },
        Spanish("darme de baja"),
        Spanish("borren|eliminen", "mi numero"),
        Spanish("quitenme|quiteme", "de", "la|su", "lista"),
        Spanish("no mas", "mensajes|textos"),
        Spanish("no me", "envie|envies|mande|mandes|escriba|escriban") with { Weak = true },
        Spanish("ya no me", "manden|envien|escriban") with { Weak = true },
        Spanish("dejen|deje", "de", "enviar|mandar|escribir|enviarme|mandarme|escribirme") with { Weak = true },
    ];

    /// <summary>
    /// A Tier 2 phrase. <see cref="AtEnd"/>: matches only when it ends the message. <see cref="Weak"/>: a match is never an automatic
    /// opt-out, only a Tier 3 phrase flag (a Spanish sending verb with no messaging object, NI2).
    /// </summary>
    private sealed record PhraseSpec(string[][][] Slots, bool IsSpanish)
    {
        public bool AtEnd { get; init; }

        public bool Weak { get; init; }
    }

    /// <summary>What must follow a Spanish sending verb for an automatic opt-out (NI2).</summary>
    private const string MessagingObject = "mensajes|textos|sms|mas mensajes|mas textos|mas sms|nada";

    private static PhraseSpec Phrase(params string[] slots) => new(Slots(slots), false);

    private static PhraseSpec Spanish(params string[] slots) => new(Slots(slots), true);

    /// <summary>Each slot's alternatives, each pre-split into tokens (an empty alternative is the empty sequence).</summary>
    private static string[][][] Slots(string[] slots) =>
        [.. slots.Select(s => s.Split('|').Select(a => a.Length == 0 ? Array.Empty<string>() : a.Split(' ')).ToArray())];

    private static readonly HashSet<string> SpanishNegationTokens = new(StringComparer.Ordinal) { "no", "nunca" };

    /// <summary>Spanish opt-out words that flag inside a sentence only with a messaging noun or object (U6).</summary>
    private static readonly HashSet<string> SpanishWords = new(StringComparer.Ordinal) { "alto", "baja", "parar", "cancelar" };

    private static readonly HashSet<string> MessagingNouns = new(StringComparer.Ordinal) { "mensajes", "textos", "sms" };

    private static readonly HashSet<string> MessagingVerbs = new(StringComparer.Ordinal)
    {
        "escribirme", "enviarme", "mandarme", "textearme", "escribir", "enviar", "mandar", "textear",
    };

    private static readonly string[] WrongNumberTokens = ["wrong", "number"];
    private static readonly string[][] WhoIsThisTokens = [["who", "is", "this"], ["whos", "this"]];

    // ------------------------------------------------------------------ normalisation

    /// <summary>The normalised form of <paramref name="text"/> (see the type remarks); empty for null or blank.</summary>
    public static string Normalize(string? text) => string.Join(' ', Tokens(text, fold: false));

    /// <summary>The normalised tokens; <paramref name="fold"/> also folds accents (matching only).</summary>
    private static List<string> Tokens(string? text, bool fold = true)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var s = text.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var buffer = new StringBuilder(s.Length);
        var afterLetterOrDigit = false;
        foreach (var c in s)
        {
            switch (c)
            {
                // Apostrophes (straight or curly) are removed, so "don't" and "don\u2019t" both become "dont".
                case '\'' or '\u2018' or '\u2019' or '\u201B' or '\u02BC' or '\u2032':
                    continue;
                // Variation selectors (emoji presentation, I2) are dropped outright.
                case >= '\uFE00' and <= '\uFE0F':
                    continue;
                // Quotes (straightened, then stripped like other punctuation) and hyphens/dashes become separators.
                case '"' or '\u201C' or '\u201D' or '\u201E' or '\u201F' or '-' or '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212':
                    buffer.Append(' ');
                    afterLetterOrDigit = false;
                    continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                buffer.Append(c);
                afterLetterOrDigit = true;
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                // A combining mark belongs to the letter or digit before it; anywhere else (after an emoji or punctuation) it is dropped.
                if (afterLetterOrDigit)
                    buffer.Append(c);
            }
            else
            {
                buffer.Append(' ');
                afterLetterOrDigit = false;
            }
        }

        var normalized = buffer.ToString();
        if (fold)
            normalized = FoldAccents(normalized);
        // Safety net: a token without any letter or digit (e.g. stray marks) is never a word.
        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.Any(char.IsLetterOrDigit)).ToList();
        bool changed;
        do
        {
            changed = false;
            foreach (var filler in Fillers)
            {
                if (StartsWith(tokens, 0, filler))
                {
                    tokens.RemoveRange(0, filler.Length);
                    changed = true;
                }

                if (tokens.Count >= filler.Length && StartsWith(tokens, tokens.Count - filler.Length, filler))
                {
                    tokens.RemoveRange(tokens.Count - filler.Length, filler.Length);
                    changed = true;
                }
            }
        }
        while (changed && tokens.Count > 0);

        return tokens;
    }

    private static string FoldAccents(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var folded = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                folded.Append(c);
        }

        return folded.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool StartsWith(IReadOnlyList<string> tokens, int at, IReadOnlyList<string> sequence)
    {
        if (at < 0 || at + sequence.Count > tokens.Count)
            return false;
        for (var k = 0; k < sequence.Count; k++)
        {
            if (!string.Equals(tokens[at + k], sequence[k], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ SMS

    /// <summary>
    /// Classifies an inbound SMS body. <paramref name="senderHasEarlierInbound"/>: whether this number sent the tenant an inbound message
    /// before (only used for <c>who is this</c>).
    /// </summary>
    public static Detection DetectSms(string? body, bool senderHasEarlierInbound)
    {
        var tokens = Tokens(body);
        if (tokens.Count == 0)
            return Detection.None;
        var normalized = string.Join(' ', tokens);

        if (OptOutKeywords.Contains(normalized))
            return new Detection(InboundIntent.OptOut, RevocationTier.Tier1, Rules.Keyword);
        if (OptInKeywords.Contains(normalized))
            return new Detection(InboundIntent.OptIn, RevocationTier.Tier1, Rules.Keyword);
        if (normalized == HelpKeyword)
            return new Detection(InboundIntent.Help, RevocationTier.Tier1, Rules.Keyword);

        var phrase = FindPhrases(tokens);
        if (phrase.Found)
        {
            var question = body!.TrimEnd().EndsWith('?');
            if (normalized.Length > MaxPhraseMessageLength)
                return Flag(Rules.PhraseLong);
            if (question)
                return Flag(Rules.PhraseQuestion);
            if (phrase.AnyUnnegated)
                return new Detection(InboundIntent.OptOut, RevocationTier.Tier2, Rules.Phrase);
            return Flag(phrase.AnyWeakUnnegated ? Rules.PhraseWeak : Rules.PhraseNegated);
        }

        if (HasKeywordInText(tokens))
            return Flag(Rules.KeywordInText);
        if (Contains(tokens, WrongNumberTokens))
            return Flag(Rules.WrongNumber);
        if (!senderHasEarlierInbound && WhoIsThisTokens.Any(w => Contains(tokens, w)))
            return Flag(Rules.WhoIsThis);
        return Detection.None;
    }

    private static Detection Flag(string rule) => new(InboundIntent.Message, RevocationTier.Tier3, rule);

    /// <summary>Whether any phrase matched, and whether any strong (or only weak) match is not negated.</summary>
    private readonly record struct PhraseHits(bool Found, bool AnyUnnegated, bool AnyWeakUnnegated = false);

    /// <summary>Every Tier 2 phrase occurrence: whether there is one, and whether any is not immediately preceded by a negation.</summary>
    private static PhraseHits FindPhrases(IReadOnlyList<string> tokens)
    {
        var found = false;
        var weak = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            foreach (var phrase in Phrases)
            {
                var end = MatchEnd(tokens, i, phrase.Slots);
                if (end < 0 || (phrase.AtEnd && end != tokens.Count))
                    continue;
                found = true;
                if (NegatedBefore(tokens, i, phrase.IsSpanish))
                    continue;
                if (!phrase.Weak)
                    return new PhraseHits(true, true);
                weak = true;
            }

            if (RevokeConsentAt(tokens, i))
            {
                found = true;
                if (!NegatedBefore(tokens, i, spanish: false))
                    return new PhraseHits(true, true);
            }
        }

        return new PhraseHits(found, false, weak);
    }

    /// <summary>The token index just past a match of <paramref name="slots"/> at <paramref name="at"/>, or -1.</summary>
    private static int MatchEnd(IReadOnlyList<string> tokens, int at, string[][][] slots)
    {
        var position = at;
        foreach (var slot in slots)
        {
            var matched = false;
            foreach (var words in slot)
            {
                if (StartsWith(tokens, position, words))
                {
                    position += words.Length;
                    matched = true;
                    break;
                }
            }

            if (!matched)
                return -1;
        }

        return position;
    }

    /// <summary><c>revoke</c> at <paramref name="at"/> with <c>consent</c> within 3 tokens either side.</summary>
    private static bool RevokeConsentAt(IReadOnlyList<string> tokens, int at)
    {
        if (tokens[at] != "revoke")
            return false;
        for (var j = Math.Max(0, at - 3); j <= Math.Min(tokens.Count - 1, at + 3); j++)
        {
            if (tokens[j] == "consent")
                return true;
        }

        return false;
    }

    private static bool NegatedBefore(IReadOnlyList<string> tokens, int at, bool spanish) => spanish
        ? at >= 1 && SpanishNegationTokens.Contains(tokens[at - 1])
        : (at >= 1 && NegationTokens.Contains(tokens[at - 1])) || (at >= 2 && tokens[at - 2] == "do" && tokens[at - 1] == "not");

    private static bool HasKeywordInText(IReadOnlyList<string> tokens)
    {
        var messagingNoun = tokens.Any(MessagingNouns.Contains);
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var next = i + 1 < tokens.Count ? tokens[i + 1] : null;
            if (token == "opt" && next == "out")
                return true;
            if (!OptOutTokens.Contains(token))
                continue;
            switch (token)
            {
                case "stop":
                    if (next is not null && StopExceptions.Contains(next))
                        continue;
                    if (next == "the" && i + 2 < tokens.Count && tokens[i + 2] == "deal")
                        continue;
                    return true;
                case "end" or "cancel" or "quit":
                    if (next is not null && TextNouns.Contains(next))
                        return true;
                    continue;
                case var word when SpanishWords.Contains(word):
                    // U6: common in ordinary Spanish ("el precio es muy alto", "cancelar la cita"): only with a messaging noun in the
                    // message or a messaging object ("parar de escribirme"); a bare "me" is never enough.
                    if (messagingNoun || (next == "de" && i + 2 < tokens.Count && MessagingVerbs.Contains(tokens[i + 2])))
                        return true;
                    continue;
                default:
                    return true;
            }
        }

        return false;
    }

    private static bool Contains(IReadOnlyList<string> tokens, IReadOnlyList<string> sequence)
    {
        for (var i = 0; i + sequence.Count <= tokens.Count; i++)
        {
            if (StartsWith(tokens, i, sequence))
                return true;
        }

        return false;
    }

    // ------------------------------------------------------------------ email

    /// <summary>
    /// Classifies an email reply: Tier 1 opt-out keywords on the subject (reply prefixes removed) or the first non-quoted line →
    /// <see cref="InboundIntent.OptOut"/>; a Tier 2 phrase anywhere in the non-quoted body → a Tier 3 flag (never automatic).
    /// </summary>
    public static Detection DetectEmail(string? subject, string? body)
    {
        var text = StripQuotedReply(body);
        var firstLine = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (OptOutKeywords.Contains(Normalize(StripReplyPrefixes(subject))) || OptOutKeywords.Contains(Normalize(firstLine)))
            return new Detection(InboundIntent.OptOut, RevocationTier.Tier1, Rules.Keyword);
        return FindPhrases(Tokens(text)).Found ? Flag(Rules.Phrase) : Detection.None;
    }

    private static readonly Regex ReplyPrefix = new(@"^\s*(re|fw|fwd|aw|sv|tr)\s*(\[\d+\])?\s*:\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string? StripReplyPrefixes(string? subject)
    {
        if (subject is null)
            return null;
        var s = subject.Length > 1000 ? subject[..1000] : subject;
        for (var i = 0; i < 20; i++)
        {
            var stripped = ReplyPrefix.Replace(s, "", 1);
            if (stripped.Length == s.Length)
                break;
            s = stripped;
        }

        return s;
    }

    // An attribution line ("On Mon, Dec 7, 2026 at 9:00 AM Dealer <x> wrote:"), possibly wrapped onto a second line; Spanish too.
    private static readonly Regex AttributionStart = new(@"^(on|el)\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AttributionEnd = new(@"(wrote|escribi[oó])\s*:\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OriginalMessage = new(@"^-{2,}\s*original message\s*-{2,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex HeaderLine = new(@"^(sent|date|to|subject|cc)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Longest line the attribution and header regexes look at (they are anchored; this only bounds the work).</summary>
    private const int MaxLineForPatterns = 1000;

    /// <summary>
    /// The new text of an email reply: lines quoted with <c>&gt;</c> are dropped, and everything from the first quote header or signature
    /// on is cut: an attribution line (<c>On … wrote:</c>, also wrapped over two lines, or Spanish <c>El … escribió:</c>),
    /// <c>-----Original Message-----</c>, an Outlook <c>____</c> separator, a <c>From:</c> line followed within four lines by
    /// <c>Sent:</c>/<c>Date:</c>/<c>To:</c>/<c>Subject:</c>, the signature delimiter <c>--</c>, or <c>Sent from my …</c>. Trimmed; empty for null.
    /// </summary>
    public static string StripQuotedReply(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var kept = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.StartsWith('>'))
                continue;
            if (IsCutLine(lines, i, trimmed))
                break;
            kept.Append(line).Append('\n');
        }

        return kept.ToString().Trim();
    }

    private static bool IsCutLine(string[] lines, int i, string trimmed)
    {
        if (trimmed is "--" || lines[i] == "-- ")
            return true;
        if (trimmed.Length >= 10 && trimmed.All(c => c == '_'))
            return true;
        if (trimmed.StartsWith("Sent from my ", StringComparison.OrdinalIgnoreCase))
            return true;
        if (trimmed.Length > MaxLineForPatterns)
            return false;
        if (OriginalMessage.IsMatch(trimmed))
            return true;
        if (AttributionStart.IsMatch(trimmed))
        {
            if (AttributionEnd.IsMatch(trimmed))
                return true;
            if (i + 1 < lines.Length && lines[i + 1].Trim() is { Length: <= MaxLineForPatterns } next && AttributionEnd.IsMatch(next))
                return true;
        }

        if (trimmed.StartsWith("From:", StringComparison.OrdinalIgnoreCase))
        {
            for (var j = i + 1; j < Math.Min(lines.Length, i + 5); j++)
            {
                var candidate = lines[j].Trim();
                if (candidate.Length <= MaxLineForPatterns && HeaderLine.IsMatch(candidate))
                    return true;
            }
        }

        return false;
    }
}
