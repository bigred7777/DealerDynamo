using System.Security.Cryptography;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Security.People;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// Account recovery Task 2 (spec R1 to R3, R5 to R10): the staff console's tools for a dealership's people, under
/// <c>/ops/tenants/{tenantId}</c>. A full operator session; the impersonation header is refused (403), as on every operator tenant route
/// (<see cref="OpsSettingsEndpoints.OperatorGroup"/>); a dealership user gets 403. The platform login on a connection of its own with the
/// dealership pinned in SESSION_CONTEXT (<see cref="OpsEndpoints.OpenAsync"/>), so RLS keeps every other dealership out.
/// <list type="bullet">
/// <item><c>GET /people</c> [listTenantPeople]: every person of the dealership, by name then id (<see cref="PeopleDirectory.NameOrder"/>, in
/// the application): <c>[{userId, displayName, state, isAdministrator, joined}]</c> and nothing else (never an address or a role). <c>state</c> as the dealer reads it (Invited, Active, Deactivated); <c>joined</c>:
/// linked to a sign-in account. A Closed dealer is read like any other. Unknown dealer: 404. Not audited (a read).</item>
/// <item><c>POST /people/{userId}/administrator</c> [makeTenantAdministrator] <c>{reason}</c>: an Active person gets Group Admin at every store
/// (what the dealer's Administrator switch assigns; their other roles stay). 200 <c>{noticeSent, alreadyAdministrator: false}</c>, then the
/// MadeAdministrator notice. Already an administrator: 200 <c>{noticeSent: false, alreadyAdministrator: true}</c> with nothing changed, recorded
/// or sent. 409 <c>person-not-active</c> for an Invited person, a deactivated one or a withdrawn invitation; 404 for an unknown person or another
/// dealership's; 409 <c>conflict</c> when the dealership has no administrator role.</item>
/// <item><c>POST /administrators</c> [inviteTenantAdministrator] <c>{email, displayName, reason}</c>: a new Invited person with Group Admin at
/// every store and a 7-day invitation, through the dealer's own rules (<see cref="AdminEndpoints.ValidEmail"/>,
/// <see cref="AdminEndpoints.ValidName"/>; 409 <c>person-address-in-use</c>, which never names the person who has it).
/// 201 <c>{userId, invitationSent}</c>, no Location; <c>invitationSent: false</c> when the email failed (the invitation stands: staff send it
/// again). Not counted toward the dealer's hourly invitation limit (<see cref="PeopleInvitationLimit"/>).</item>
/// <item><c>POST /people/{userId}/two-factor-reset</c> [resetTenantPersonTwoFactor] <c>{reason}</c>: resets the two-factor of a person who
/// joined (Active or Deactivated), as the dealer's reset does (<see cref="TwoFactorReset.ResetAsync"/>). 200 <c>{noticeSent}</c>, then the
/// TwoFactorReset notice. 404 unknown person; 409 <c>person-not-joined</c> (also for a broken account link or an operator's account: an Error
/// with ids only); 429 over <see cref="PeopleResetLimit"/>, shared with the dealer's resets and counted after every refusal.</item>
/// </list>
/// Every write: <c>reason</c> is required, 1 to <see cref="AuditActor.MaxReasonLength"/> characters after trimming with a visible one among them
/// (400 <c>validation-failed</c>, checked with the other fields before anything is read). Then, inside the dealership's People lock
/// (<see cref="AdminEndpoints.PeopleLockedAsync"/>: one People write of a dealership at a time, 1205 retried, 503 when busy): unknown dealer 404,
/// Closed dealer 409 <c>tenant-closed</c>, the person read <c>WITH (UPDLOCK)</c>, the operation's own checks, the change. Audit, in the change's
/// transaction: every row the change writes carries tier Operator and the operator's account id (<c>OperatorSubject</c>); the dealer's People row
/// (<c>People:MadeAdministrator</c>, <c>People:Invited</c>, <c>People:TwoFactorReset</c>), which History shows as done by "DealerDynamo staff", holds
/// no reason; the <c>Ops:</c> row (<c>Ops:MakeAdministrator</c>, <c>Ops:InviteAdministrator</c>, <c>Ops:ResetTwoFactor</c>) keeps the reason and
/// names the operator in its JSON. Emails leave only after the commit, never cancelled by the caller. Logs name the operator, the operation and
/// the dealership only: never a reason or an address.
/// </summary>
public static partial class OpsPeopleEndpoints
{
    /// <summary>A person as staff see them: no address, no roles.</summary>
    public sealed record TenantPerson(Guid UserId, string DisplayName, string State, bool IsAdministrator, bool Joined);

    /// <summary><see cref="Reason"/>: required, 1 to 500 characters after trimming; kept in the <c>Ops:</c> audit row only.</summary>
    public sealed record PeopleReasonRequest(string? Reason);

    public sealed record InviteAdministratorRequest(string? Email, string? DisplayName, string? Reason);

    /// <summary>
    /// What making a person an administrator did. <see cref="AlreadyAdministrator"/> true: the person already was one at every store; nothing
    /// changed, nothing was recorded and no notice was sent (<see cref="NoticeSent"/> false). False: the change was made, and
    /// <see cref="NoticeSent"/> says whether the notice email reached the provider (if not, the change still stands).
    /// </summary>
    public sealed record MadeAdministratorView(bool NoticeSent, bool AlreadyAdministrator);

    /// <summary>The new person and whether their invitation email went out (if not, staff send it again).</summary>
    public sealed record InvitedAdministratorView(Guid UserId, bool InvitationSent);

    /// <summary>The actor tier of every audit row a staff people change writes.</summary>
    private const string OperatorTier = nameof(EditableBy.Operator);

    public static IEndpointRouteBuilder MapOpsPeopleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}", "People");
        group.MapGet("/people", ListAsync).WithName("listTenantPeople").Produces<List<TenantPerson>>();
        group.MapPost("/people/{userId:guid}/administrator", MakeAdministratorAsync).WithName("makeTenantAdministrator")
            .Produces<MadeAdministratorView>();
        group.MapPost("/administrators", InviteAdministratorAsync).WithName("inviteTenantAdministrator")
            .Produces<InvitedAdministratorView>(StatusCodes.Status201Created);
        group.MapPost("/people/{userId:guid}/two-factor-reset", ResetTwoFactorAsync).WithName("resetTenantPersonTwoFactor")
            .Produces<AdminEndpoints.PersonNoticeView>();
        return app;
    }

    // ---------------------------------------------------------------- list

    private static async Task<IResult> ListAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, PeopleDirectory people, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return OpsSettingsEndpoints.TenantNotFound();
        return TypedResults.Ok(await PeopleOfAsync(db, people, tenantId, ct));
    }

    /// <summary>
    /// The people of <paramref name="tenantId"/> as staff see them, in <see cref="PeopleDirectory.NameOrder"/>, read on <paramref name="db"/>
    /// (bound to it: RLS). Names come from the directory (which also decrypts the address in memory: it is never put in the answer); state,
    /// link and the Administrator flag from one query that reads no name, address or account subject. A person added between the two reads
    /// is left out of this answer.
    /// </summary>
    internal static async Task<List<TenantPerson>> PeopleOfAsync(PlatformDbContext db, PeopleDirectory people, Guid tenantId, CancellationToken ct)
    {
        var all = await people.AllAsync(db, ct);
        var administrators = PeopleRoles.AdministratorIds(db, tenantId);
        var rows = await db.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId)
            .Select(u => new { u.Id, u.Status, Joined = u.IdentityProviderSubject != null, Administrator = administrators.Contains(u.Id) })
            .ToDictionaryAsync(u => u.Id, ct);
        return [.. all.Where(p => rows.ContainsKey(p.Id)).Select(p =>
        {
            var row = rows[p.Id];
            return new TenantPerson(p.Id, p.DisplayName, AdminEndpoints.PersonState.Of(row.Status), row.Administrator, row.Joined);
        })];
    }

    // ---------------------------------------------------------------- make administrator

    private static async Task<IResult> MakeAdministratorAsync(
        Guid tenantId, Guid userId, PeopleReasonRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        SecurityNotices notices, PeopleCacheEvictions caches, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var reason = ValidReason(body?.Reason, errors);
        if (errors.Count > 0)
            return Invalid(errors);

        var subject = OpsEndpoints.Subject(context);
        SecurityNoticeRecipient? recipient = null;
        var problem = await RunAsync(connections, tenantId, subject, request, loggers, async (db, tx) =>
        {
            recipient = null;
            if (await AdminEndpoints.LockPersonAsync(db, tenantId, userId, ct) is not { } person)
                return AdminEndpoints.PersonNotFound();
            if (person.Status != UserStatus.Active)
                return PersonNotActive();
            // Already an administrator: nothing to change, record or tell (the transaction is rolled back, holding no change).
            if (await PeopleRoles.AdministratorIds(db, tenantId).AnyAsync(id => id == userId, ct))
                return null;
            var catalog = await AdminEndpoints.CatalogAsync(db, tenantId, ct);
            if (catalog.GroupAdminRoleId is not { } groupAdmin || catalog.StoreOrder.Count == 0)
                return NoAdministratorRole();

            var held = await db.Set<UserRooftopRole>().Where(a => a.TenantId == tenantId && a.UserId == userId && a.RoleId == groupAdmin)
                .Select(a => a.RooftopId).ToListAsync(ct);
            foreach (var (rooftopId, roleId) in AdminEndpoints.AdministratorGrants(catalog).Where(g => !held.Contains(g.RooftopId)))
                db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftopId, RoleId = roleId });
            await db.SaveChangesAsync(ct);
            var told = await notices.RecipientAsync(db, userId, ct) ?? throw new InvalidOperationException("The person was not found in their own dealership.");
            await AuditAsync(db, userId, AdminEndpoints.PeopleActions.MadeAdministrator, null, "MakeAdministrator", subject, reason, ct);
            await tx.CommitAsync(ct);
            recipient = told;
            return null;
        }, ct);
        if (problem is not null)
            return problem;
        if (recipient is null)
            return TypedResults.Ok(new MadeAdministratorView(NoticeSent: false, AlreadyAdministrator: true));

        LogChanged(Logger(loggers), subject, "MakeAdministrator", tenantId);
        // The role rows' own eviction interceptor is not on this context; this one runs after the commit, so the change applies at once.
        await caches.EvictAsync(tenantId, userId, status: false);
        return TypedResults.Ok(new MadeAdministratorView(await notices.SendAsync(SecurityNoticeKind.MadeAdministrator, recipient), AlreadyAdministrator: false));
    }

    // ---------------------------------------------------------------- invite an administrator

    private static async Task<IResult> InviteAdministratorAsync(
        Guid tenantId, InviteAdministratorRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        InvitationSender invitations, PeopleWriter writer, PeopleDirectory people, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var email = AdminEndpoints.ValidEmail(body?.Email, errors);
        var name = AdminEndpoints.ValidName(body?.DisplayName, errors);
        var reason = ValidReason(body?.Reason, errors);
        if (errors.Count > 0)
            return Invalid(errors);

        var subject = OpsEndpoints.Subject(context);
        PreparedInvitation? invitation = null;
        var userId = PeopleWriter.NewId();
        IResult? problem;
        try
        {
            // Quick answers before any key is made: an unknown or Closed dealer (no key rows for a dealership that does not exist or can no
            // longer change) and an address already in use. The checks that count are the ones under the lock.
            await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
            await using (var db = OpsSettingsEndpoints.Context(connection, tenantId, request))
            {
                if (await TenantRefusalAsync(db, tenantId, ct) is { } refused)
                    return refused;
                if (await AdminEndpoints.PersonWithAddressAsync(db, people, tenantId, email, ct) is not null)
                    return AddressInUse();
            }

            // Encrypted once, before the dealership's People lock (never held across a key-vault round trip): every attempt below inserts
            // this same id with these same values.
            var encrypted = await writer.EncryptAsync(tenantId, userId, email, name, ct);
            problem = await InviteLockedAsync(encrypted);
        }
        catch (CryptographicException e)
        {
            return AdminEndpoints.PeopleKeyUnusable(loggers, "InviteAdministrator", tenantId, e);
        }
        if (problem is not null)
            return problem;

        LogChanged(Logger(loggers), subject, "InviteAdministrator", tenantId);
        var sent = await invitations.SendAsync(invitation!) == InvitationOutcome.Sent;
        return TypedResults.Created((string?)null, new InvitedAdministratorView(invitation!.UserId, sent));

        Task<IResult?> InviteLockedAsync(EncryptedPerson encrypted) => RunAsync(connections, tenantId, subject, request, loggers, async (db, tx) =>
        {
            invitation = null;
            if (await AdminEndpoints.PersonWithAddressAsync(db, people, tenantId, email, ct) is not null)
                return AddressInUse();
            var catalog = await AdminEndpoints.CatalogAsync(db, tenantId, ct);
            if (catalog.GroupAdminRoleId is null || catalog.StoreOrder.Count == 0)
                return NoAdministratorRole();

            var user = PeopleWriter.Build(tenantId, userId, email, name, UserStatus.Invited, encrypted);
            db.Add(user);
            foreach (var (rooftopId, roleId) in AdminEndpoints.AdministratorGrants(catalog))
                db.Add(new UserRooftopRole { TenantId = tenantId, UserId = user.Id, RooftopId = rooftopId, RoleId = roleId });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
            {
                // Another writer took the address first (outside the People writes: they run one at a time per dealership), caught by either
                // unique index: the address's or its fingerprint's.
                db.ChangeTracker.Clear();
                if (await AdminEndpoints.PersonWithAddressAsync(db, people, tenantId, email, ct) is not null)
                    return AddressInUse();
                throw;
            }
            var prepared = await invitations.PrepareAsync(db, user.Id, ct) ?? throw new InvalidOperationException("The new person was not found in their own dealership.");
            await AuditAsync(db, user.Id, AdminEndpoints.PeopleActions.Invited, new AdminEndpoints.PeopleAuditData(null, [], true), "InviteAdministrator",
                subject, reason, ct);
            await tx.CommitAsync(ct);
            invitation = prepared;
            return null;
        }, ct);
    }

    // ---------------------------------------------------------------- reset two-factor

    private static async Task<IResult> ResetTwoFactorAsync(
        Guid tenantId, Guid userId, PeopleReasonRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        PeopleResetLimit limit, SecurityNotices notices, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var reason = ValidReason(body?.Reason, errors);
        if (errors.Count > 0)
            return Invalid(errors);

        var subject = OpsEndpoints.Subject(context);
        SecurityNoticeRecipient? recipient = null;
        var counted = false;
        var problem = await RunAsync(connections, tenantId, subject, request, loggers, async (db, tx) =>
        {
            recipient = null;
            if (await AdminEndpoints.LockPersonAsync(db, tenantId, userId, ct) is not { } person)
                return AdminEndpoints.PersonNotFound();
            if (person.IdentityProviderSubject is null)
                return AdminEndpoints.PersonNotJoined();
            // The notice's recipient is read before the count (people data encryption, Task 4): a key-encryption key that cannot be reached
            // answers 503 here without using up the dealership's resets.
            var told = await notices.RecipientAsync(db, userId, ct) ?? throw new InvalidOperationException("The person was not found in their own dealership.");
            // Counted only now (R10): after every refusal, before anything is written, and once even if a deadlock makes the write run again.
            if (!counted)
            {
                var hit = await limit.HitAsync(tenantId, ct);
                if (!hit.Allowed)
                    return PeopleResetLimit.Refused(context, hit.RetryAfter);
                counted = true;
            }

            // The account side, on this transaction's connection: it commits or rolls back with the audit rows.
            switch (await db.ResetAsync(userId, ct))
            {
                case TwoFactorResetOutcome.Reset:
                    break;
                case TwoFactorResetOutcome.NotFound:
                    return AdminEndpoints.PersonNotFound();
                case TwoFactorResetOutcome.AccountRefused:
                    AdminEndpoints.LogResetRefused(Logger(loggers), userId, tenantId);
                    return AdminEndpoints.PersonNotJoined();
                default:
                    return AdminEndpoints.PersonNotJoined();
            }
            await AuditAsync(db, userId, AdminEndpoints.PeopleActions.TwoFactorReset, null, "ResetTwoFactor", subject, reason, ct);
            await tx.CommitAsync(ct);
            recipient = told;
            return null;
        }, ct);
        if (problem is not null)
            return problem;

        LogChanged(Logger(loggers), subject, "ResetTwoFactor", tenantId);
        // No cache to evict: the person's permissions and status did not change; their sessions end through the security stamp.
        return TypedResults.Ok(new AdminEndpoints.PersonNoticeView(await notices.SendAsync(SecurityNoticeKind.TwoFactorReset, recipient!)));
    }

    // ---------------------------------------------------------------- shared

    /// <summary>
    /// Runs one staff People write: a connection on the platform login with the dealership pinned, a context whose audit rows name the operator
    /// (<c>OperatorSubject</c>) and carry tier Operator, the dealership's People lock (<see cref="AdminEndpoints.PeopleLockedAsync"/>), then
    /// unknown (404) and Closed (409) dealers refused, then <paramref name="work"/>, which commits and answers null or answers a problem.
    /// </summary>
    private static async Task<IResult?> RunAsync(
        ApiConnectionStrings connections, Guid tenantId, string subject, RequestTenantContext request, ILoggerFactory loggers,
        Func<PlatformDbContext, IDbContextTransaction, Task<IResult?>> work, CancellationToken ct)
    {
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, new OpsChatEndpoints.OperatorAudit(request.IpAddress, subject));
        return await AdminEndpoints.PeopleLockedAsync(db, tenantId, async tx =>
        {
            if (await TenantRefusalAsync(db, tenantId, ct) is { } refused)
                return refused;
            using (db.BeginAuditActor(new AuditActor(OperatorTier, null)))
                return await work(db, tx);
        }, PeopleBusy, Logger(loggers), ct);
    }

    /// <summary>404 for an unknown dealer, 409 <c>tenant-closed</c> for a Closed one, else null. Read on <paramref name="db"/> (pinned to it).</summary>
    internal static async Task<IResult?> TenantRefusalAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        var status = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == tenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct);
        return status switch
        {
            null => OpsSettingsEndpoints.TenantNotFound(),
            TenantStatus.Closed => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.TenantClosed, "The tenant is closed.",
                "A closed dealership can only be viewed, never changed."),
            _ => null,
        };
    }

    /// <summary>503 when the dealership's People lock was not granted in time, or a deadlock outlasted the retries.</summary>
    internal static IResult PeopleBusy() =>
        Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ServiceUnavailable, "The dealer's people are being changed right now.",
            "Try again in a moment.");

    /// <summary>
    /// The dealer's People row (no reason: History reads it) and the <c>Ops:</c> row (the reason, the operator in its JSON), both about
    /// <paramref name="personId"/>, in the current transaction. The context's tier Operator and operator id go on both.
    /// </summary>
    private static async Task AuditAsync(
        PlatformDbContext db, Guid personId, string peopleAction, AdminEndpoints.PeopleAuditData? data, string operation, string subject, string reason,
        CancellationToken ct)
    {
        await AdminEndpoints.AuditPersonAsync(db, personId, peopleAction, data, ct);
        using (db.BeginAuditActor(new AuditActor(OperatorTier, reason)))
            await db.AuditActionAsync(nameof(User), personId, AuditSettings.OpsPrefix + operation,
                JsonSerializer.Serialize(new { Operator = subject }, AuditSettings.Json), ct);
    }

    /// <summary>
    /// The trimmed reason, or an error under <c>reason</c>: it needs a visible character (<see cref="DealerPlatform.Api.Chat.ChatService.HasVisibleText"/>, so a
    /// reason of only zero-width or other invisible characters is refused) and at most <see cref="AuditActor.MaxReasonLength"/> characters.
    /// </summary>
    private static string ValidReason(string? raw, Dictionary<string, string> errors)
    {
        var reason = raw?.Trim() ?? "";
        if (reason.Length > AuditActor.MaxReasonLength || !DealerPlatform.Api.Chat.ChatService.HasVisibleText(reason))
            errors.TryAdd("reason", $"Required, 1 to {AuditActor.MaxReasonLength} characters.");
        return reason;
    }

    private static IResult Invalid(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.", "One or more fields are invalid.",
            new Dictionary<string, object?> { ["errors"] = errors });

    private static IResult PersonNotActive() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.PersonNotActive, "This person is not active.",
            "Only an Active person can be made an administrator. Invite a new administrator instead.");

    private static IResult NoAdministratorRole() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "This dealership has no administrator role.");

    /// <summary>
    /// The address is taken. Unlike the dealer's refusal this names nobody (final fix S10): staff typed the address, and naming the person would
    /// tie it to someone in the list.
    /// </summary>
    private static IResult AddressInUse() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.PersonAddressInUse, "Someone at this dealership already has this address.");

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsPeopleEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId}: {Operation} on tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string operation, Guid tenantId);
}
