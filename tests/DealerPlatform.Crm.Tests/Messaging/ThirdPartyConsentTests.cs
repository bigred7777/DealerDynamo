using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Migrations;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging;

/// <summary>
/// Plan 4 Task 8 (spec 6 U-P4-7, 7.7, 7.9): consent records who captured it; <c>Automated</c> and <c>Marketing</c> SMS need consent the
/// dealer captured itself, unless the narrow operator override holds in full (entitlement, allowlisted lead source, stored proof, the
/// dealer named in the disclosure). A daily kill switch ends the override when opt-outs or complaints on third-party sends run high.
/// </summary>
[Collection("platform")]
public sealed class ThirdPartyConsentTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private const string GroupLegalName = "Zephyr Motors Group LLC";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Tuesday 7 Jan 2031, 10:00 in New York (EST): inside the 08:00-21:00 window.</summary>
    private static readonly DateTime Daytime = new(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);

    private SqlServerFixture Sql => platform.Sql;

    // ---------------------------------------------------------------- doubles

    private sealed class FakeSettings : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, new Dictionary<string, string> { [RooftopClock.SettingKey] = Eastern }, [],
                new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private sealed class RecordingSms : ISmsProvider
    {
        public List<OutboundSms> Calls { get; } = [];

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            Calls.Add(sms);
            return Task.FromResult(new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N"), 1));
        }

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
            Task.FromResult<SendLookupResult>(new SendLookupResult.Unknown());
    }

    private sealed class NoEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            throw new InvalidOperationException("No email in these tests.");
    }

    // ---------------------------------------------------------------- helpers

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private sealed record Seeded(Guid TenantId, Guid A, Guid CustomerId, string Phone, Guid LeadSourceId, Guid ConsentId);

    /// <summary>
    /// A tenant whose rooftop A may send SMS, a lead source, and a customer whose only SMS opt-in is a written <c>ThirdPartyLead</c> one from
    /// that source. With <paramref name="full"/>, every override condition holds unless <paramref name="removed"/> names one.
    /// </summary>
    private async Task<Seeded> SeedAsync(bool full = false, string removed = "none")
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Tpc");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", FictionalPhone(), "crm");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        var sourceId = Guid.NewGuid();
        var consentId = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new LeadSource { Id = sourceId, TenantId = tenantId, Name = "LeadHub " + sourceId.ToString("N")[..6], Category = LeadSourceCategory.Internet });
            db.Add(new ContactConsent
            {
                Id = consentId, TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
                Source = "lead:LeadHub", CapturedAt = Daytime.AddDays(-2), Basis = ConsentBasis.Written, EvidenceRef = "lead-raw:1",
                CapturedBy = ConsentCapturedBy.ThirdPartyLead,
            });
            await db.SaveChangesAsync();
        }

        if (full)
        {
            if (removed != "entitlement")
                await GrantOverrideAsync(tenantId, CrmTestData.EntitledSince, null);
            if (removed != "allowlist")
                await AllowlistAsync(tenantId, sourceId);
            if (removed != "evidence")
                await EvidenceAsync(tenantId, consentId, sourceId,
                    removed == "name" ? "I agree to receive texts from a dealer near me." : $"I agree that {GroupLegalName.ToUpperInvariant()} may text me.");
            await LegalNameAsync(tenantId, null, GroupLegalName);
        }

        return new Seeded(tenantId, a, customerId, phone, sourceId, consentId);
    }

    private async Task<Guid> GrantOverrideAsync(Guid tenantId, DateTime from, DateTime? to, Guid? rooftopId = null)
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        var result = await entitlements.GrantAsync(ops, tenantId, rooftopId, EntitlementKeys.SmsAllowThirdPartyLeadConsent, "true", from, to,
            "TEST-CONTRACT", "indemnity acknowledged (test)", Ct);
        return Assert.IsType<EntitlementWriteResult.Ok>(result).EntitlementId;
    }

    /// <summary>Puts the source on the allowlist as an operator would (platform login: dp_app may only read the list).</summary>
    private async Task AllowlistAsync(Guid tenantId, Guid sourceId)
    {
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        ops.Add(new ThirdPartyConsentSource
        {
            TenantId = tenantId, LeadSourceId = sourceId, ApprovedAt = Daytime.AddDays(-30), ApprovedBy = "operator-test", Reason = "contract TEST-CONTRACT",
        });
        await ops.SaveChangesAsync();
    }

    private async Task EvidenceAsync(Guid tenantId, Guid consentId, Guid sourceId, string disclosure, string? ip = "203.0.113.7", string? certificate = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ConsentEvidence
        {
            TenantId = tenantId, ConsentId = consentId, DisclosureText = disclosure, CapturedAt = Daytime.AddDays(-2), IpAddress = ip,
            CertificateRef = certificate, LeadSourceId = sourceId,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A business profile with <paramref name="legalName"/> for the group's (null) or a rooftop's SmsBrand unit.</summary>
    private async Task LegalNameAsync(Guid tenantId, Guid? rooftopId, string legalName)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var step = await db.Set<MessagingOnboarding>().SingleOrDefaultAsync(o =>
            o.Track == OnboardingTrack.SmsBrand && o.RooftopId == rooftopId && o.Step == OnboardingSteps.BusinessProfile);
        if (step is null)
        {
            step = new MessagingOnboarding
            {
                TenantId = tenantId, Track = OnboardingTrack.SmsBrand, RooftopId = rooftopId, Step = OnboardingSteps.BusinessProfile,
                Status = OnboardingStepStatus.InProgress, UpdatedByName = "test",
            };
            db.Add(step);
        }

        db.Add(new MessagingBusinessProfile
        {
            TenantId = tenantId, OnboardingId = step.Id, LegalName = legalName, PiiEncrypted = [1, 2, 3], EncryptionKeyId = "test-key",
        });
        await db.SaveChangesAsync();
    }

    private static MessageService Messages(ISmsProvider sms) =>
        CrmTestData.Messages(new FakeSettings(), new FixedTime(Daytime), sms, new NoEmail());

    private async Task<QueueResult> QueueAsync(Seeded s, MessagePurpose purpose)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        return await Messages(new RecordingSms()).QueueAsync(db,
            new SendMessageInput(s.CustomerId, s.A, ContactChannel.Sms, s.Phone, null, "Your vehicle is ready", null), purpose,
            new HashSet<Guid> { s.A }, Ct);
    }

    /// <summary>Queues a message row directly (bypassing the queue-time check), then sends it: the claim decides.</summary>
    private async Task<(SendOutcome Outcome, Message Message)> ClaimAsync(Seeded s, MessagePurpose purpose)
    {
        Guid messageId;
        string sender;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            sender = (await MessageService.SenderAddressAsync(db, s.A, ContactChannel.Sms, Ct))!;
            var conversationId = await Conversations.GetOrCreateAsync(db, s.CustomerId, ContactChannel.Sms, s.A, null, Daytime.AddMinutes(-1), Ct);
            var message = new Message
            {
                TenantId = s.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = sender, ToAddress = s.Phone,
                Body = "See you soon", DeliveryStatus = DeliveryStatus.Queued, SentAt = Daytime.AddMinutes(-1), Purpose = purpose,
            };
            db.Add(message);
            await db.SaveChangesAsync();
            messageId = message.Id;
        }

        SendOutcome outcome;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            outcome = await CrmTestData.Sender(new FakeSettings(), new FixedTime(Daytime), new RecordingSms(), new NoEmail()).SendAsync(db, messageId, Ct);
        await using var read = TenantScope.Create(Sql, s.TenantId);
        return (outcome, await read.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == messageId));
    }

    private static ContactConsent Consent(ConsentCapturedBy capturedBy, ConsentBasis basis = ConsentBasis.Written, string phone = "+15552223333") => new()
    {
        Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn, Source = "test",
        CapturedAt = Daytime.AddDays(-1), CreatedAt = Daytime.AddDays(-1), Basis = basis, EvidenceRef = "lead-raw:1", CapturedBy = capturedBy,
    };

    private static ConsentDecision Check(MessagePurpose purpose, ContactConsent consent, ThirdPartyConsentFacts? facts = null) =>
        ConsentPolicy.Check(ContactChannel.Sms, consent.ContactPoint, purpose, Daytime, QuietHoursWindow.Default,
            [TimeZoneInfo.FindSystemTimeZoneById(Eastern)], [consent], thirdParty: facts);

    // ---------------------------------------------------------------- backfill

    [Fact]
    public async Task Backfill_marks_lead_intake_consent_third_party()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Tpc");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        var adfRaw = Guid.NewGuid();
        var manualRaw = Guid.NewGuid();
        var missingRaw = Guid.NewGuid();

        // Rows as an older build wrote them: CapturedBy did not exist, so everything starts as the column default (Dealer).
        var rows = new (string Name, string Source, string? EvidenceRef, ConsentCapturedBy Expected)[]
        {
            ("adf lead", "lead:AutoTrader", $"lead-raw:{adfRaw}", ConsentCapturedBy.ThirdPartyLead),
            ("adf lead, raw payload gone", "lead:CarsDirect", $"lead-raw:{missingRaw}", ConsentCapturedBy.ThirdPartyLead),
            ("adf lead, no evidence", "lead:LeadHub", null, ConsentCapturedBy.ThirdPartyLead),
            ("web form", "lead:Website", $"form:{Guid.NewGuid()}", ConsentCapturedBy.Dealer),
            ("staff phone-up lead", "lead:Phone-up", $"lead-raw:{manualRaw}", ConsentCapturedBy.Dealer),
            ("inbound START", InboundMessageService.SmsKeywordSource, "sms:SM1", ConsentCapturedBy.Dealer),
            ("staff consent endpoint", "showroom", null, ConsentCapturedBy.Dealer),
            ("provider opt-out", MessageSender.ProviderOptOutSource, "21610;message:1", ConsentCapturedBy.Dealer),
        };
        var ids = new Dictionary<Guid, (string Name, ConsentCapturedBy Expected)>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            foreach (var (format, id) in new[] { ("adf", adfRaw), ("manual", manualRaw) })
                db.Add(new LeadRawPayload
                {
                    Id = id, TenantId = tenantId, RooftopId = a, Format = format, Source = format, Payload = "{}", ReceivedAt = Daytime.AddDays(-3),
                    DedupeKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), ProcessingStatus = LeadRawPayloadStatus.Processed,
                });
            foreach (var row in rows)
            {
                var consent = new ContactConsent
                {
                    TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
                    Source = row.Source, EvidenceRef = row.EvidenceRef, Basis = ConsentBasis.Verbal, CapturedAt = Daytime.AddDays(-2),
                    CapturedBy = ConsentCapturedBy.Dealer,
                };
                db.Add(consent);
                ids[consent.Id] = (row.Name, row.Expected);
            }

            await db.SaveChangesAsync();
        }

        // The migration's backfill statement, limited to this tenant (the admin login as the tenant: RLS applies to it too).
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
        {
            await Db.ExecAsync(admin, CrmConsentCapturedBy.BackfillSql(tenantId));
            // Deterministic: running it again changes nothing.
            await Db.ExecAsync(admin, CrmConsentCapturedBy.BackfillSql(tenantId));
        }

        await using var read = TenantScope.Create(Sql, tenantId);
        var stored = await read.Set<ContactConsent>().AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.CapturedBy);
        foreach (var (id, (name, expected)) in ids)
            Assert.True(expected == stored[id], $"{name}: expected {expected}, got {stored[id]}");
    }

    // ---------------------------------------------------------------- the rule

    [Fact]
    public async Task Third_party_consent_denied_for_automated_by_default()
    {
        // Pure: a written third-party opt-in, nothing else.
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsConsentThirdParty), Check(MessagePurpose.Automated, Consent(ConsentCapturedBy.ThirdPartyLead)));
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsConsentThirdParty), Check(MessagePurpose.Marketing, Consent(ConsentCapturedBy.ThirdPartyLead)));
        Assert.Equal(ConsentDecision.Allow, Check(MessagePurpose.Automated, Consent(ConsentCapturedBy.Dealer)));

        // At queue time and again at claim (Failed with a timeline note; no provider call).
        var s = await SeedAsync();
        var queued = await QueueAsync(s, MessagePurpose.Automated);
        Assert.Equal((QueueOutcome.Denied, ConsentPolicy.SmsConsentThirdParty), (queued.Outcome, queued.Reason));
        Assert.Equal(QueueOutcome.Denied, (await QueueAsync(s, MessagePurpose.Marketing)).Outcome);

        var (outcome, message) = await ClaimAsync(s, MessagePurpose.Automated);
        Assert.Equal((SendOutcome.Failed, DeliveryStatus.Failed, 0), (outcome, message.DeliveryStatus, message.SendAttempt));
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var note = await db.Set<Activity>().AsNoTracking().Where(x => x.CustomerId == s.CustomerId && x.Outcome == MessageService.FailedOutcome)
            .Select(x => x.Body).SingleAsync();
        Assert.Equal($"Sms message {message.Id} was not sent: {ConsentPolicy.SmsConsentThirdParty}.", note);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("entitlement")]
    [InlineData("allowlist")]
    [InlineData("evidence")]
    [InlineData("name")]
    public async Task Allowed_only_with_entitlement_allowlist_evidence_and_named_dealer(string removed)
    {
        var s = await SeedAsync(full: true, removed);
        var queued = await QueueAsync(s, MessagePurpose.Automated);
        var (outcome, message) = await ClaimAsync(s, MessagePurpose.Marketing);
        if (removed == "none")
        {
            Assert.Equal(QueueOutcome.Queued, queued.Outcome);
            Assert.Equal(SendOutcome.Sent, outcome);
            // R12: the claim records which kind of consent qualified the send (the kill switch counts these).
            Assert.Equal(ConsentCapturedBy.ThirdPartyLead, message.ConsentCapturedBy);
        }
        else
        {
            Assert.Equal((QueueOutcome.Denied, ConsentPolicy.SmsConsentThirdParty), (queued.Outcome, queued.Reason));
            Assert.Equal((SendOutcome.Failed, DeliveryStatus.Failed), (outcome, message.DeliveryStatus));
        }
    }

    [Fact]
    public async Task Rooftop_legal_name_qualifies_and_missing_name_fails()
    {
        var s = await SeedAsync();
        await GrantOverrideAsync(s.TenantId, CrmTestData.EntitledSince, null);
        await AllowlistAsync(s.TenantId, s.LeadSourceId);
        await EvidenceAsync(s.TenantId, s.ConsentId, s.LeadSourceId, "I agree that Zephyr Ford of Springfield may text me.", ip: null, certificate: "cert-0001");

        // No legal name configured anywhere: the rule fails (R12).
        Assert.Equal(QueueOutcome.Denied, (await QueueAsync(s, MessagePurpose.Automated)).Outcome);
        // The group's name is not in the text; the rooftop's own (separate-EIN) name is, case-insensitively.
        await LegalNameAsync(s.TenantId, null, GroupLegalName);
        Assert.Equal(QueueOutcome.Denied, (await QueueAsync(s, MessagePurpose.Automated)).Outcome);
        await LegalNameAsync(s.TenantId, s.A, "zephyr ford of springfield");
        Assert.Equal(QueueOutcome.Queued, (await QueueAsync(s, MessagePurpose.Automated)).Outcome);
    }

    [Fact]
    public void Conversational_unaffected_by_third_party_rule()
    {
        foreach (var basis in new[] { ConsentBasis.Written, ConsentBasis.Verbal })
        {
            var consent = Consent(ConsentCapturedBy.ThirdPartyLead, basis);
            Assert.Equal(ConsentDecision.Allow, Check(MessagePurpose.Conversational, consent));
            Assert.Equal(ConsentDecision.Allow, Check(MessagePurpose.Transactional, consent));
        }

        // Email is not touched by the rule either.
        var email = Consent(ConsentCapturedBy.ThirdPartyLead);
        email.Channel = ContactChannel.Email;
        email.ContactPoint = "pat@example.test";
        Assert.Equal(ConsentDecision.Allow, ConsentPolicy.Check(ContactChannel.Email, email.ContactPoint, MessagePurpose.Marketing, Daytime,
            QuietHoursWindow.Default, [TimeZoneInfo.FindSystemTimeZoneById(Eastern)], [email]));

        // The facts are consulted only for automated and marketing SMS: all four conditions, the name case-insensitively.
        var facts = new ThirdPartyConsentFacts(true, true, "I agree ZEPHYR MOTORS GROUP LLC may text me", true, [GroupLegalName]);
        Assert.True(facts.Qualifies);
        Assert.Equal(ConsentDecision.Allow, Check(MessagePurpose.Automated, Consent(ConsentCapturedBy.ThirdPartyLead), facts));
        Assert.False((facts with { EntitlementEffective = false }).Qualifies);
        Assert.False((facts with { SourceAllowlisted = false }).Qualifies);
        Assert.False((facts with { DisclosureText = null }).Qualifies);
        Assert.False((facts with { HasIpOrCertificate = false }).Qualifies);
        Assert.False((facts with { LegalNames = [] }).Qualifies);
        Assert.False((facts with { LegalNames = ["  "] }).Qualifies);
        // Fix round 1 (I3): a third-party opt-in without proof (Verbal) is refused as third-party consent (spec 7.7), not as unwritten.
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsConsentThirdParty),
            Check(MessagePurpose.Automated, Consent(ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Verbal)));
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsConsentThirdParty),
            Check(MessagePurpose.Marketing, Consent(ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Verbal), facts with { HasIpOrCertificate = false }));
        // Only once the override qualifies does the written-basis rule speak (a verbal dealer opt-in fails it as before).
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsRequiresWrittenConsent),
            Check(MessagePurpose.Automated, Consent(ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Verbal), facts));
        Assert.Equal(new ConsentDecision.Denied(ConsentPolicy.SmsRequiresWrittenConsent),
            Check(MessagePurpose.Automated, Consent(ConsentCapturedBy.Dealer, ConsentBasis.Verbal)));
    }

    [Fact]
    public async Task Conversational_claim_records_no_consent_kind()
    {
        var s = await SeedAsync();
        var (outcome, message) = await ClaimAsync(s, MessagePurpose.Conversational);
        Assert.Equal(SendOutcome.Sent, outcome);
        Assert.Null(message.ConsentCapturedBy);
    }

    // ---------------------------------------------------------------- writers and evidence

    [Fact]
    public async Task Evidence_requires_ip_or_certificate()
    {
        var s = await SeedAsync();
        // Neither: refused by the CHECK constraint.
        await Assert.ThrowsAsync<DbUpdateException>(() => EvidenceAsync(s.TenantId, s.ConsentId, s.LeadSourceId, "I agree", ip: null, certificate: null));
        // A certificate alone is proof; so is an IP alone (another consent: one evidence row per consent).
        await EvidenceAsync(s.TenantId, s.ConsentId, s.LeadSourceId, "I agree", ip: null, certificate: "cert-0002");
        await Assert.ThrowsAsync<DbUpdateException>(() => EvidenceAsync(s.TenantId, s.ConsentId, s.LeadSourceId, "I agree again"));

        // Write-once (R12): dp_app may not change it.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var row = await db.Set<ConsentEvidence>().SingleAsync(e => e.ConsentId == s.ConsentId);
            row.DisclosureText = "changed";
            await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task Adf_consent_extension_writes_third_party_consent_and_evidence()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Tpc");
        var withProof = await ProcessAdfAsync(tenantId, a, """
            <consent><disclosure>By submitting I agree Zephyr Motors Group LLC may text me.</disclosure>
            <ipaddress>203.0.113.9</ipaddress><certificate>cert-0003</certificate><date>2026-01-06T10:00:00Z</date></consent>
            """);
        Assert.NotNull(withProof.Consent);
        Assert.Equal((ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Written, ConsentStatus.OptIn),
            (withProof.Consent!.CapturedBy, withProof.Consent.Basis, withProof.Consent.Status));
        var evidence = Assert.Single(withProof.Evidence);
        Assert.Equal(("By submitting I agree Zephyr Motors Group LLC may text me.", "203.0.113.9", "cert-0003"),
            (evidence.DisclosureText, evidence.IpAddress, evidence.CertificateRef));
        Assert.Equal(withProof.LeadSourceId, evidence.LeadSourceId);
        // The consent's own date (a past instant: a claim later than now is capped at now).
        Assert.Equal(new DateTime(2026, 1, 6, 10, 0, 0, DateTimeKind.Utc), evidence.CapturedAt);
        Assert.Equal(evidence.CapturedAt, withProof.Consent.CapturedAt);

        // The disclosure in a tagged comments line, no IP or certificate: consent (relayed, so Verbal) but no evidence: stays ineligible.
        var noProof = await ProcessAdfAsync(tenantId, a, "", comments: "Call after 5pm.\nTCPA: I agree Zephyr Motors Group LLC may text me.");
        Assert.Equal((ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Verbal), (noProof.Consent!.CapturedBy, noProof.Consent.Basis));
        Assert.Empty(noProof.Evidence);

        // No consent fields at all: no consent row, as before.
        Assert.Null((await ProcessAdfAsync(tenantId, a, "")).Consent);

        // Final fix wave (F11): proof only on the authenticated (tokened ADF HTTP) route. The same full proof by email-ADF: relayed (Verbal),
        // no evidence, so ineligible.
        const string fullProof = """
            <consent><disclosure>By submitting I agree Zephyr Motors Group LLC may text me.</disclosure>
            <ipaddress>203.0.113.9</ipaddress><certificate>cert-0004</certificate></consent>
            """;
        var byEmail = await ProcessAdfAsync(tenantId, a, fullProof, source: "adf-email");
        Assert.Equal((ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Verbal), (byEmail.Consent!.CapturedBy, byEmail.Consent.Basis));
        Assert.Empty(byEmail.Evidence);
        // And the disclosure must come from the structured element: a comments line with a structured IP and certificate carries no proof.
        var fromComments = await ProcessAdfAsync(tenantId, a, "<consent><ipaddress>203.0.113.9</ipaddress><certificate>cert-0005</certificate></consent>",
            comments: "TCPA: I agree Zephyr Motors Group LLC may text me.");
        Assert.Equal((ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Verbal), (fromComments.Consent!.CapturedBy, fromComments.Consent.Basis));
        Assert.Empty(fromComments.Evidence);

        // Fix round 1 (M4): an email-ADF reprocessed and stored as format "email" is third-party too (the backfill's deny-list).
        var reprocessed = await ProcessAdfAsync(tenantId, a, "", comments: "TCPA: I agree Zephyr Motors Group LLC may text me.", format: "email");
        Assert.Equal(ConsentCapturedBy.ThirdPartyLead, reprocessed.Consent!.CapturedBy);

        // A manual (staff) lead's consent is Dealer.
        var phone = FictionalPhone();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var lead = new LeadReceived(LeadReceived.CurrentVersion, Guid.Empty, a, "Phone-up", LeadSourceCategory.Phone, LeadType.Sales, null,
                new LeadPerson("Sam", "Quill", null, phone, null), null, null, null, null,
                new LeadConsent(ContactChannel.Sms, phone, "Customer agreed to texts", Daytime.AddDays(-1)));
            var accepted = await new LeadIntake(TimeProvider.System).AcceptAsync(db,
                new IntakeInput(a, "manual", "manual", Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()), lead, null, null), IntakeOptions.Manual, Ct);
            await Processor().ProcessAsync(db, accepted.Lead!, Ct);
        }

        await using var read = TenantScope.Create(Sql, tenantId);
        Assert.Equal(ConsentCapturedBy.Dealer, (await read.Set<ContactConsent>().AsNoTracking().SingleAsync(c => c.ContactPoint == phone)).CapturedBy);
    }

    private static LeadProcessor Processor() =>
        new(new CustomerService(TimeProvider.System), new LeadRouter(), new EnrollmentService(TimeProvider.System, NullLogger<EnrollmentService>.Instance),
            new FakeSettings(), TimeProvider.System, NullLogger<LeadProcessor>.Instance);

    private sealed record AdfOutcome(ContactConsent? Consent, List<ConsentEvidence> Evidence, Guid LeadSourceId);

    private async Task<AdfOutcome> ProcessAdfAsync(
        Guid tenantId, Guid rooftopId, string consentXml, string comments = "Interested.", string? phone = null, string format = "adf", string source = "adf-http")
    {
        phone ??= FictionalPhone();
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <adf><prospect><id source="LeadHub">{Guid.NewGuid()}</id><requestdate>2026-01-05T10:00:00Z</requestdate>
            <customer><contact><name part="first">Jordan</name><name part="last">Sample</name><phone type="voice">{phone}</phone></contact>
            <comments>{comments}</comments>{consentXml}</customer>
            <provider><name>LeadHub</name></provider></prospect></adf>
            """;
        var bytes = Encoding.UTF8.GetBytes(xml);
        var parsed = Assert.IsType<AdfParseResult.Ok>(AdfParser.Parse(new MemoryStream(bytes)));
        Guid leadId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var accepted = await new LeadIntake(TimeProvider.System).AcceptAsync(db,
                new IntakeInput(rooftopId, format, source, bytes, parsed.Lead.ToLeadReceived(Guid.Empty, rooftopId), null, parsed.Lead.ProviderLeadId),
                IntakeOptions.Manual, Ct);
            leadId = (await Processor().ProcessAsync(db, accepted.Lead!, Ct)).LeadId;
        }

        await using var read = TenantScope.Create(Sql, tenantId);
        var sourceId = await read.Set<Lead>().Where(l => l.Id == leadId).Select(l => l.LeadSourceId).SingleAsync();
        // The point's latest row (a dealer row may precede it: user decision 4).
        var consent = await ConsentQueries.LatestPerContactPoint(read.Set<ContactConsent>().Where(c => c.Channel == ContactChannel.Sms && c.ContactPoint == phone))
            .AsNoTracking().SingleOrDefaultAsync();
        var evidence = consent is null ? [] : await read.Set<ConsentEvidence>().AsNoTracking().Where(e => e.ConsentId == consent.Id).ToListAsync();
        return new AdfOutcome(consent, evidence, sourceId);
    }

    [Fact]
    public async Task Every_consent_writer_sets_captured_by()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "Tpc");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        var customers = new CustomerService(TimeProvider.System);
        await using var db = TenantScope.Create(Sql, tenantId);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var recorded = await customers.RecordConsentAsync(db, customerId, ContactChannel.Sms, phone, ConsentStatus.OptIn, ConsentBasis.Verbal, "showroom",
                null, ConsentCapturedBy.Dealer, Ct);
            Assert.Empty(recorded.Errors);
            customers.RecordPointConsent(db, customerId, ContactChannel.Sms, phone, ConsentStatus.OptOut, ConsentBasis.InboundInitiated,
                InboundMessageService.SmsKeywordSource, "sms:SMx", ConsentCapturedBy.Dealer);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        // A third-party opt-in never overrides the customer's opt-out, even written with evidence.
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var refused = await customers.RecordConsentAsync(db, customerId, ContactChannel.Sms, phone, ConsentStatus.OptIn, ConsentBasis.Written, "lead:LeadHub",
                "lead-raw:2", ConsentCapturedBy.ThirdPartyLead, Ct);
            Assert.Equal(CustomerService.OptedOutRefusal, refused.Refused);
        }

        Assert.All(await db.Set<ContactConsent>().AsNoTracking().Where(c => c.ContactPoint == phone).ToListAsync(),
            c => Assert.Equal(ConsentCapturedBy.Dealer, c.CapturedBy));
    }

    // ---------------------------------------------------------------- kill switch

    /// <summary>Third-party (or dealer) consent sends at rooftop A to fresh numbers, <paramref name="hoursAgo"/> before <see cref="Daytime"/>.</summary>
    private async Task<List<(Guid MessageId, string Phone)>> SendsAsync(
        Seeded s, int count, DeliveryStatus status = DeliveryStatus.Sent, string? failureCode = null, double hoursAgo = 24,
        ConsentCapturedBy capturedBy = ConsentCapturedBy.ThirdPartyLead)
    {
        var sent = new List<(Guid, string)>();
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var sender = (await MessageService.SenderAddressAsync(db, s.A, ContactChannel.Sms, Ct))!;
        var conversationId = await Conversations.GetOrCreateAsync(db, s.CustomerId, ContactChannel.Sms, s.A, null, Daytime.AddDays(-40), Ct);
        for (var i = 0; i < count; i++)
        {
            var phone = FictionalPhone();
            var message = new Message
            {
                TenantId = s.TenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = sender, ToAddress = phone, Body = "Hi",
                DeliveryStatus = status, SentAt = Daytime.AddHours(-hoursAgo), SendingStartedAt = Daytime.AddHours(-hoursAgo), Purpose = MessagePurpose.Automated, SendAttempt = 1,
                ConsentCapturedBy = capturedBy, ProviderFailureCode = failureCode,
            };
            db.Add(message);
            sent.Add((message.Id, phone));
        }

        await db.SaveChangesAsync();
        return sent;
    }

    private async Task OptOutAsync(Guid tenantId, string phone, DateTime at, string source = InboundMessageService.SmsKeywordSource)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptOut, Source = source, CapturedAt = at,
            Basis = ConsentBasis.InboundInitiated, EvidenceRef = "sms:" + Guid.NewGuid().ToString("N")[..8], CapturedBy = ConsentCapturedBy.Dealer,
        });
        await db.SaveChangesAsync();
    }

    private ThirdPartyConsentKillSwitchJobHandler KillSwitch(DateTime? now = null) =>
        new(new EntitlementService(_ => throw new InvalidOperationException("unused"), new FixedTime(now ?? Daytime)),
            new KillSwitchContexts(t => TenantScope.Create(Sql, t, connectionString: Sql.KillSwitchConnectionString)),
            new EnrollmentService(new FixedTime(now ?? Daytime), NullLogger<EnrollmentService>.Instance), new ThirdPartyConsentOptions(),
            new FixedTime(now ?? Daytime), NullLogger<ThirdPartyConsentKillSwitchJobHandler>.Instance);

    /// <summary>Runs the job as the scheduler host does: one transaction on a dp_app context, saved and committed after the handler.</summary>
    private async Task RunKillSwitchAsync(Guid tenantId, ThirdPartyConsentKillSwitchJobHandler? handler = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await (handler ?? KillSwitch()).HandleAsync(
            new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.ThirdPartyConsentCheckJob, tenantId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task<string> EffectiveAsync(Guid tenantId, DateTime at, Guid? rooftopId = null)
    {
        var entitlements = new EntitlementService(t => TenantScope.Create(Sql, t), TimeProvider.System);
        return await entitlements.GetAsync(tenantId, rooftopId, EntitlementKeys.SmsAllowThirdPartyLeadConsent, at, Ct);
    }

    private async Task<List<TenantEntitlement>> OverridesAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<TenantEntitlement>().AsNoTracking().Where(e => e.Key == EntitlementKeys.SmsAllowThirdPartyLeadConsent)
            .OrderBy(e => e.EffectiveFrom).ToListAsync();
    }

    private async Task<DateTime?> NextCheckAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(admin,
            "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @t AND CompletedAt IS NULL",
            ("@t", tenantId), ("@k", CrmEvents.ThirdPartyConsentCheckJob));
        return rows.Count == 0 ? null : DateTime.SpecifyKind((DateTime)rows[0][0]!, DateTimeKind.Utc);
    }

    private async Task<List<AuditLog>> AuditAsync(Guid tenantId, string? action = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<AuditLog>().AsNoTracking().Where(x => action == null || x.Action == action).OrderBy(x => x.At).ToListAsync();
    }

    /// <summary>A lead of <paramref name="customerId"/> Active in a process whose next automated step is an SMS.</summary>
    private async Task<Guid> EnrollAsync(Seeded s, Guid customerId)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var process = new SalesProcess { Id = Guid.NewGuid(), TenantId = s.TenantId, Name = "Cadence " + Guid.NewGuid().ToString("N")[..6] };
        var step = new SalesProcessStep { Id = Guid.NewGuid(), TenantId = s.TenantId, SalesProcessId = process.Id, Sequence = 1, StepType = TaskType.Sms, AutoSend = true, OffsetMinutes = 60 };
        var lead = new Lead
        {
            Id = Guid.NewGuid(), TenantId = s.TenantId, RooftopId = s.A, CustomerId = customerId, LeadSourceId = s.LeadSourceId, Type = LeadType.Sales, Status = LeadStatus.New,
            ReceivedAt = Daytime.AddDays(-3),
        };
        var enrollment = new ProcessEnrollment
        {
            TenantId = s.TenantId, SalesProcessId = process.Id, LeadId = lead.Id, CurrentStepId = step.Id, CurrentStepDueAt = Daytime.AddHours(1),
            Status = EnrollmentStatus.Active, EnrolledAt = Daytime.AddDays(-3),
        };
        db.AddRange(process, step, lead, enrollment);
        await db.SaveChangesAsync();
        return enrollment.Id;
    }

    private async Task<ProcessEnrollment> EnrollmentAsync(Guid tenantId, Guid id)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<ProcessEnrollment>().AsNoTracking().SingleAsync(e => e.Id == id);
    }

    [Fact]
    public async Task Kill_switch_ends_entitlement_above_threshold()
    {
        var s = await SeedAsync(full: true);
        // The current period ends in 5 days and a later one is already booked: both must end, so the later one cannot re-enable it.
        var tenantRows = await OverridesAsync(s.TenantId);
        await using (var ops = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.PlatformConnectionString))
        {
            var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, Assert.Single(tenantRows).Id, Daytime.AddDays(5), "renewal", Ct));
        }

        await GrantOverrideAsync(s.TenantId, Daytime.AddDays(5), null);
        var rooftopFuture = await GrantOverrideAsync(s.TenantId, Daytime.AddDays(20), null, s.A);

        // A third-party-only contact enrolled in an SMS cadence, and one who also gave the dealer written consent.
        var thirdPartyOnly = await EnrollAsync(s, s.CustomerId);
        var dealerPhone = FictionalPhone();
        var dealerCustomer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Dee", "Ler", [], [dealerPhone]);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = s.TenantId, CustomerId = dealerCustomer, Channel = ContactChannel.Sms, ContactPoint = dealerPhone, Status = ConsentStatus.OptIn,
                Source = "web", CapturedAt = Daytime.AddDays(-5), Basis = ConsentBasis.Written, EvidenceRef = "form:1", CapturedBy = ConsentCapturedBy.Dealer,
            });
            await db.SaveChangesAsync();
        }

        var dealerEnrolled = await EnrollAsync(s, dealerCustomer);

        // 50 third-party sends in the window (plus dealer-consent sends and an old one, which do not count); one STOP after its send:
        // 1/50 = 2% is not above the 2% threshold.
        var sends = await SendsAsync(s, 50);
        await SendsAsync(s, 20, capturedBy: ConsentCapturedBy.Dealer);
        var old = await SendsAsync(s, 5, hoursAgo: 24 * 31);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));
        // Opt-outs that do not count: before the send, by a dealer-consent recipient, outside the window, or by staff on the customer's word.
        await OptOutAsync(s.TenantId, sends[1].Phone, Daytime.AddHours(-30));
        await OptOutAsync(s.TenantId, old[0].Phone, Daytime.AddDays(-30.5));
        await OptOutAsync(s.TenantId, sends[2].Phone, Daytime.AddHours(-1), source: "staff-recorded");

        await RunKillSwitchAsync(s.TenantId);
        Assert.Equal("true", await EffectiveAsync(s.TenantId, Daytime));
        Assert.Equal(Daytime.AddDays(1), await NextCheckAsync(s.TenantId));
        Assert.Empty(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));

        // A second STOP (a provider-reported opt-out): 2/50 = 4% → the override ends now, every period.
        await OptOutAsync(s.TenantId, sends[3].Phone, Daytime.AddHours(-2), source: MessageSender.ProviderOptOutSource);
        await RunKillSwitchAsync(s.TenantId);

        var rows = await OverridesAsync(s.TenantId);
        Assert.Equal(3, rows.Count);
        Assert.Equal(Daytime, rows[0].EffectiveTo);
        Assert.Equal(rows[1].EffectiveFrom, rows[1].EffectiveTo);
        Assert.Equal(rows[2].EffectiveFrom, rows[2].EffectiveTo);
        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime));
        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime.AddDays(10)));
        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime.AddDays(30), s.A));
        Assert.Contains(rows, r => r.Id == rooftopFuture);

        // Audited as the system with the fixed reason, plus one ops alert (ids and rates only) and one event.
        var audit = await AuditAsync(s.TenantId);
        var ends = audit.Where(x => x.EntityType == nameof(TenantEntitlement) && x.Action == "Update" && x.ActorTier == "System").ToList();
        Assert.Equal(3, ends.Count);
        Assert.Equal(rows.Select(r => r.Id).Order(), ends.Select(x => x.EntityId).Order());
        Assert.All(ends, x => Assert.Equal(ThirdPartyConsentKillSwitchJobHandler.KillSwitchReason, x.Reason));
        var alert = Assert.Single(audit, x => x.Action == ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction);
        using (var json = JsonDocument.Parse(alert.AfterJson!))
        {
            Assert.Equal(50, json.RootElement.GetProperty("sends").GetInt32());
            Assert.Equal(2, json.RootElement.GetProperty("optOuts").GetInt32());
            Assert.Equal(0, json.RootElement.GetProperty("complaints").GetInt32());
        }

        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(m => m.RoutingKey == CrmEvents.ThirdPartyConsentDisabled));

        // Enrollments resting only on third-party consent are paused with the reason; the dealer-consent one runs on.
        var paused = await EnrollmentAsync(s.TenantId, thirdPartyOnly);
        Assert.Equal((EnrollmentStatus.Paused, ThirdPartyConsentKillSwitchJobHandler.PauseReason), (paused.Status, paused.StopReason));
        Assert.Equal(EnrollmentStatus.Active, (await EnrollmentAsync(s.TenantId, dealerEnrolled)).Status);

        // Nothing left to check: no next run; a later run is a no-op.
        Assert.Null(await NextCheckAsync(s.TenantId));
        await RunKillSwitchAsync(s.TenantId);
        Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
    }

    [Fact]
    public async Task Kill_switch_trips_on_complaints_and_ignores_zero_sends()
    {
        var s = await SeedAsync(full: true);

        // Zero sends: nothing happens, the next check is booked.
        await RunKillSwitchAsync(s.TenantId);
        Assert.Equal("true", await EffectiveAsync(s.TenantId, Daytime));
        Assert.Equal(Daytime.AddDays(1), await NextCheckAsync(s.TenantId));

        // 99 delivered + 1 carrier-filtered (30007): 1/100 = 1% complaints > 0.3%. Another failure code is not a complaint.
        await SendsAsync(s, 99);
        await SendsAsync(s, 1, DeliveryStatus.Failed, failureCode: "30007");
        await SendsAsync(s, 3, DeliveryStatus.Failed, failureCode: "30003");
        await RunKillSwitchAsync(s.TenantId);

        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime));
        var alert = Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
        using var json = JsonDocument.Parse(alert.AfterJson!);
        Assert.Equal(100, json.RootElement.GetProperty("sends").GetInt32());
        Assert.Equal(1, json.RootElement.GetProperty("complaints").GetInt32());
    }

    [Fact]
    public async Task Kill_switch_retries_after_concurrent_edit()
    {
        var s = await SeedAsync(full: true);
        var sends = await SendsAsync(s, 10);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));
        var id = Assert.Single(await OverridesAsync(s.TenantId)).Id;

        // An operator shortens the entitlement between the kill switch's read and its write, once: the write fails its precondition, the
        // kill switch reloads and ends it anyway.
        var handler = KillSwitch();
        var edits = 0;
        handler.BeforeEnd = async attempt =>
        {
            if (edits++ > 0)
                return;
            await using var ops = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.PlatformConnectionString);
            var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, id, Daytime.AddDays(3), "operator edit", Ct));
        };
        await RunKillSwitchAsync(s.TenantId, handler);

        Assert.True(edits >= 2);
        Assert.Equal(Daytime, Assert.Single(await OverridesAsync(s.TenantId)).EffectiveTo);
        Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));

        // Bounded: an edit on every attempt makes the run fail (the scheduler retries the job later) and writes no alert.
        var t = await SeedAsync(full: true);
        var more = await SendsAsync(t, 10);
        await OptOutAsync(t.TenantId, more[0].Phone, Daytime.AddHours(-1));
        var tid = Assert.Single(await OverridesAsync(t.TenantId)).Id;
        var stubborn = KillSwitch();
        var day = 10;
        stubborn.BeforeEnd = async _ =>
        {
            await using var ops = TenantScope.Create(Sql, t.TenantId, connectionString: Sql.PlatformConnectionString);
            var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, tid, Daytime.AddDays(day--), "operator edit", Ct));
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunKillSwitchAsync(t.TenantId, stubborn));
        Assert.Equal("true", await EffectiveAsync(t.TenantId, Daytime));
        Assert.Empty(await AuditAsync(t.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
        // Final fix wave (F9): the failing run booked its next one first, on its own connection: the job never runs out of attempts.
        Assert.Equal(Daytime + ThirdPartyConsentKillSwitchJobHandler.RetryAfterFailedTrip, await NextCheckAsync(t.TenantId));
    }

    /// <summary>Final fix wave (F9): a kill switch login that cannot end an entitlement raises the operators' alert on every run and books the next one.</summary>
    [Fact]
    public async Task Kill_switch_alerts_when_its_login_cannot_end_entitlements()
    {
        var s = await SeedAsync(full: true);
        var sends = await SendsAsync(s, 10);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));
        // The dp_app login instead of dp_killswitch: no UPDATE of an entitlement's end.
        var crippled = new ThirdPartyConsentKillSwitchJobHandler(
            new EntitlementService(_ => throw new InvalidOperationException("unused"), new FixedTime(Daytime)),
            new KillSwitchContexts(t => TenantScope.Create(Sql, t)),
            new EnrollmentService(new FixedTime(Daytime), NullLogger<EnrollmentService>.Instance), new ThirdPartyConsentOptions(),
            new FixedTime(Daytime), NullLogger<ThirdPartyConsentKillSwitchJobHandler>.Instance);
        await RunKillSwitchAsync(s.TenantId, crippled);

        Assert.Equal("true", await EffectiveAsync(s.TenantId, Daytime));
        var alert = Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.UnavailableAuditAction));
        Assert.Equal(nameof(TenantEntitlement), alert.EntityType);
        Assert.Empty(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
        Assert.Equal(Daytime.AddDays(1), await NextCheckAsync(s.TenantId));

        // A connection that cannot even open: the same.
        var unreachable = new ThirdPartyConsentKillSwitchJobHandler(
            new EntitlementService(_ => throw new InvalidOperationException("unused"), new FixedTime(Daytime)),
            new KillSwitchContexts(_ => throw new InvalidOperationException("Connection string 'KillSwitch' is not configured.")),
            new EnrollmentService(new FixedTime(Daytime), NullLogger<EnrollmentService>.Instance), new ThirdPartyConsentOptions(),
            new FixedTime(Daytime), NullLogger<ThirdPartyConsentKillSwitchJobHandler>.Instance);
        await RunKillSwitchAsync(s.TenantId, unreachable);
        Assert.Equal(2, (await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.UnavailableAuditAction)).Count);
        Assert.True(await ThirdPartyConsentKillSwitchJobHandler.CanEndEntitlementsAsync(
            new KillSwitchContexts(t => TenantScope.Create(Sql, t, connectionString: Sql.KillSwitchConnectionString)), s.TenantId, Ct));
    }

    /// <summary>Final fix wave (F10): a send the provider refused at once is counted at its claim time, not at its (older) queue time.</summary>
    [Fact]
    public async Task Kill_switch_counts_a_synchronous_refusal_by_its_claim_time()
    {
        var s = await SeedAsync(full: true);
        await SendsAsync(s, 99);
        var refused = await SendsAsync(s, 1, DeliveryStatus.Failed, failureCode: DealerPlatform.Crm.Messaging.Twilio.TwilioSmsProvider.OptedOutCode);
        // Queued 40 days ago (a deferred cadence step), claimed and refused (21610) yesterday: SentAt is still the queue time.
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.TenantId))
            await Db.ExecAsync(admin, "UPDATE crm.Message SET SentAt = @q, SendingStartedAt = @c WHERE Id = @m",
                ("@q", Daytime.AddDays(-40)), ("@c", Daytime.AddDays(-1)), ("@m", refused[0].MessageId));
        await RunKillSwitchAsync(s.TenantId);

        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime));
        using var json = JsonDocument.Parse(Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction)).AfterJson!);
        Assert.Equal(100, json.RootElement.GetProperty("sends").GetInt32());
        Assert.Equal(1, json.RootElement.GetProperty("complaints").GetInt32());
    }

    /// <summary>Final fix wave (T10): a trip that finds nothing left to end (ended meanwhile) writes no alert, no event and pauses nothing.</summary>
    [Fact]
    public async Task Kill_switch_trip_with_nothing_left_to_end_writes_no_alert()
    {
        var s = await SeedAsync(full: true);
        var current = Assert.Single(await OverridesAsync(s.TenantId)).Id;
        var sends = await SendsAsync(s, 10);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));
        var handler = KillSwitch();
        var edited = false;
        handler.BeforeEnd = async _ =>
        {
            if (edited)
                return;
            edited = true;
            await using var ops = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.PlatformConnectionString);
            var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, current, Daytime.AddMinutes(-1), "operator edit", Ct));
        };
        await RunKillSwitchAsync(s.TenantId, handler);

        Assert.Empty(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(0, await db.Set<OutboxMessage>().CountAsync(m => m.RoutingKey == CrmEvents.ThirdPartyConsentDisabled));
        Assert.Null(await NextCheckAsync(s.TenantId));
    }

    [Fact]
    public async Task Kill_switch_no_ops_without_the_entitlement()
    {
        var s = await SeedAsync();
        var sends = await SendsAsync(s, 10);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));
        await RunKillSwitchAsync(s.TenantId);
        Assert.Null(await NextCheckAsync(s.TenantId));
        Assert.Empty(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
    }

    // ---------------------------------------------------------------- ops endpoints

    private static HttpRequestMessage Request(HttpMethod method, string path, object? body = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return request;
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> SendAsync(HttpClient client, HttpRequestMessage request, HttpStatusCode expected)
    {
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{request.Method} {request.RequestUri}: expected {(int)expected}, got {(int)response.StatusCode}: {text}");
        return (response, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Ops_allowlist_endpoints_and_grant_schedules_the_check()
    {
        var s = await SeedAsync();
        await using var api = new ApiFactory(platform);
        var op = await OperatorSignIn.CreateAsync(api.Services, api.NewClient, api.Time);
        var path = $"/ops/tenants/{s.TenantId}/third-party-consent-sources";

        // Validation, unknown source, add, duplicate, list.
        await SendAsync(op.Client, Request(HttpMethod.Post, path, new { leadSourceId = s.LeadSourceId }), HttpStatusCode.BadRequest);
        await SendAsync(op.Client, Request(HttpMethod.Post, path, new { leadSourceId = Guid.NewGuid(), reason = "contract C-1" }), HttpStatusCode.BadRequest);
        var (created, row) = await SendAsync(op.Client, Request(HttpMethod.Post, path, new { leadSourceId = s.LeadSourceId, reason = "contract C-1" }),
            HttpStatusCode.Created);
        Assert.Equal(s.LeadSourceId, row.GetProperty("leadSourceId").GetGuid());
        Assert.Equal(op.AccountId.ToString(), row.GetProperty("approvedBy").GetString());
        await SendAsync(op.Client, Request(HttpMethod.Post, path, new { leadSourceId = s.LeadSourceId, reason = "again" }), HttpStatusCode.Conflict);
        var (_, list) = await SendAsync(op.Client, Request(HttpMethod.Get, path), HttpStatusCode.OK);
        Assert.Equal(s.LeadSourceId, Assert.Single(list.EnumerateArray()).GetProperty("leadSourceId").GetGuid());
        await SendAsync(api.NewClient(), Request(HttpMethod.Get, path), HttpStatusCode.Unauthorized);
        await SendAsync(op.Client, Request(HttpMethod.Get, $"/ops/tenants/{Guid.NewGuid()}/third-party-consent-sources"), HttpStatusCode.NotFound);

        // The addition is audited as the operator, with the reason.
        var insert = Assert.Single(await AuditAsync(s.TenantId), x => x.EntityType == nameof(ThirdPartyConsentSource) && x.Action == "Insert");
        Assert.Equal(("Operator", "contract C-1"), (insert.ActorTier, insert.Reason));

        // Granting the override through the ops endpoint schedules the daily check (now: the period started in the past).
        Assert.Null(await NextCheckAsync(s.TenantId));
        await SendAsync(op.Client, Request(HttpMethod.Post, $"/ops/tenants/{s.TenantId}/entitlements", new
        {
            key = EntitlementKeys.SmsAllowThirdPartyLeadConsent, value = "true", effectiveFrom = CrmTestData.EntitledSince, contractRef = "C-1",
            reason = "indemnity acknowledged",
        }), HttpStatusCode.Created);
        Assert.NotNull(await NextCheckAsync(s.TenantId));
        // Final fix wave (F8): granting a later period (a rooftop's, starting in 60 days) while one is current never pushes the tenant's check out.
        var apiNow = api.Time.GetUtcNow().UtcDateTime;
        await SendAsync(op.Client, Request(HttpMethod.Post, $"/ops/tenants/{s.TenantId}/entitlements", new
        {
            key = EntitlementKeys.SmsAllowThirdPartyLeadConsent, rooftopId = s.A, value = "true", effectiveFrom = apiNow.AddDays(60), contractRef = "C-2",
            reason = "renewal booked",
        }), HttpStatusCode.Created);
        Assert.InRange((await NextCheckAsync(s.TenantId))!.Value, apiNow.AddMinutes(-1), apiNow.AddDays(1));

        // Removal needs If-Match (428 without, 412 stale); then the source is gone and future sends on its consent are denied.
        var etag = created.Headers.ETag!.Tag;
        await SendAsync(op.Client, Request(HttpMethod.Delete, $"{path}/{s.LeadSourceId}?reason=contract%20ended"), HttpStatusCode.PreconditionRequired);
        await SendAsync(op.Client, Request(HttpMethod.Delete, $"{path}/{s.LeadSourceId}", ifMatch: etag), HttpStatusCode.BadRequest);
        await SendAsync(op.Client, Request(HttpMethod.Delete, $"{path}/{s.LeadSourceId}?reason=x", ifMatch: "\"AAAAAAAAAAA=\""), HttpStatusCode.PreconditionFailed);
        await EvidenceAsync(s.TenantId, s.ConsentId, s.LeadSourceId, $"I agree that {GroupLegalName} may text me.");
        await LegalNameAsync(s.TenantId, null, GroupLegalName);
        Assert.Equal(QueueOutcome.Queued, (await QueueAsync(s, MessagePurpose.Automated)).Outcome);
        await SendAsync(op.Client, Request(HttpMethod.Delete, $"{path}/{s.LeadSourceId}?reason=contract%20ended", ifMatch: etag), HttpStatusCode.NoContent);
        var (_, missing) = await SendAsync(op.Client, Request(HttpMethod.Delete, $"{path}/{s.LeadSourceId}?reason=again", ifMatch: etag), HttpStatusCode.NotFound);
        Assert.Contains(s.LeadSourceId.ToString(), missing.GetRawText(), StringComparison.Ordinal);
        Assert.Empty((await SendAsync(op.Client, Request(HttpMethod.Get, path), HttpStatusCode.OK)).Body.EnumerateArray());
        Assert.Equal(QueueOutcome.Denied, (await QueueAsync(s, MessagePurpose.Automated)).Outcome);
        var delete = Assert.Single(await AuditAsync(s.TenantId), x => x.EntityType == nameof(ThirdPartyConsentSource) && x.Action == "Delete");
        Assert.Equal(("Operator", "contract ended"), (delete.ActorTier, delete.Reason));

        // dp_app may read the allowlist but never write it.
        await using var app = TenantScope.Create(Sql, s.TenantId);
        app.Add(new ThirdPartyConsentSource { TenantId = s.TenantId, LeadSourceId = s.LeadSourceId, ApprovedAt = Daytime, ApprovedBy = "x", Reason = "x" });
        await Assert.ThrowsAsync<DbUpdateException>(() => app.SaveChangesAsync());
    }

    // ---------------------------------------------------------------- fix round 1

    [Fact]
    public async Task Adf_disclosure_does_not_downgrade_a_dealer_written_optin()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Tpc");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", FictionalPhone(), "crm");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample", [], [phone]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new ContactConsent
            {
                TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
                Source = "web", CapturedAt = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
                CapturedBy = ConsentCapturedBy.Dealer,
            });
            await db.SaveChangesAsync();
        }

        // A later ADF lead with a disclosure and proof for the same number: its third-party opt-in would be newer, so it is not written.
        var outcome = await ProcessAdfAsync(tenantId, a, """
            <consent><disclosure>I agree a dealer may text me.</disclosure><ipaddress>203.0.113.10</ipaddress><date>2026-01-06T10:00:00Z</date></consent>
            """, phone: phone);
        Assert.Equal(ConsentCapturedBy.Dealer, outcome.Consent!.CapturedBy);
        Assert.Empty(outcome.Evidence);
        await using (var read = TenantScope.Create(Sql, tenantId))
        {
            Assert.Equal(1, await read.Set<ContactConsent>().CountAsync(c => c.ContactPoint == phone));
            Assert.Empty(await read.Set<ConsentEvidence>().ToListAsync());
        }

        // Automated texts still go: the dealer's written consent decides.
        var s = new Seeded(tenantId, a, customerId, phone, Guid.Empty, Guid.Empty);
        Assert.Equal(QueueOutcome.Queued, (await QueueAsync(s, MessagePurpose.Automated)).Outcome);
    }

    // ---------------------------------------------------------------- user decision 4: strong third-party consent over weaker dealer consent

    private const string StrongProof = """
        <consent><disclosure>By submitting I agree Zephyr Motors Group LLC may text me.</disclosure>
        <ipaddress>203.0.113.11</ipaddress><certificate>cert-0101</certificate><date>2026-01-06T10:00:00Z</date></consent>
        """;

    /// <summary>A tenant that may send SMS at rooftop A, and a customer whose number's only consent row is the dealer's, captured in 2025.</summary>
    /// <param name="evidenceRef">The dealer row's EvidenceRef: by default "form:1" for Written, none otherwise; "" for an unproven Written opt-in.</param>
    private async Task<Seeded> SeedDealerPointAsync(ConsentStatus status, ConsentBasis basis, DateTime? dealerAt = null, string? evidenceRef = null)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Tpc");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a]);
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", FictionalPhone(), "crm");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample", [], [phone]);
        var consentId = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            Id = consentId, TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = status,
            Source = "staff", CapturedAt = dealerAt ?? new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), Basis = basis,
            EvidenceRef = evidenceRef is not null ? (evidenceRef.Length == 0 ? null : evidenceRef) : basis == ConsentBasis.Written ? "form:1" : null,
            CapturedBy = ConsentCapturedBy.Dealer,
        });
        await db.SaveChangesAsync();
        return new Seeded(tenantId, a, customerId, phone, Guid.Empty, consentId);
    }

    private async Task<int> ConsentRowsAsync(Seeded s)
    {
        await using var read = TenantScope.Create(Sql, s.TenantId);
        return await read.Set<ContactConsent>().CountAsync(c => c.ContactPoint == s.Phone);
    }

    [Theory]
    [InlineData(ConsentBasis.Verbal, null)]
    [InlineData(ConsentBasis.InboundInitiated, null)]
    [InlineData(ConsentBasis.Written, "")] // user decision: a dealer Written opt-in without evidence yields too
    [InlineData(ConsentBasis.Written, "   ")]
    public async Task Strong_adf_consent_overrides_a_dealer_optin_not_written_with_evidence(ConsentBasis dealerBasis, string? evidenceRef)
    {
        var s = await SeedDealerPointAsync(ConsentStatus.OptIn, dealerBasis, evidenceRef: evidenceRef);
        var outcome = await ProcessAdfAsync(s.TenantId, s.A, StrongProof, phone: s.Phone);

        // The third-party row is written beside the dealer's, with its evidence, and is now the point's latest.
        Assert.Equal(2, await ConsentRowsAsync(s));
        Assert.Equal((ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Written, ConsentStatus.OptIn),
            (outcome.Consent!.CapturedBy, outcome.Consent.Basis, outcome.Consent.Status));
        var evidence = Assert.Single(outcome.Evidence);
        Assert.Equal(("203.0.113.11", "cert-0101"), (evidence.IpAddress, evidence.CertificateRef));

        // Without the override, automated SMS is refused for what the consent is.
        var (denied, failed) = await ClaimAsync(s, MessagePurpose.Automated);
        Assert.Equal((SendOutcome.Failed, DeliveryStatus.Failed), (denied, failed.DeliveryStatus));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Contains(ConsentPolicy.SmsConsentThirdParty, await db.Set<Activity>().AsNoTracking()
                .Where(x => x.Outcome == MessageService.FailedOutcome).Select(x => x.Body).SingleAsync());

        // With the override fully in force (entitlement, allowlisted source, the stored proof naming the group), it is allowed.
        await GrantOverrideAsync(s.TenantId, CrmTestData.EntitledSince, null);
        await AllowlistAsync(s.TenantId, outcome.LeadSourceId);
        await LegalNameAsync(s.TenantId, null, GroupLegalName);
        var (sent, message) = await ClaimAsync(s, MessagePurpose.Automated);
        Assert.Equal(SendOutcome.Sent, sent);
        Assert.Equal(ConsentCapturedBy.ThirdPartyLead, message.ConsentCapturedBy);
    }

    [Fact]
    public async Task Strong_adf_consent_is_recorded_at_arrival_over_a_newer_dealer_optin()
    {
        // Review fix round 1 (I1): the dealer's Verbal row (June 2026) is newer than the date the provider claims (6 Jan 2026). The
        // third-party row is recorded at arrival (server time), so it is the latest; the claimed date is kept on the evidence.
        var dealerAt = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var s = await SeedDealerPointAsync(ConsentStatus.OptIn, ConsentBasis.Verbal, dealerAt);
        var before = DateTime.UtcNow.AddSeconds(-5);
        var outcome = await ProcessAdfAsync(s.TenantId, s.A, StrongProof, phone: s.Phone);

        Assert.Equal(2, await ConsentRowsAsync(s));
        Assert.Equal((ConsentCapturedBy.ThirdPartyLead, ConsentBasis.Written), (outcome.Consent!.CapturedBy, outcome.Consent.Basis));
        Assert.True(outcome.Consent.CapturedAt >= before, "recorded at arrival");
        Assert.Equal(new DateTime(2026, 1, 6, 10, 0, 0, DateTimeKind.Utc), Assert.Single(outcome.Evidence).CapturedAt);

        await GrantOverrideAsync(s.TenantId, CrmTestData.EntitledSince, null);
        await AllowlistAsync(s.TenantId, outcome.LeadSourceId);
        await LegalNameAsync(s.TenantId, null, GroupLegalName);
        var (sent, message) = await ClaimAsync(s, MessagePurpose.Automated);
        Assert.Equal((SendOutcome.Sent, (ConsentCapturedBy?)ConsentCapturedBy.ThirdPartyLead), (sent, message.ConsentCapturedBy));
    }

    [Theory]
    [InlineData("no-proof", ConsentBasis.Verbal)]
    [InlineData("email-route", ConsentBasis.Verbal)]
    [InlineData("no-proof", ConsentBasis.Written)] // Written without evidence (seeded with an empty EvidenceRef)
    [InlineData("email-route", ConsentBasis.Written)]
    public async Task Weak_adf_consent_never_displaces_a_dealer_optin(string weakness, ConsentBasis dealerBasis)
    {
        var s = await SeedDealerPointAsync(ConsentStatus.OptIn, dealerBasis, evidenceRef: dealerBasis == ConsentBasis.Written ? "" : null);
        var outcome = weakness == "no-proof"
            ? await ProcessAdfAsync(s.TenantId, s.A, "", comments: "TCPA: I agree Zephyr Motors Group LLC may text me.", phone: s.Phone)
            : await ProcessAdfAsync(s.TenantId, s.A, StrongProof, phone: s.Phone, source: "adf-email");
        Assert.Equal(1, await ConsentRowsAsync(s));
        Assert.Equal((s.ConsentId, ConsentCapturedBy.Dealer, dealerBasis), (outcome.Consent!.Id, outcome.Consent.CapturedBy, outcome.Consent.Basis));
        Assert.Empty(outcome.Evidence);
    }

    [Fact]
    public async Task Strong_adf_consent_never_overrides_an_optout()
    {
        var s = await SeedDealerPointAsync(ConsentStatus.OptOut, ConsentBasis.InboundInitiated);
        var outcome = await ProcessAdfAsync(s.TenantId, s.A, StrongProof, phone: s.Phone);
        Assert.Equal(1, await ConsentRowsAsync(s));
        Assert.Equal((s.ConsentId, ConsentStatus.OptOut), (outcome.Consent!.Id, outcome.Consent.Status));
        Assert.Empty(outcome.Evidence);
        await using var read = TenantScope.Create(Sql, s.TenantId);
        Assert.Empty(await read.Set<ConsentEvidence>().ToListAsync());
    }

    [Theory]
    [InlineData("I agree that Ford of Springfield may text me.", "Ford of Springfield", true)]
    [InlineData("I agree that FORD   OF springfield may text me.", "Ford of Springfield", true)]
    [InlineData("I agree that Ford may text me.", "Ford", true)]
    [InlineData("Texts from Ford.", "Ford", true)]
    [InlineData("I agree that Stanford Motors may text me.", "Ford", false)]
    [InlineData("I agree that Fordson Motors may text me.", "Ford", false)]
    [InlineData("I agree that AB may text me.", "AB", false)]
    [InlineData("I agree that A B C may text me.", "  ", false)]
    [InlineData("I agree that Ace may text me.", "Ace", true)]
    [InlineData("I agree that A B may text me.", "A B", false)]
    [InlineData("I agree that A B C may text me.", "A B C", true)]
    public void Legal_name_matches_whole_words_and_needs_three_characters(string disclosure, string legalName, bool expected)
    {
        Assert.Equal(expected, ThirdPartyConsentFacts.NamesDealer(disclosure, legalName));
        Assert.Equal(expected, new ThirdPartyConsentFacts(true, true, disclosure, true, [legalName]).Qualifies);
    }

    [Fact]
    public async Task Kill_switch_does_not_retrip_on_old_sends_after_a_regrant()
    {
        var s = await SeedAsync(full: true);
        var sends = await SendsAsync(s, 10);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));
        await RunKillSwitchAsync(s.TenantId);
        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime));

        // An operator re-grants an hour later. The next day's run sees only sends since the new period: none, so nothing trips.
        await GrantOverrideAsync(s.TenantId, Daytime.AddHours(1), null);
        await RunKillSwitchAsync(s.TenantId, KillSwitch(Daytime.AddDays(1)));
        Assert.Equal("true", await EffectiveAsync(s.TenantId, Daytime.AddDays(1)));
        Assert.Equal(Daytime.AddDays(2), await NextCheckAsync(s.TenantId));
        Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));

        // New sends in the new period still count: one opt-out in ten trips it again.
        var fresh = await SendsAsync(s, 10, hoursAgo: -2);
        await OptOutAsync(s.TenantId, fresh[0].Phone, Daytime.AddHours(3));
        await RunKillSwitchAsync(s.TenantId, KillSwitch(Daytime.AddDays(1)));
        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime.AddDays(1)));
        Assert.Equal(2, (await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction)).Count);
    }

    [Fact]
    public async Task Kill_switch_survives_a_concurrent_end_of_the_current_period()
    {
        var s = await SeedAsync(full: true);
        var current = Assert.Single(await OverridesAsync(s.TenantId)).Id;
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using (var ops = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.PlatformConnectionString))
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, current, Daytime.AddDays(5), "renewal", Ct));
        var future = await GrantOverrideAsync(s.TenantId, Daytime.AddDays(5), null);
        var sends = await SendsAsync(s, 10);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));

        // Between the switch's read and its write, an operator ends the current period a minute ago. The switch's end of it is stale
        // (PreconditionFailed, checked before the period rules, N1), so it reloads: the current period is no longer in effect, the
        // booked future one still is, and that one is ended.
        var handler = KillSwitch();
        var edited = false;
        handler.BeforeEnd = async _ =>
        {
            if (edited)
                return;
            edited = true;
            await using var ops = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.PlatformConnectionString);
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, current, Daytime.AddMinutes(-1), "operator edit", Ct));
        };
        await RunKillSwitchAsync(s.TenantId, handler);

        var rows = await OverridesAsync(s.TenantId);
        Assert.Equal(Daytime.AddMinutes(-1), rows.Single(r => r.Id == current).EffectiveTo);
        var booked = rows.Single(r => r.Id == future);
        Assert.Equal(booked.EffectiveFrom, booked.EffectiveTo);
        Assert.Equal("false", await EffectiveAsync(s.TenantId, Daytime.AddDays(6)));
        Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
        Assert.Null(await NextCheckAsync(s.TenantId));
    }

    [Fact]
    public async Task Kill_switch_regrant_starting_exactly_at_the_trip_does_not_retrip()
    {
        var s = await SeedAsync(full: true);
        var sends = await SendsAsync(s, 10);
        await OptOutAsync(s.TenantId, sends[0].Phone, Daytime.AddHours(-1));
        await RunKillSwitchAsync(s.TenantId);
        var killed = Assert.Single(await OverridesAsync(s.TenantId));
        Assert.Equal(Daytime, killed.EffectiveTo);

        // Re-granted from the very instant the switch ended it: back to back, but the walk-back stops at the killed period (N2).
        await GrantOverrideAsync(s.TenantId, Daytime, null);
        await RunKillSwitchAsync(s.TenantId, KillSwitch(Daytime.AddDays(1)));
        Assert.Equal("true", await EffectiveAsync(s.TenantId, Daytime.AddDays(1)));
        Assert.Equal(Daytime.AddDays(2), await NextCheckAsync(s.TenantId));
        Assert.Single(await AuditAsync(s.TenantId, ThirdPartyConsentKillSwitchJobHandler.AlertAuditAction));
    }

    [Fact]
    public async Task Kill_switch_login_may_only_end_entitlements()
    {
        var s = await SeedAsync(full: true);
        var id = Assert.Single(await OverridesAsync(s.TenantId)).Id;

        // No INSERT: it cannot grant anything.
        await using (var db = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.KillSwitchConnectionString))
        {
            db.Add(new TenantEntitlement
            {
                TenantId = s.TenantId, Key = EntitlementKeys.SmsAllowThirdPartyLeadConsent, Value = "true", EffectiveFrom = Daytime.AddYears(5),
                ContractRef = "X", Reason = "x",
            });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(e.InnerException is Microsoft.Data.SqlClient.SqlException sql && Db.IsPermissionDenied(sql), e.InnerException?.Message);
        }

        // No UPDATE of anything but the end: not the value, not the start.
        await using (var conn = await Db.OpenAsync(Sql.KillSwitchConnectionString, s.TenantId))
        {
            foreach (var column in new[] { "Value = N'false'", "EffectiveFrom = EffectiveFrom", "ContractRef = N'X'" })
            {
                var e = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                    Db.ExecAsync(conn, $"UPDATE platform.TenantEntitlement SET {column} WHERE Id = @id", ("@id", id)));
                Assert.True(Db.IsPermissionDenied(e), e.Message);
            }

            // Nor the allowlist, nor provider secrets.
            var allow = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                Db.ExecAsync(conn, "DELETE crm.ThirdPartyConsentSource WHERE LeadSourceId = @id", ("@id", s.LeadSourceId)));
            Assert.True(Db.IsPermissionDenied(allow), allow.Message);
        }

        // The end itself works, through EntitlementService, on this login.
        await using var ks = TenantScope.Create(Sql, s.TenantId, connectionString: Sql.KillSwitchConnectionString);
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        var row = await ks.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ks, id, Daytime, ThirdPartyConsentKillSwitchJobHandler.KillSwitchReason,
            EditableBy.System, new EntitlementPrecondition(row.RowVersion), Ct));
    }

    [Fact]
    public async Task Apply_grants_refuses_more_for_the_kill_switch_role()
    {
        // As deployed: dp_app membership plus exactly the three column grants; usp_ApplyGrants accepts it.
        var granted = (await Db.QueryAsync(Sql.AdminConnectionString, """
                SELECT p.permission_name + N' ' + OBJECT_SCHEMA_NAME(p.major_id) + N'.' + OBJECT_NAME(p.major_id) + N'(' + COL_NAME(p.major_id, p.minor_id) + N')'
                FROM sys.database_permissions p WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_killswitch')
                """)).Select(r => (string)r[0]!).Order().ToList();
        Assert.Equal(["UPDATE platform.TenantEntitlement(EffectiveTo)", "UPDATE platform.TenantEntitlement(UpdatedAt)",
            "UPDATE platform.TenantEntitlement(UpdatedBy)"], granted);
        Assert.Equal(1, (int)(await Db.ScalarAsync(Sql.AdminConnectionString, """
            SELECT COUNT(*) FROM sys.database_role_members rm
            WHERE rm.member_principal_id = DATABASE_PRINCIPAL_ID(N'dp_killswitch') AND rm.role_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app')
            """))!);

        // Anything more (here INSERT, which would let it grant) fails the deploy (50074).
        await Db.ExecAsync(Sql.AdminConnectionString, "GRANT INSERT ON OBJECT::platform.TenantEntitlement TO dp_killswitch;");
        try
        {
            var ex = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;"));
            Assert.Equal(50074, ex.Number);
            Assert.Contains("INSERT [platform].[TenantEntitlement]", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "REVOKE INSERT ON OBJECT::platform.TenantEntitlement FROM dp_killswitch;");
        }

        await Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;");
    }

    [Fact]
    public void Options_parse_from_configuration_and_refuse_bad_values()
    {
        static Microsoft.Extensions.Configuration.IConfiguration Config(Dictionary<string, string?> values) =>
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var defaults = ThirdPartyConsentOptions.From(Config([]));
        Assert.Equal((0.02, 0.003, TimeSpan.FromDays(30), 3), (defaults.MaxOptOutRate, defaults.MaxComplaintRate, defaults.Window, defaults.MaxEndAttempts));
        Assert.Equal(["30007", "21610"], defaults.ComplaintCodes);

        var set = ThirdPartyConsentOptions.From(Config(new()
        {
            ["Crm:ThirdPartyConsent:MaxOptOutRate"] = "0.05",
            ["Crm:ThirdPartyConsent:MaxComplaintRate"] = "0.001",
            ["Crm:ThirdPartyConsent:ComplaintCodes:0"] = "30007",
            ["Crm:ThirdPartyConsent:ComplaintCodes:1"] = " 30008 ",
            ["Crm:ThirdPartyConsent:Window"] = "14.00:00:00",
            ["Crm:ThirdPartyConsent:MaxEndAttempts"] = "5",
        }));
        Assert.Equal((0.05, 0.001, TimeSpan.FromDays(14), 5), (set.MaxOptOutRate, set.MaxComplaintRate, set.Window, set.MaxEndAttempts));
        Assert.Equal(["30007", "30008"], set.ComplaintCodes);

        foreach (var (key, value) in new[]
                 {
                     ("MaxOptOutRate", "1.5"), ("MaxOptOutRate", "lots"), ("MaxComplaintRate", "-0.1"), ("Window", "0"), ("Window", "soon"),
                     ("MaxEndAttempts", "0"), ("MaxEndAttempts", "-2"),
                 })
        {
            var e = Assert.Throws<InvalidOperationException>(() => ThirdPartyConsentOptions.From(Config(new() { [$"Crm:ThirdPartyConsent:{key}"] = value })));
            Assert.Contains($"'Crm:ThirdPartyConsent:{key}'", e.Message, StringComparison.Ordinal);
        }
    }
}
