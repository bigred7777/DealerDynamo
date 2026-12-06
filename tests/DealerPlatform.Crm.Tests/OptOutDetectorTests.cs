using DealerPlatform.Crm.Messaging;

namespace DealerPlatform.Crm.Tests;

/// <summary>
/// Plan 3 Task 12 (user decision U4, ruling R35): the pure three-tier revocation detector. Tier 1 (the whole normalised message is a
/// keyword) and Tier 2 (an explicit revocation phrase in a short message) opt out automatically; Tier 3 only flags a possible
/// revocation for staff.
/// </summary>
public sealed class OptOutDetectorTests
{
    private static Detection Sms(string body, bool earlierInbound = true) => OptOutDetector.DetectSms(body, earlierInbound);

    // ---------------------------------------------------------------- normalisation

    [Theory]
    [InlineData("  STOP  ", "stop")]
    [InlineData(" Stop. ", "stop")]
    [InlineData("unsubscribe!", "unsubscribe")]
    [InlineData("Opt-Out", "opt out")]
    [InlineData("opt‐out", "opt out")]
    [InlineData("Don’t text me", "dont text me")]
    [InlineData("“STOP”", "stop")]
    [InlineData("stop \U0001F621\U0001F621", "stop")]
    [InlineData("Please STOP now, thanks!", "stop")]
    [InlineData("ok thank you stop pls", "stop")]
    [InlineData("STOP   ALL", "stop all")]
    [InlineData("now", "")]
    [InlineData("Thanks, see you at 5", "see you at 5")]
    [InlineData("please stop calling", "stop calling")]
    [InlineData("CANCELAR", "cancelar")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Normalize_follows_the_seven_steps(string? input, string expected) => Assert.Equal(expected, OptOutDetector.Normalize(input));

    [Fact]
    public void Normalize_keeps_inner_filler_words()
    {
        // Only leading and trailing filler is dropped, repeatedly; "thank you" is one filler.
        Assert.Equal("is fine", OptOutDetector.Normalize("Thanks now, is fine ok"));
        Assert.Equal("stop", OptOutDetector.Normalize("STOP NOW THANKS"));
        Assert.Equal("stop", OptOutDetector.Normalize("Thank you. Stop. Thank you"));
        Assert.Equal("can you stop by now or later", OptOutDetector.Normalize("Can you stop by now or later?"));
    }

    // ---------------------------------------------------------------- tier 1

    [Theory]
    [InlineData("STOP")]
    [InlineData("stop")]
    [InlineData(" Stop. ")]
    [InlineData("unsubscribe!")]
    [InlineData("StopAll")]
    [InlineData("stop all")]
    [InlineData("Cancel")]
    [InlineData("END")]
    [InlineData("quit")]
    [InlineData("Revoke")]
    [InlineData("opt out")]
    [InlineData("opt-out")]
    [InlineData("OPTOUT")]
    [InlineData("Alto")]
    [InlineData("parar")]
    [InlineData("Cancelar.")]
    [InlineData("BAJA")]
    [InlineData("Stop please")]
    [InlineData("please stop!!")]
    [InlineData("STOP \U0001F6D1")]
    public void Tier1_keywords_opt_out(string body)
    {
        var d = Sms(body);
        Assert.Equal((InboundIntent.OptOut, RevocationTier.Tier1), (d.Intent, d.Tier));
        Assert.Equal(OptOutDetector.Rules.Keyword, d.Rule);
    }

    [Theory]
    [InlineData("START")]
    [InlineData("unstop")]
    [InlineData("Yes!")]
    [InlineData("yes please")]
    public void Tier1_reopt_in_keywords(string body)
    {
        var d = Sms(body);
        Assert.Equal((InboundIntent.OptIn, RevocationTier.Tier1), (d.Intent, d.Tier));
    }

    [Fact]
    public void Help_is_the_help_keyword()
    {
        Assert.Equal(InboundIntent.Help, Sms("HELP").Intent);
        Assert.Equal(InboundIntent.Help, Sms(" help? ").Intent);
        Assert.Equal(InboundIntent.Message, Sms("can you help me find a truck").Intent);
    }

    // ---------------------------------------------------------------- tier 2

    [Theory]
    [InlineData("Please stop texting me")]
    [InlineData("quit messaging me already")]
    [InlineData("Cease contacting me")]
    [InlineData("stop sending these texts")]
    [InlineData("STOP THE TEXTS")]
    [InlineData("stop these messages")]
    [InlineData("stop the messages")]
    [InlineData("quit all texts")]
    [InlineData("Do not text me")]
    [InlineData("dont message us")]
    [InlineData("Don’t contact this number again")]
    [InlineData("never text me")]
    [InlineData("No more texts")]
    [InlineData("no more messages please")]
    [InlineData("remove me")]
    [InlineData("Delete my number")]
    [InlineData("take me off")]
    [InlineData("take my number off your list")]
    [InlineData("I want off your list")]
    [InlineData("get me off the list")]
    [InlineData("off this list")]
    [InlineData("unsubscribe me")]
    [InlineData("opt me out")]
    [InlineData("I opt out")]
    [InlineData("opt out of texts")]
    [InlineData("I revoke my consent")]
    [InlineData("revoke consent")]
    [InlineData("consent, revoke")]
    [InlineData("leave me alone")]
    [InlineData("Lose my number")]
    public void Tier2_phrases_opt_out(string body)
    {
        var d = Sms(body);
        Assert.Equal((InboundIntent.OptOut, RevocationTier.Tier2, OptOutDetector.Rules.Phrase), (d.Intent, d.Tier, d.Rule));
    }

    [Theory]
    [InlineData("dont stop texting me", OptOutDetector.Rules.PhraseNegated)]
    [InlineData("I do not stop messaging people", OptOutDetector.Rules.PhraseNegated)]
    [InlineData("never stop sending these texts", OptOutDetector.Rules.PhraseNegated)]
    [InlineData("You will not stop texting me, will you", OptOutDetector.Rules.PhraseNegated)]
    [InlineData("Should I take my number off your list?", OptOutDetector.Rules.PhraseQuestion)]
    [InlineData("Can you remove me?", OptOutDetector.Rules.PhraseQuestion)]
    [InlineData("why do you keep texting, do not text me?", OptOutDetector.Rules.PhraseQuestion)]
    public void Negated_or_question_phrase_is_flag_not_optout(string body, string rule)
    {
        var d = Sms(body);
        Assert.Equal((InboundIntent.Message, RevocationTier.Tier3, rule), (d.Intent, d.Tier, d.Rule));
    }

    [Fact]
    public void Long_message_with_phrase_is_flag()
    {
        var filler = string.Join(' ', Enumerable.Repeat("the car was great and the price was fair", 4)); // 159 characters
        var body = filler + " but please stop texting me";
        Assert.True(OptOutDetector.Normalize(body).Length > OptOutDetector.MaxPhraseMessageLength);
        var d = Sms(body);
        Assert.Equal((InboundIntent.Message, RevocationTier.Tier3, OptOutDetector.Rules.PhraseLong), (d.Intent, d.Tier, d.Rule));

        // Exactly 160 normalised characters is still short.
        var exact = new string('a', 160 - "stop texting me ".Length);
        Assert.Equal(160, OptOutDetector.Normalize("stop texting me " + exact).Length);
        Assert.Equal(RevocationTier.Tier2, Sms("stop texting me " + exact).Tier);
    }

    [Fact]
    public void Phrases_match_on_token_boundaries_only()
    {
        // "stop texting" inside other words never matches; "remove me" needs the token "me".
        Assert.Equal(RevocationTier.None, Sms("nonstop textingstuff").Tier);
        Assert.Equal(RevocationTier.None, Sms("please remove meat from the order").Tier);
        Assert.Equal(RevocationTier.None, Sms("I'll take my numbers off").Tier);
        // revoke must be within 3 tokens of consent.
        Assert.Equal(RevocationTier.Tier3, Sms("revoke a b c d consent").Tier); // keyword-in-text (revoke), not a phrase
        Assert.Equal(RevocationTier.Tier2, Sms("revoke a b consent").Tier);
    }

    // ---------------------------------------------------------------- tier 3

    [Theory]
    [InlineData("Stop by Saturday")]
    [InlineData("I can stop in tomorrow")]
    [InlineData("we'll stop at the dealership")]
    [InlineData("stop over after work")]
    [InlineData("I'm going to stop the deal talk until Monday")]
    [InlineData("The end of the month works")]
    [InlineData("I need to cancel my appointment")]
    [InlineData("quit my job, need a cheaper car")]
    [InlineData("See you at 5")]
    [InlineData("yes I want the truck")]
    public void Stop_by_saturday_is_normal_message(string body)
    {
        var d = Sms(body);
        Assert.Equal((InboundIntent.Message, RevocationTier.None), (d.Intent, d.Tier));
    }

    [Theory]
    [InlineData("please stop calling", OptOutDetector.Rules.KeywordInText)]
    [InlineData("stop, I bought elsewhere", OptOutDetector.Rules.KeywordInText)]
    [InlineData("how do I unsubscribe from this", OptOutDetector.Rules.KeywordInText)]
    [InlineData("cancel texts", OptOutDetector.Rules.KeywordInText)]
    [InlineData("end messages", OptOutDetector.Rules.KeywordInText)]
    [InlineData("want to opt out soon", OptOutDetector.Rules.KeywordInText)]
    [InlineData("I said STOP ALL", OptOutDetector.Rules.KeywordInText)]
    [InlineData("you have the wrong number", OptOutDetector.Rules.WrongNumber)]
    [InlineData("Wrong number!", OptOutDetector.Rules.WrongNumber)]
    public void Tier3_triggers_flag(string body, string rule)
    {
        var d = Sms(body);
        Assert.Equal((InboundIntent.Message, RevocationTier.Tier3, rule), (d.Intent, d.Tier, d.Rule));
    }

    [Fact]
    public void Who_is_this_flags_only_without_an_earlier_inbound_message()
    {
        Assert.Equal((RevocationTier.Tier3, OptOutDetector.Rules.WhoIsThis), (Sms("Who is this?", earlierInbound: false).Tier, Sms("Who is this?", earlierInbound: false).Rule));
        Assert.Equal(RevocationTier.Tier3, Sms("who's this", earlierInbound: false).Tier);
        Assert.Equal(RevocationTier.None, Sms("Who is this?", earlierInbound: true).Tier);
    }

    // ---------------------------------------------------------------- email

    [Fact]
    public void Email_tier1_on_subject_or_first_unquoted_line()
    {
        Assert.Equal(InboundIntent.OptOut, OptOutDetector.DetectEmail("Unsubscribe", "Hello").Intent);
        Assert.Equal(InboundIntent.OptOut, OptOutDetector.DetectEmail("RE: Re: STOP", null).Intent);
        Assert.Equal(InboundIntent.OptOut, OptOutDetector.DetectEmail("Re: your quote", "\n\n  Unsubscribe.\nThanks, Pat").Intent);
        // Re-opt-in and help are not email keywords.
        Assert.Equal(InboundIntent.Message, OptOutDetector.DetectEmail("start", "yes").Intent);
        Assert.Equal(InboundIntent.Message, OptOutDetector.DetectEmail("help", "help").Intent);
    }

    [Fact]
    public void Email_tier2_phrase_in_unquoted_body_is_a_flag_never_automatic()
    {
        var d = OptOutDetector.DetectEmail("Re: your quote", "Thanks for the offer. Please stop contacting me about this.");
        Assert.Equal((InboundIntent.Message, RevocationTier.Tier3, OptOutDetector.Rules.Phrase), (d.Intent, d.Tier, d.Rule));
        // Only in the quoted part: nothing.
        Assert.Equal(RevocationTier.None, OptOutDetector.DetectEmail("Re: quote", "Sounds good.\n\n> stop contacting me\n").Tier);
    }

    [Fact]
    public void Quoted_text_and_signatures_are_stripped()
    {
        const string reply = """
            Sounds good, see you then.

            On Mon, Dec 7, 2026 at 9:00 AM Dealer <sales@dealer.example> wrote:
            > Reply UNSUBSCRIBE to stop
            > unsubscribe
            """;
        Assert.Equal("Sounds good, see you then.", OptOutDetector.StripQuotedReply(reply));

        const string wrapped = "Ok\nOn Mon, Dec 7, 2026 at 9:00 AM Dealer\n<sales@dealer.example> wrote:\nunsubscribe";
        Assert.Equal("Ok", OptOutDetector.StripQuotedReply(wrapped));
        Assert.Equal("Fine", OptOutDetector.StripQuotedReply("Fine\n-----Original Message-----\nFrom: x\nunsubscribe"));
        Assert.Equal("Fine", OptOutDetector.StripQuotedReply("Fine\n-- \nPat\nunsubscribe"));
        Assert.Equal("Fine", OptOutDetector.StripQuotedReply("Fine\n\nSent from my iPhone\nunsubscribe"));
        Assert.Equal("Fine", OptOutDetector.StripQuotedReply("Fine\n________________________________\nFrom: Dealer\nSent: Monday\nunsubscribe"));
        Assert.Equal("Fine", OptOutDetector.StripQuotedReply("Fine\nFrom: Dealer <a@b.example>\nSent: Monday\nTo: Pat\nSubject: x\nunsubscribe"));
        Assert.Equal("Vale", OptOutDetector.StripQuotedReply("Vale\nEl lun, 7 dic 2026 a las 9:00, Dealer escribió:\n> baja"));
        Assert.Equal("", OptOutDetector.StripQuotedReply(null));
    }

    [Fact]
    public void Quoted_unsubscribe_in_email_reply_does_not_opt_out()
    {
        const string reply = "Sounds good, see you then.\n\nOn Mon, Dec 7, 2026 at 9:00 AM Dealer <x@y.example> wrote:\n> unsubscribe\n";
        Assert.Equal((InboundIntent.Message, RevocationTier.None), (OptOutDetector.DetectEmail("Re: Appointment", reply).Intent, OptOutDetector.DetectEmail("Re: Appointment", reply).Tier));
        // A quoted-only first line ("> STOP") is not the first non-quoted line.
        Assert.Equal(InboundIntent.Message, OptOutDetector.DetectEmail("Re: hi", "> STOP\nsee you soon").Intent);
    }

    [Fact]
    public void Huge_input_is_linear()
    {
        var body = string.Concat(Enumerable.Repeat("stop stop stop do not ", 20_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var d = Sms(body);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.Equal(RevocationTier.Tier3, d.Tier);
        Assert.Equal(RevocationTier.None, OptOutDetector.DetectEmail("x", body).Tier);
    }
}
