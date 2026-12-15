using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Security.People;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DealerPlatform.Api.Endpoints.Admin;

/// <summary>
/// The dealer's People, the write side (user management Task 3; spec U3 to U10 and section 6). Administrators only, like all of
/// <c>/api/admin</c>; never under "view as" (no <c>AllowImpersonatedWrite</c>: the middleware refuses, the context's write guard refuses, and each
/// handler refuses an impersonating request before reading anything).
/// <list type="bullet">
/// <item><c>POST /people</c> [adminInvitePerson] <c>{email, displayName, administrator, assignments: [{rooftopId, roleIds}]}</c>: creates the person
/// as Invited with their roles (Administrator: Group Admin at every store), creates the invitation (7 days) and emails it after the commit.
/// 201 <c>{person, invitationSent}</c> (no Location). 409 <c>person-address-in-use</c> with <c>personId</c>. 429 over the hourly limit.</item>
/// <item><c>PUT /people/{id}</c> [adminUpdatePerson] <c>{displayName, administrator, assignments}</c>: name, Administrator and roles per store,
/// in any state. 200 with the person. Roles without a template (none in production) are left as they are.</item>
/// <item><c>POST /people/{id}/invitation</c> [adminSendInvitation]: send again (Invited: a new link, the earlier one stops working) or invite
/// again (invitation withdrawn: back to Invited with a new link). 204; 502 <c>invite-email-failed</c> (the invitation stands); 409
/// <c>person-not-invitable</c> for a person who joined; 429 over the hourly limit.</item>
/// <item><c>POST /people/{id}/deactivate</c> [adminDeactivatePerson]: an Invited person's invitation is withdrawn (Disabled, the link no longer
/// accepted); a person who joined is deactivated. 204, also when already Deactivated (nothing changes, nothing recorded).</item>
/// <item><c>POST /people/{id}/reactivate</c> [adminReactivatePerson]: a Deactivated person who joined is Active again with the same roles. 204,
/// also when already Active; 409 <c>person-not-joined</c> for an Invited person or a withdrawn invitation.</item>
/// <item><c>POST /people/{id}/two-factor-reset</c> [adminResetPersonTwoFactor] (account recovery Task 1, spec R4 to R10): resets the two-factor
/// sign-in of a colleague who joined (Active or Deactivated): their authenticator and every recovery code go, two-factor is off and every session
/// ends within the stamp revalidation (60 s); the password stays. Then a security notice is emailed. 200 <c>{noticeSent}</c> (false: the
/// email could not be sent; the reset stands). 404 unknown id; 409 <c>cannot-change-yourself</c>, <c>person-not-joined</c> (also for a broken
/// account link or an operator's account: nothing changes, an Error is logged with ids only); 429 over <see cref="PeopleResetLimit"/>.</item>
/// </list>
/// Rules shared by every write:
/// <list type="number">
/// <item>Bodies are validated first: 400 <c>validation-failed</c> with <c>errors</c> by field (<c>email</c>, <c>displayName</c>,
/// <c>assignments</c>). Address: trimmed, at most <see cref="MaxEmailBytes"/> UTF-8 bytes (what a sign-in account holds), one plain address.
/// Name: trimmed, 1 to <see cref="MaxDisplayNameLength"/> characters (the column). Assignments: stores of this dealership, each once; roles
/// from the options (never Group Admin, which is the Administrator switch); a store with no roles adds nothing; U3: Administrator or at least
/// one role somewhere.</item>
/// <item>Each change runs in one transaction that first takes the dealership's People lock (<see cref="LockPeopleAsync"/>: every People write
/// of the dealership, one at a time; 503 <c>service-unavailable</c> after <see cref="PeopleLockTimeoutMilliseconds"/>), then re-reads the caller
/// from the database: unless they are still an Active administrator (<see cref="IsActiveAdministratorAsync"/>, uncached) the answer is 403 and
/// nothing changes, so an administrator demoted or deactivated a moment ago never acts on cached permissions. The person is then read
/// <c>WITH (UPDLOCK)</c>, so an invitation being accepted at the same moment waits for the change (and a withdrawn link then fails).</item>
/// <item>Guards (U8): 409 <c>cannot-change-yourself</c> to deactivate yourself or switch off your own Administrator; and after the change, inside
/// the transaction, at least one Active administrator must remain (<see cref="AnActiveAdministratorRemainsAsync"/>; an Invited administrator
/// does not count), else everything is rolled back with 409 <c>last-administrator</c>. With the caller re-check this invariant cannot be broken
/// through these endpoints today (the caller, an Active administrator, is never the one removed); it stays as the last line.</item>
/// <item>Audit (U10): one <c>platform.AuditLog</c> row per kind of change, EntityType <c>User</c>, EntityId the person, action
/// <see cref="PeopleActions"/>, written in the change's transaction. <c>Invited</c> and <c>RolesChanged</c> carry the role names per store
/// (<see cref="PeopleAuditData"/>); no row holds an address, a name or a token. The entity rows of <c>User</c> and <c>UserRooftopRole</c> are
/// written as for every audited entity and are not shown in History.</item>
/// <item>Invitation emails leave only after the commit (<see cref="InvitationSender.SendAsync"/>); the token is never returned, logged or
/// audited. After the commit the person's cached permissions (and for deactivate and reactivate their status) are evicted, best effort
/// (<see cref="PeopleCacheEvictions"/>).</item>
/// </list>
/// </summary>
public static partial class AdminEndpoints
{
    /// <summary>The most UTF-8 bytes of an address: what a sign-in account can hold (<see cref="IdentityAccount.MaxEmailBytes"/>).</summary>
    public const int MaxEmailBytes = IdentityAccount.MaxEmailBytes;

    /// <summary>The longest name (<c>platform.User.DisplayName</c>).</summary>
    public const int MaxDisplayNameLength = 100;

    /// <summary>How long a People write waits for the dealership's People lock before answering 503.</summary>
    internal const int PeopleLockTimeoutMilliseconds = 10_000;

    /// <summary>The error <see cref="LockPeopleAsync"/> raises when the lock was not granted in time.</summary>
    internal const int PeopleLockBusyError = 50151;

    public sealed record PersonAssignment(Guid RooftopId, IReadOnlyList<Guid>? RoleIds);

    public sealed record InvitePersonRequest(string? Email, string? DisplayName, bool Administrator, IReadOnlyList<PersonAssignment>? Assignments);

    public sealed record UpdatePersonRequest(string? DisplayName, bool Administrator, IReadOnlyList<PersonAssignment>? Assignments);

    /// <summary>A new person and whether their invitation email went out (if not, "Send again").</summary>
    public sealed record InvitedPersonView(PersonView Person, bool InvitationSent);

    /// <summary>Account recovery: whether the security notice email about a change reached the provider (if not, the change still stands).</summary>
    public sealed record PersonNoticeView(bool NoticeSent);

    /// <summary>The audit actions of People changes (<c>platform.AuditLog.Action</c>, at most 32 characters), as History returns them.</summary>
    public static class PeopleActions
    {
        public const string Invited = "People:Invited";
        public const string InvitationSent = "People:InvitationSent";
        public const string InvitationWithdrawn = "People:InvitationWithdrawn";
        public const string InvitedAgain = "People:InvitedAgain";
        public const string NameChanged = "People:NameChanged";
        public const string RolesChanged = "People:RolesChanged";
        public const string MadeAdministrator = "People:MadeAdministrator";
        public const string NoLongerAdministrator = "People:NoLongerAdministrator";
        public const string Deactivated = "People:Deactivated";
        public const string Reactivated = "People:Reactivated";

        /// <summary>Account recovery Task 1: a person's two-factor was reset (by an administrator, or by staff in Task 2).</summary>
        public const string TwoFactorReset = "People:TwoFactorReset";

        /// <summary>The staff console's re-send (<c>resendInvite</c>), shown as "invitation sent again" by DealerDynamo staff.</summary>
        public const string StaffResend = AuditSettings.OpsPrefix + "ResendInvite";

        public static readonly string[] All =
        [
            Invited, InvitationSent, InvitationWithdrawn, InvitedAgain, NameChanged, RolesChanged, MadeAdministrator, NoLongerAdministrator,
            Deactivated, Reactivated, TwoFactorReset,
        ];

        /// <summary>The actions whose audit row carries <see cref="PeopleAuditData"/> (role names per store).</summary>
        public static readonly string[] WithRoles = [Invited, RolesChanged];
    }

    /// <summary>
    /// What a People audit row keeps (<c>AfterJson</c>): the person's roles per store before and after, by role name (stores by id), and for an
    /// invitation whether the person was made an administrator. Ids and role names only.
    /// </summary>
    internal sealed record PeopleAuditData(IReadOnlyList<PeopleAuditStore>? Before, IReadOnlyList<PeopleAuditStore>? After, bool? Administrator);

    internal sealed record PeopleAuditStore(Guid RooftopId, IReadOnlyList<string> Roles);

    private static void MapPeopleWrites(RouteGroupBuilder admin)
    {
        admin.MapPost("/people", InvitePersonAsync).WithName("adminInvitePerson").Produces<InvitedPersonView>(StatusCodes.Status201Created);
        admin.MapPut("/people/{id:guid}", UpdatePersonAsync).WithName("adminUpdatePerson").Produces<PersonView>();
        admin.MapPost("/people/{id:guid}/invitation", SendInvitationAsync).WithName("adminSendInvitation").Produces(StatusCodes.Status204NoContent);
        admin.MapPost("/people/{id:guid}/deactivate", DeactivatePersonAsync).WithName("adminDeactivatePerson").Produces(StatusCodes.Status204NoContent);
        admin.MapPost("/people/{id:guid}/reactivate", ReactivatePersonAsync).WithName("adminReactivatePerson").Produces(StatusCodes.Status204NoContent);
        admin.MapPost("/people/{id:guid}/two-factor-reset", ResetPersonTwoFactorAsync).WithName("adminResetPersonTwoFactor").Produces<PersonNoticeView>();
    }

    // ---------------------------------------------------------------- the People transaction

    /// <summary>How many times a People write runs its transaction when SQL Server picks it as a deadlock victim (then 503).</summary>
    internal const int PeopleWriteAttempts = 3;

    /// <summary>
    /// Runs one People write of a dealership administrator: <see cref="PeopleLockedAsync"/>, re-reading the caller first under the lock (403
    /// unless still an Active administrator), then <paramref name="work"/>. Busy answers <see cref="PeopleBusy"/>.
    /// </summary>
    private static Task<IResult?> PeopleTransactionAsync(
        PlatformDbContext db, Guid tenantId, Guid callerId, Func<IDbContextTransaction, Task<IResult?>> work, CancellationToken ct) =>
        PeopleLockedAsync(db, tenantId, async tx => await IsActiveAdministratorAsync(db, tenantId, callerId, ct) ? await work(tx) : NoLongerAdministrator(),
            PeopleBusy, null, ct);

    /// <summary>
    /// Runs one People write, the dealer's (<see cref="PeopleTransactionAsync"/>) or the staff console's (account recovery Task 2): a
    /// ReadCommitted transaction on <paramref name="db"/> that first takes the dealership's People lock, then <paramref name="work"/>, which
    /// commits the transaction itself and answers null, or answers a problem (the transaction is then rolled back). A lock not granted in time
    /// answers <paramref name="busy"/>. A deadlock (SQL error 1205: an invitation being accepted at the same moment takes its locks in the other
    /// order) rolls everything back and runs the whole write again, from the lock, so the next attempt sees what the other side committed; after
    /// <see cref="PeopleWriteAttempts"/> attempts it answers <paramref name="busy"/>, never 500. <paramref name="work"/> must make every decision
    /// again on each attempt (the change tracker is cleared between attempts). With a <paramref name="logger"/> (the staff console's writes),
    /// each attempt run again after a deadlock leaves an Information line naming the dealership and the attempt (ids only).
    /// </summary>
    internal static async Task<IResult?> PeopleLockedAsync(
        PlatformDbContext db, Guid tenantId, Func<IDbContextTransaction, Task<IResult?>> work, Func<IResult> busy, ILogger? logger, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await LockPeopleAsync(db, tenantId, PeopleLockTimeoutMilliseconds, ct);
                return await work(tx);
            }
            catch (SqlException e) when (e.Number == PeopleLockBusyError)
            {
                return busy();
            }
            catch (Exception e) when (IsDeadlock(e))
            {
                db.ChangeTracker.Clear();
                if (attempt >= PeopleWriteAttempts)
                    return busy();
                if (logger is not null)
                    LogPeopleDeadlockRetry(logger, tenantId, attempt + 1);
            }
        }
    }

    /// <summary>
    /// SQL Server chose this transaction as a deadlock victim (error 1205), directly or anywhere in the chain: under an EF Core save the
    /// execution strategy wraps it twice (InvalidOperationException, then DbUpdateException, then the SqlException).
    /// </summary>
    internal static bool IsDeadlock(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is SqlException { Number: 1205 })
                return true;
        return false;
    }

    // ---------------------------------------------------------------- invite

    internal static async Task<IResult> InvitePersonAsync(
        InvitePersonRequest body, HttpContext context, RequestTenantContext request, PlatformDbContext db, InvitationSender invitations,
        PeopleInvitationLimit limit, PeopleWriter writer, PeopleDirectory people, ILoggerFactory loggers, CancellationToken ct)
    {
        if (RefusedUnderViewAs(request) is { } refused)
            return refused;
        if (request.UserId is not { } callerId)
            return TenantResolutionMiddleware.Denied();
        var tenantId = TenantOf(request);

        var catalog = await CatalogAsync(db, tenantId, ct);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var email = ValidEmail(body?.Email, errors);
        var name = ValidName(body?.DisplayName, errors);
        var administrator = body?.Administrator ?? false;
        var grants = ValidAssignments(body?.Assignments, administrator, catalog, errors);
        if (errors.Count > 0)
            return Invalid(errors);

        PreparedInvitation? invitation = null;
        var userId = PeopleWriter.NewId();
        var counted = false;
        IResult? problem;
        try
        {
            // A quick answer for the usual case; the check that counts is the one under the lock.
            if (await PersonWithAddressAsync(db, people, tenantId, email, ct) is { } existing)
                return AddressInUse(existing);
            // Encrypted once, before the lock (never held across a key-vault round trip) and before the hourly count (a key failure
            // consumes nothing): every attempt below inserts this same id with these same values. Creates the dealership's data key and
            // fingerprint key on first use, on their own connections.
            var encrypted = await writer.EncryptAsync(tenantId, userId, email, name, ct);

            problem = await PeopleTransactionAsync(db, tenantId, callerId, async tx =>
            {
                if (await PersonWithAddressAsync(db, people, tenantId, email, ct) is { } taken)
                    return AddressInUse(taken);
                // Counted only now (F1): after the caller re-check and the refusals that send nothing, before anything is written, and once
                // even if a deadlock makes the write run again.
                if (!counted)
                {
                    var hit = await limit.HitAsync(tenantId, ct);
                    if (!hit.Allowed)
                        return PeopleInvitationLimit.Refused(context, hit.RetryAfter);
                    counted = true;
                }

                var user = PeopleWriter.Build(tenantId, userId, email, name, UserStatus.Invited, encrypted);
                db.Add(user);
                foreach (var (rooftopId, roleId) in grants.Concat(administrator ? AdministratorGrants(catalog) : []))
                    db.Add(new UserRooftopRole { TenantId = tenantId, UserId = user.Id, RooftopId = rooftopId, RoleId = roleId });
                await db.SaveChangesAsync(ct);
                invitation = await invitations.PrepareAsync(db, user.Id, ct)
                             ?? throw new InvalidOperationException("The new person was not found in their own dealership.");
                await AuditPersonAsync(db, user.Id, PeopleActions.Invited, new PeopleAuditData(null, AuditStores(grants, catalog), administrator), ct);
                await tx.CommitAsync(ct);
                return null;
            }, ct);
        }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Another writer took the address first (outside these endpoints: they run one at a time per dealership), caught by either
            // unique index: the address's or its fingerprint's.
            db.ChangeTracker.Clear();
            if (await PersonWithAddressAsync(db, people, tenantId, email, ct) is { } winner)
                return AddressInUse(winner);
            throw;
        }
        catch (CryptographicException e)
        {
            return PeopleKeyUnusable(loggers, "Invite", tenantId, e);
        }
        if (problem is not null)
            return problem;

        var outcome = await invitations.SendAsync(invitation!);
        var person = await PersonViewAsync(db, people, tenantId, userId, callerId, ct);
        return TypedResults.Created((string?)null, new InvitedPersonView(person, outcome == InvitationOutcome.Sent));
    }

    // ---------------------------------------------------------------- edit

    internal static async Task<IResult> UpdatePersonAsync(
        Guid id, UpdatePersonRequest body, RequestTenantContext request, PlatformDbContext db, PeopleCacheEvictions caches, PeopleWriter writer,
        PeopleDirectory people, ILoggerFactory loggers, CancellationToken ct)
    {
        if (RefusedUnderViewAs(request) is { } refused)
            return refused;
        if (request.UserId is not { } callerId)
            return TenantResolutionMiddleware.Denied();
        var tenantId = TenantOf(request);

        var catalog = await CatalogAsync(db, tenantId, ct);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var name = ValidName(body?.DisplayName, errors);
        var administrator = body?.Administrator ?? false;
        var wanted = ValidAssignments(body?.Assignments, administrator, catalog, errors);
        if (errors.Count > 0)
            return Invalid(errors);

        var accessChanged = false;
        IResult? problem;
        try
        {
            problem = await UpdateLockedAsync();
        }
        catch (CryptographicException e)
        {
            // The person's stored address does not decrypt, so the name cannot be encrypted again with it: nothing changed.
            return PeopleKeyUnusable(loggers, "Update", tenantId, e);
        }
        if (problem is not null)
            return problem;

        // The role rows' own eviction (PermissionInvalidationInterceptor) ran before the commit; this one runs after it (F3).
        if (accessChanged)
            await caches.EvictAsync(tenantId, id, status: false);
        return TypedResults.Ok(await PersonViewAsync(db, people, tenantId, id, callerId, ct));

        Task<IResult?> UpdateLockedAsync() => PeopleTransactionAsync(db, tenantId, callerId, async tx =>
        {
            if (await LockPersonAsync(db, tenantId, id, ct) is not { } person)
                return PersonNotFound();
            // Read the person afresh under the lock: a deadlock retry runs this again on the same context, whose cache may hold the first
            // attempt's read (Task 4 review m2).
            people.Forget(db, id);

            var wasAdministrator = await PeopleRoles.AdministratorIds(db, tenantId).AnyAsync(u => u == id, ct);
            if (id == callerId && wasAdministrator && !administrator)
                return CannotChangeYourself("You cannot switch off your own Administrator. Another administrator must do it.");

            var rows = await db.Set<UserRooftopRole>().Where(a => a.TenantId == tenantId && a.UserId == id).ToListAsync(ct);
            var assignable = rows.Where(a => catalog.RoleOrder.ContainsKey(a.RoleId)).ToList();
            var had = assignable.Select(a => (a.RooftopId, a.RoleId)).ToHashSet();
            foreach (var row in assignable.Where(a => !wanted.Contains((a.RooftopId, a.RoleId))))
                db.Remove(row);
            foreach (var (rooftopId, roleId) in wanted.Where(g => !had.Contains(g)))
                db.Add(new UserRooftopRole { TenantId = tenantId, UserId = id, RooftopId = rooftopId, RoleId = roleId });

            var groupAdmin = rows.Where(a => a.RoleId == catalog.GroupAdminRoleId).ToList();
            if (administrator)
            {
                foreach (var (rooftopId, roleId) in AdministratorGrants(catalog).Where(g => !groupAdmin.Any(a => a.RooftopId == g.RooftopId)))
                    db.Add(new UserRooftopRole { TenantId = tenantId, UserId = id, RooftopId = rooftopId, RoleId = roleId });
            }
            else
            {
                db.RemoveRange(groupAdmin);
            }

            // Compared with the name the People page shows (the directory's: decrypted, or the plain one of a person not converted yet), so
            // the same name changes nothing. An unreadable person shows PeopleDirectory.UnavailableName, which the edit form posts back
            // unchanged: a roles-only change of such a person renames nothing; a real new name goes to the writer (503 if it cannot).
            var shown = await people.PersonOfAsync(db, id, ct) ?? throw new InvalidOperationException("The locked person was not found.");
            var nameChanged = !string.Equals(shown.DisplayName, name, StringComparison.Ordinal);
            // Only a real change goes through the writer (a converted person is encrypted again; one not converted yet gets the plain
            // name only), so a role-only change never needs the stored address.
            // The writer says whether the name really changed: a person whose address does not decrypt shows the placeholder, so posting their
            // real (stored) name back differs from what was shown but renames nothing, and writes no history (Task 4 review m3).
            if (nameChanged)
                nameChanged = await writer.RenameAsync(db, person, name, ct);
            var rolesChanged = !had.SetEquals(wanted);
            var roleRowsChanged = db.ChangeTracker.Entries<UserRooftopRole>().Any(e => e.State is EntityState.Added or EntityState.Deleted);
            await db.SaveChangesAsync(ct);
            if (!await AnActiveAdministratorRemainsAsync(db, tenantId, ct))
            {
                await tx.RollbackAsync(ct);
                return LastAdministrator();
            }

            if (nameChanged)
                await AuditPersonAsync(db, id, PeopleActions.NameChanged, null, ct);
            if (rolesChanged)
                await AuditPersonAsync(db, id, PeopleActions.RolesChanged, new PeopleAuditData(AuditStores(had, catalog), AuditStores(wanted, catalog), null), ct);
            if (wasAdministrator != administrator)
                await AuditPersonAsync(db, id, administrator ? PeopleActions.MadeAdministrator : PeopleActions.NoLongerAdministrator, null, ct);
            await tx.CommitAsync(ct);
            accessChanged = roleRowsChanged;
            return null;
        }, ct);
    }

    // ---------------------------------------------------------------- send again, invite again

    internal static async Task<IResult> SendInvitationAsync(
        Guid id, HttpContext context, RequestTenantContext request, PlatformDbContext db, InvitationSender invitations, PeopleInvitationLimit limit,
        PeopleDirectory people, CancellationToken ct)
    {
        if (RefusedUnderViewAs(request) is { } refused)
            return refused;
        if (request.UserId is not { } callerId)
            return TenantResolutionMiddleware.Denied();
        var tenantId = TenantOf(request);

        PreparedInvitation? invitation = null;
        var counted = false;
        var problem = await PeopleTransactionAsync(db, tenantId, callerId, async tx =>
        {
            if (await LockPersonAsync(db, tenantId, id, ct) is not { } person)
                return PersonNotFound();
            if (!Invitable(person.Status, person.IdentityProviderSubject is not null))
                return NotInvitable();
            // The address is read before the count (people data encryption, Task 4): a key-encryption key that cannot be reached answers 503
            // here without using up the hourly invitations. The invitation below reads it again from this context's cache.
            await people.PersonOfAsync(db, id, ct);
            // Counted only now (F1), once even if a deadlock makes the write run again.
            if (!counted)
            {
                var hit = await limit.HitAsync(tenantId, ct);
                if (!hit.Allowed)
                    return PeopleInvitationLimit.Refused(context, hit.RetryAfter);
                counted = true;
            }

            // A withdrawn invitation (Disabled, never joined) goes back to Invited; usp_CreateInviteV2 needs that, and voids the old link.
            var again = person.Status == UserStatus.Disabled;
            if (again)
            {
                person.Status = UserStatus.Invited;
                await db.SaveChangesAsync(ct);
            }
            invitation = await invitations.PrepareAsync(db, id, ct) ?? throw new InvalidOperationException("The person was not found in their own dealership.");
            await AuditPersonAsync(db, id, again ? PeopleActions.InvitedAgain : PeopleActions.InvitationSent, null, ct);
            await tx.CommitAsync(ct);
            return null;
        }, ct);
        if (problem is not null)
            return problem;

        return await invitations.SendAsync(invitation!) == InvitationOutcome.Sent
            ? TypedResults.NoContent()
            : Problems.Result(StatusCodes.Status502BadGateway, ProblemTypes.InviteEmailFailed, "The invitation email could not be sent.",
                "The invitation was created; send it again later.");
    }

    /// <summary>Whether an invitation may be sent: the person never joined (Invited, or a withdrawn invitation).</summary>
    private static bool Invitable(UserStatus status, bool linked) => !linked && status is UserStatus.Invited or UserStatus.Disabled;

    // ---------------------------------------------------------------- deactivate, reactivate

    internal static async Task<IResult> DeactivatePersonAsync(
        Guid id, RequestTenantContext request, PlatformDbContext db, PeopleCacheEvictions caches, CancellationToken ct)
    {
        if (RefusedUnderViewAs(request) is { } refused)
            return refused;
        if (request.UserId is not { } callerId)
            return TenantResolutionMiddleware.Denied();
        var tenantId = TenantOf(request);

        var changed = false;
        var problem = await PeopleTransactionAsync(db, tenantId, callerId, async tx =>
        {
            if (await LockPersonAsync(db, tenantId, id, ct) is not { } person)
                return PersonNotFound();
            if (id == callerId)
                return CannotChangeYourself("You cannot deactivate yourself. Another administrator must do it.");
            if (person.Status == UserStatus.Disabled)
                return null;

            var action = person.Status == UserStatus.Invited ? PeopleActions.InvitationWithdrawn : PeopleActions.Deactivated;
            person.Status = UserStatus.Disabled;
            await db.SaveChangesAsync(ct);
            if (!await AnActiveAdministratorRemainsAsync(db, tenantId, ct))
            {
                await tx.RollbackAsync(ct);
                return LastAdministrator();
            }
            await AuditPersonAsync(db, id, action, null, ct);
            await tx.CommitAsync(ct);
            changed = true;
            return null;
        }, ct);
        if (problem is not null)
            return problem;

        if (changed)
            await caches.EvictAsync(tenantId, id, status: true);
        return TypedResults.NoContent();
    }

    internal static async Task<IResult> ReactivatePersonAsync(
        Guid id, RequestTenantContext request, PlatformDbContext db, PeopleCacheEvictions caches, CancellationToken ct)
    {
        if (RefusedUnderViewAs(request) is { } refused)
            return refused;
        if (request.UserId is not { } callerId)
            return TenantResolutionMiddleware.Denied();
        var tenantId = TenantOf(request);

        var changed = false;
        var problem = await PeopleTransactionAsync(db, tenantId, callerId, async tx =>
        {
            if (await LockPersonAsync(db, tenantId, id, ct) is not { } person)
                return PersonNotFound();
            if (person.Status == UserStatus.Active)
                return null;
            if (person.IdentityProviderSubject is null)
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.PersonNotJoined, "This person never joined.",
                    "Only a person who accepted their invitation can be reactivated. Invite them again instead.");

            person.Status = UserStatus.Active;
            await db.SaveChangesAsync(ct);
            await AuditPersonAsync(db, id, PeopleActions.Reactivated, null, ct);
            await tx.CommitAsync(ct);
            changed = true;
            return null;
        }, ct);
        if (problem is not null)
            return problem;

        if (changed)
            await caches.EvictAsync(tenantId, id, status: true);
        return TypedResults.NoContent();
    }

    // ---------------------------------------------------------------- two-factor reset

    internal static async Task<IResult> ResetPersonTwoFactorAsync(
        Guid id, HttpContext context, RequestTenantContext request, PlatformDbContext db, PeopleResetLimit limit, SecurityNotices notices,
        ILoggerFactory loggers, CancellationToken ct)
    {
        if (RefusedUnderViewAs(request) is { } refused)
            return refused;
        if (request.UserId is not { } callerId)
            return TenantResolutionMiddleware.Denied();
        var tenantId = TenantOf(request);

        SecurityNoticeRecipient? recipient = null;
        var counted = false;
        var problem = await PeopleTransactionAsync(db, tenantId, callerId, async tx =>
        {
            if (await LockPersonAsync(db, tenantId, id, ct) is not { } person)
                return PersonNotFound();
            if (id == callerId)
                return CannotChangeYourself("You cannot reset your own two-factor. Another administrator or DealerDynamo support can do it.");
            if (person.IdentityProviderSubject is null)
                return PersonNotJoined();
            // The notice's recipient is read before the count (people data encryption, Task 4): a key-encryption key that cannot be reached
            // answers 503 here without using up the dealership's resets.
            var told = await notices.RecipientAsync(db, id, ct) ?? throw new InvalidOperationException("The person was not found in their own dealership.");
            // Counted only now (R10): after the caller re-check and every refusal, before anything is written, and once even if a deadlock
            // makes the write run again.
            if (!counted)
            {
                var hit = await limit.HitAsync(tenantId, ct);
                if (!hit.Allowed)
                    return PeopleResetLimit.Refused(context, hit.RetryAfter);
                counted = true;
            }

            // The account side, on this transaction's connection: it commits or rolls back with the audit row.
            switch (await db.ResetAsync(id, ct))
            {
                case TwoFactorResetOutcome.Reset:
                    break;
                case TwoFactorResetOutcome.NotFound:
                    return PersonNotFound();
                case TwoFactorResetOutcome.AccountRefused:
                    LogResetRefused(loggers.CreateLogger(typeof(AdminEndpoints).FullName!), id, tenantId);
                    return PersonNotJoined();
                default:
                    return PersonNotJoined();
            }
            await AuditPersonAsync(db, id, PeopleActions.TwoFactorReset, null, ct);
            await tx.CommitAsync(ct);
            recipient = told;
            return null;
        }, ct);
        if (problem is not null)
            return problem;

        // No cache to evict: the person's permissions and status did not change; their sessions end through the security stamp.
        return TypedResults.Ok(new PersonNoticeView(await notices.SendAsync(SecurityNoticeKind.TwoFactorReset, recipient!)));
    }

    /// <summary>
    /// People data encryption Task 3: a People write whose dealership key does not unwrap, or whose person's stored address does not decrypt
    /// (<see cref="CryptographicException"/>), answers 503 <c>service-unavailable</c> with the words of an unreachable key-encryption key
    /// (<see cref="KeyUnavailableExceptionHandler"/>), never 500, and logs one Error naming the operation, the dealership and the exception's
    /// type only. Nothing was changed: the write's transaction, if one was open, rolled back.
    /// </summary>
    internal static IResult PeopleKeyUnusable(ILoggerFactory loggers, string operation, Guid tenantId, CryptographicException e)
    {
        LogPeopleKeyUnusable(loggers.CreateLogger(typeof(AdminEndpoints).FullName!), operation, tenantId, e.GetType().Name);
        return Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ServiceUnavailable, KeyUnavailableExceptionHandler.Title,
            KeyUnavailableExceptionHandler.Detail);
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "People write {Operation} of tenant {TenantId} refused: a stored key or value could not be used ({ExceptionType}); answered 503, nothing changed")]
    private static partial void LogPeopleKeyUnusable(ILogger logger, string operation, Guid tenantId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "People write of tenant {TenantId} was a deadlock victim; attempt {Attempt} runs again")]
    private static partial void LogPeopleDeadlockRetry(ILogger logger, Guid tenantId, int attempt);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Two-factor reset of user {UserId} in tenant {TenantId} refused: the account link is broken or names an operator account; nothing changed")]
    internal static partial void LogResetRefused(ILogger logger, Guid userId, Guid tenantId);

    // ---------------------------------------------------------------- lock and guards

    /// <summary>The <c>sp_getapplock</c> resource of a dealership's People lock.</summary>
    internal static string PeopleLockResource(Guid tenantId) => $"platform.People:{tenantId:N}";

    /// <summary>
    /// Takes the dealership's People lock (exclusive, held until the transaction on <paramref name="db"/> ends), waiting at most
    /// <paramref name="timeoutMilliseconds"/>; then raises <see cref="PeopleLockBusyError"/>. Every People write takes it first, so the guards'
    /// counts and the address check see no concurrent People change of the dealership.
    /// </summary>
    internal static Task LockPeopleAsync(PlatformDbContext db, Guid tenantId, int timeoutMilliseconds, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = {0}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = {1}; "
            + "IF @r < 0 THROW 50151, N'People: the dealership''s People lock was not granted in time.', 1;",
            [PeopleLockResource(tenantId), timeoutMilliseconds], ct);

    /// <summary>
    /// Whether <paramref name="userId"/> is, in the database now (no cache), an Active administrator of the dealership
    /// (<see cref="PeopleRoles.AdministratorIds"/>: <c>tenant.admin</c> at every store).
    /// </summary>
    internal static Task<bool> IsActiveAdministratorAsync(PlatformDbContext db, Guid tenantId, Guid userId, CancellationToken ct)
    {
        var administrators = PeopleRoles.AdministratorIds(db, tenantId);
        return db.Set<User>().AsNoTracking()
            .AnyAsync(u => u.TenantId == tenantId && u.Id == userId && u.Status == UserStatus.Active && administrators.Contains(u.Id), ct);
    }

    /// <summary>
    /// Guard U8 (a), checked after a change inside its transaction: the dealership still has at least one Active administrator. An Invited (or
    /// Deactivated) administrator does not count.
    /// </summary>
    internal static Task<bool> AnActiveAdministratorRemainsAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        var administrators = PeopleRoles.AdministratorIds(db, tenantId);
        return db.Set<User>().AsNoTracking().AnyAsync(u => u.TenantId == tenantId && u.Status == UserStatus.Active && administrators.Contains(u.Id), ct);
    }

    /// <summary>The person, tracked and read <c>WITH (UPDLOCK, ROWLOCK)</c> until the transaction ends; null when not of this dealership.</summary>
    internal static Task<User?> LockPersonAsync(PlatformDbContext db, Guid tenantId, Guid id, CancellationToken ct) =>
        db.Set<User>().FromSql($"SELECT * FROM platform.[User] WITH (UPDLOCK, ROWLOCK) WHERE TenantId = {tenantId} AND Id = {id}").SingleOrDefaultAsync(ct);

    // ---------------------------------------------------------------- validation

    /// <summary>What the writes check assignments against: the stores, the assignable roles and the Group Admin role of the dealership.</summary>
    internal sealed record PeopleCatalog(
        IReadOnlyDictionary<Guid, int> StoreOrder, IReadOnlyDictionary<Guid, int> RoleOrder, IReadOnlyDictionary<Guid, string> RoleNames, Guid? GroupAdminRoleId);

    internal static async Task<PeopleCatalog> CatalogAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        var stores = await StoresAsync(db, tenantId, ct);
        var roles = await AssignableRolesAsync(db, tenantId, ct);
        var groupAdmin = await db.Set<Role>().AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.TemplateCode == PeopleRoles.GroupAdminTemplate).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        return new PeopleCatalog(
            stores.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i),
            roles.Select((r, i) => (r.Id, i)).ToDictionary(x => x.Id, x => x.i),
            roles.ToDictionary(r => r.Id, r => r.Name),
            groupAdmin);
    }

    /// <summary>
    /// The trimmed address, or an error under <c>email</c>. One plain address per mailbox (U5): exactly one <c>@</c>, no quoted local part, a
    /// domain name (not an IP literal or an IP address, no trailing dot), no whitespace and no control, format (invisible, such as U+200B or
    /// U+00AD) or line-separator characters, and what <see cref="MailAddress"/> reads back unchanged with no display name. At most
    /// <see cref="MaxEmailBytes"/> UTF-8 bytes.
    /// </summary>
    internal static string ValidEmail(string? raw, Dictionary<string, string> errors)
    {
        var email = raw?.Trim() ?? "";
        if (email.Length == 0)
            errors.TryAdd("email", "Enter an email address.");
        else if (Encoding.UTF8.GetByteCount(email) > MaxEmailBytes)
            errors.TryAdd("email", "This address is too long to sign in with.");
        else if (!IsWellFormed(email) || !IsPlainAddress(email))
            errors.TryAdd("email", "Enter a valid email address, like name@example.com.");
        return email;
    }

    private static bool IsPlainAddress(string email)
    {
        if (email.Any(c => char.IsWhiteSpace(c) || IsHiddenOrControl(c)))
            return false;
        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1)
            return false;
        var local = email[..at];
        var domain = email[(at + 1)..];
        if (local.Contains('"', StringComparison.Ordinal) || domain.StartsWith('[') || domain.EndsWith('.') || IPAddress.TryParse(domain, out _))
            return false;
        return MailAddress.TryCreate(email, out var address) && address.Address == email && address.DisplayName.Length == 0;
    }

    /// <summary>
    /// People data encryption Task 3: whether <paramref name="value"/> is well-formed UTF-16 (no lone surrogate). An ill-formed address has no
    /// fingerprint (<see cref="PeopleFingerprints.Normalize"/> throws) and an ill-formed name would not decrypt to what was stored in plain, so
    /// both are refused with the usual 400 before anything is written. (A JSON body cannot carry one: the framework refuses it first.)
    /// </summary>
    internal static bool IsWellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                    return false;
                i++;
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Control, format (invisible: U+200B, U+00AD, U+FEFF...) and line or paragraph separator characters.</summary>
    private static bool IsHiddenOrControl(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>
    /// A character a name may not hold: every <see cref="IsHiddenOrControl"/> character except U+200C (zero width non-joiner) and U+200D (zero
    /// width joiner), which Persian and Indic names need to be spelled right. Every other format character stays refused, among them U+200B,
    /// U+00AD, U+FEFF and the bidi marks, embeddings, overrides and isolates (U+200E, U+200F, U+202A to U+202E, U+2066 to U+2069).
    /// Addresses allow neither joiner.
    /// </summary>
    private static bool IsRefusedInName(char c) => c is not ('\u200C' or '\u200D') && IsHiddenOrControl(c);

    /// <summary>
    /// The trimmed name, or an error under <c>displayName</c>: 1 to 100 characters, with no control, line-separator or format characters except the
    /// two joiners names need (<see cref="IsRefusedInName"/>).
    /// </summary>
    internal static string ValidName(string? raw, Dictionary<string, string> errors)
    {
        var name = raw?.Trim() ?? "";
        if (name.Length == 0)
            errors.TryAdd("displayName", "Enter a name.");
        else if (name.Length > MaxDisplayNameLength)
            errors.TryAdd("displayName", $"A name is at most {MaxDisplayNameLength} characters.");
        else if (name.Any(IsRefusedInName) || !IsWellFormed(name))
            errors.TryAdd("displayName", "A name cannot contain hidden or control characters.");
        return name;
    }

    /// <summary>The assignable (store, role) pairs asked for, or an error under <c>assignments</c> (U3 included).</summary>
    private static HashSet<(Guid RooftopId, Guid RoleId)> ValidAssignments(
        IReadOnlyList<PersonAssignment>? assignments, bool administrator, PeopleCatalog catalog, Dictionary<string, string> errors)
    {
        var grants = new HashSet<(Guid RooftopId, Guid RoleId)>();
        var stores = new HashSet<Guid>();
        foreach (var assignment in assignments ?? [])
        {
            if (assignment is null || !catalog.StoreOrder.ContainsKey(assignment.RooftopId))
            {
                errors.TryAdd("assignments", "A store is not one of this dealership's stores.");
                continue;
            }
            if (!stores.Add(assignment.RooftopId))
                errors.TryAdd("assignments", "List each store at most once.");
            foreach (var roleId in assignment.RoleIds ?? [])
            {
                if (roleId == catalog.GroupAdminRoleId)
                    errors.TryAdd("assignments", "Group Admin is given with the Administrator switch, not as a role at a store.");
                else if (!catalog.RoleOrder.ContainsKey(roleId))
                    errors.TryAdd("assignments", "A role is not one of the roles this dealership can assign.");
                else
                    grants.Add((assignment.RooftopId, roleId));
            }
        }
        if (administrator && catalog.GroupAdminRoleId is null)
            errors.TryAdd("administrator", "This dealership has no administrator role.");
        if (!errors.ContainsKey("assignments") && !administrator && grants.Count == 0)
            errors.TryAdd("assignments", "Make the person an administrator or give them at least one role at a store.");
        return grants;
    }

    /// <summary>Group Admin at every store: what the Administrator switch assigns (U2).</summary>
    internal static IEnumerable<(Guid RooftopId, Guid RoleId)> AdministratorGrants(PeopleCatalog catalog) =>
        catalog.GroupAdminRoleId is { } groupAdmin ? catalog.StoreOrder.Keys.Select(store => (store, groupAdmin)) : [];

    // ---------------------------------------------------------------- audit and answers

    /// <summary>Role names per store, stores in the People order (by name), roles in template order.</summary>
    private static List<PeopleAuditStore> AuditStores(IEnumerable<(Guid RooftopId, Guid RoleId)> grants, PeopleCatalog catalog) =>
        [.. grants.GroupBy(g => g.RooftopId).OrderBy(g => catalog.StoreOrder[g.Key])
            .Select(g => new PeopleAuditStore(g.Key, [.. g.Select(x => x.RoleId).Distinct().OrderBy(r => catalog.RoleOrder[r]).Select(r => catalog.RoleNames[r])]))];

    /// <summary>One People audit row for <paramref name="personId"/>, in the current transaction. Ids and role names only.</summary>
    internal static Task AuditPersonAsync(PlatformDbContext db, Guid personId, string action, PeopleAuditData? data, CancellationToken ct) =>
        db.AuditActionAsync(nameof(User), personId, action, data is null ? null : JsonSerializer.Serialize(data, AuditSettings.Json), ct);

    /// <summary>
    /// The person as the People page shows them (<see cref="ProjectPerson"/>), read after the change: name and address through the directory
    /// (from the context's cache when the invitation already read them), state and link from the row.
    /// </summary>
    private static async Task<PersonView> PersonViewAsync(PlatformDbContext db, PeopleDirectory people, Guid tenantId, Guid id, Guid callerId, CancellationToken ct)
    {
        var person = await people.PersonOfAsync(db, id, ct) ?? throw new InvalidOperationException("The person was not found in their own dealership.");
        var state = await db.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId && u.Id == id)
            .Select(u => new { u.Status, Linked = u.IdentityProviderSubject != null }).SingleAsync(ct);
        return ProjectPerson(new PersonRow(person.Id, person.DisplayName, person.Email, state.Status, state.Linked), callerId,
            await PeopleBookAsync(db, tenantId, id, ct));
    }

    /// <summary>
    /// The person of the dealership who has <paramref name="email"/>, or null: through the people directory
    /// (<see cref="PeopleDirectory.FindByAddressAsync"/>: by fingerprint, or by the plain address for a person not converted yet; never
    /// creates a key), then, while the unique index on the plain address exists, anyone the index would call the same: the plain address
    /// compared under the column's collation. The two disagree on exactly the accepted differences (full-width against ordinary letters,
    /// sharp s against ss): today's refusal stays. Task 7 removes this fallback together with the index.
    /// </summary>
    /// <exception cref="CryptographicException">The dealership's fingerprint key does not unwrap.</exception>
    internal static async Task<Guid?> PersonWithAddressAsync(PlatformDbContext db, PeopleDirectory people, Guid tenantId, string email, CancellationToken ct)
    {
        if (await people.FindByAddressAsync(db, tenantId, email, ct) is { } found)
            return found;
        return await db.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId && u.Email == email).Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static IResult? RefusedUnderViewAs(RequestTenantContext request) =>
        request.IsImpersonating
            ? Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Staff cannot change a dealer's people.",
                "Only the dealer's own administrators invite, change or deactivate their people.")
            : null;

    private static IResult Invalid(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.", "One or more fields are invalid.",
            new Dictionary<string, object?> { ["errors"] = errors });

    internal static IResult PersonNotFound() => Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The person was not found.");

    private static IResult NoLongerAdministrator() =>
        Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You are no longer an administrator of this dealership.",
            "Only an Active administrator can change people.");

    private static IResult AddressInUse(Guid personId) =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.PersonAddressInUse, "Someone in your dealership already has this address.", null,
            new Dictionary<string, object?> { ["personId"] = personId });

    internal static IResult PersonNotJoined() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.PersonNotJoined, "This person has not joined.",
            "Only a person who accepted their invitation and signs in has two-factor to reset.");

    private static IResult NotInvitable() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.PersonNotInvitable, "This person already joined.",
            "An invitation is only sent to a person who has not joined yet.");

    private static IResult CannotChangeYourself(string detail) =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.CannotChangeYourself, "You cannot do this to yourself.", detail);

    private static IResult LastAdministrator() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.LastAdministrator, "Your dealership needs at least one active administrator.",
            "Make someone else an administrator first.");

    /// <summary>503 when the dealership's People lock was not granted in time.</summary>
    internal static IResult PeopleBusy() =>
        Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ServiceUnavailable, "Another change to your people is in progress.",
            "Try again in a moment.");
}
