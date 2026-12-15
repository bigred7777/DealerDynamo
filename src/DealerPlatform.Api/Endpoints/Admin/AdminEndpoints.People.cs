using System.Data;
using DealerPlatform.Api.Auth;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Admin;

/// <summary>
/// The dealer's People (user management Task 2, the read side; spec U1, U2, U14 and section 6). Administrators only, like all of
/// <c>/api/admin</c>; staff viewing as the dealer read them with an impersonation session and are never "you".
/// <list type="bullet">
/// <item><c>GET /api/admin/people</c> [adminListPeople]: every person of the dealership (RLS, the tenant also named), by name then id
/// (<see cref="PeopleDirectory.NameOrder"/>, in the application: names and addresses come from the directory, decrypted or plain):
/// <c>[{id, displayName, email, state, isYou, isAdministrator, invitationExpiresAt, invitationWithdrawn, stores: [{rooftopId, roleIds}]}]</c>
/// (<see cref="ProjectPerson"/>).</item>
/// <item><c>GET /api/admin/people/options</c> [adminGetPeopleOptions]: what an administrator can assign, <c>{stores: [{id, name}], roles: [{id,
/// name, description}]}</c>: every store by name then id, and the assignable roles in template order with their one-sentence description
/// (<see cref="PeopleRoles.Descriptions"/>); Group Admin (the Administrator switch) and roles without a template are left out.</item>
/// </list>
/// Never an invitation token or hash, a sign-in account's subject, or anything of another dealership.
/// </summary>
public static partial class AdminEndpoints
{
    /// <summary>
    /// A person as the People page shows them. <see cref="State"/>: <see cref="PersonState"/>. <see cref="InvitationExpiresAt"/>: only while
    /// Invited, when their open invitation expires (also when that is already past: the page says it expired); null when there is none.
    /// <see cref="InvitationWithdrawn"/>: deactivated before ever accepting. <see cref="Stores"/>: the stores where they hold an assignable role.
    /// </summary>
    public sealed record PersonView(
        Guid Id, string DisplayName, string Email, string State, bool IsYou, bool IsAdministrator, DateTime? InvitationExpiresAt, bool InvitationWithdrawn,
        IReadOnlyList<PersonStoreView> Stores);

    /// <summary>A store where the person holds roles: the role ids, in template order (never Group Admin: that is <c>isAdministrator</c>).</summary>
    public sealed record PersonStoreView(Guid RooftopId, IReadOnlyList<Guid> RoleIds);

    public sealed record PeopleOptionsView(IReadOnlyList<StoreOptionView> Stores, IReadOnlyList<RoleOptionView> Roles);

    public sealed record StoreOptionView(Guid Id, string Name);

    public sealed record RoleOptionView(Guid Id, string Name, string Description);

    /// <summary>A person's state as the dealer reads it (<see cref="UserStatus.Disabled"/> is shown as Deactivated).</summary>
    public static class PersonState
    {
        public const string Invited = "Invited";
        public const string Active = "Active";
        public const string Deactivated = "Deactivated";

        public static readonly string[] All = [Invited, Active, Deactivated];

        public static string Of(UserStatus status) => status switch
        {
            UserStatus.Invited => Invited,
            UserStatus.Active => Active,
            UserStatus.Disabled => Deactivated,
            _ => throw new InvalidOperationException($"Unexpected user status {status}."),
        };
    }

    private static void MapPeople(RouteGroupBuilder admin)
    {
        admin.MapGet("/people", PeopleAsync).WithName("adminListPeople").Produces<List<PersonView>>();
        admin.MapGet("/people/options", PeopleOptionsAsync).WithName("adminGetPeopleOptions").Produces<PeopleOptionsView>();
    }

    private static async Task<IResult> PeopleAsync(RequestTenantContext request, PlatformDbContext db, PeopleDirectory people, CancellationToken ct)
    {
        var tenantId = TenantOf(request);
        // Names and addresses from the directory (one query, in name order), then state and link without any people column; a person
        // added between the two reads is left out of this answer.
        var all = await people.AllAsync(db, ct);
        var states = await db.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId)
            .Select(u => new { u.Id, u.Status, Linked = u.IdentityProviderSubject != null })
            .ToDictionaryAsync(u => u.Id, ct);
        var book = await PeopleBookAsync(db, tenantId, null, ct);
        return TypedResults.Ok(all.Where(p => states.ContainsKey(p.Id))
            .Select(p => ProjectPerson(new PersonRow(p.Id, p.DisplayName, p.Email, states[p.Id].Status, states[p.Id].Linked), request.UserId, book))
            .ToList());
    }

    private static async Task<IResult> PeopleOptionsAsync(RequestTenantContext request, PlatformDbContext db, CancellationToken ct)
    {
        var tenantId = TenantOf(request);
        var stores = await StoresAsync(db, tenantId, ct);
        var roles = await AssignableRolesAsync(db, tenantId, ct);
        return TypedResults.Ok(new PeopleOptionsView(
            [.. stores.Select(s => new StoreOptionView(s.Id, s.Name))],
            [.. roles.Select(r => new RoleOptionView(r.Id, r.Name, PeopleRoles.Descriptions[r.TemplateCode]))]));
    }

    /// <summary>The columns of a person that the projection needs (never the account subject itself: only whether there is one).</summary>
    internal sealed record PersonRow(Guid Id, string DisplayName, string Email, UserStatus Status, bool Linked);

    private sealed record StoreRow(Guid Id, string Name);

    private sealed record RoleRow(Guid Id, string Name, string TemplateCode);

    private sealed record InvitationRow(Guid UserId, DateTime ExpiresAt);

    /// <summary>
    /// What <see cref="ProjectPerson"/> needs besides the person: the store and role order, every assignment of an assignable role, the
    /// administrators and the open invitations' expiry, for every person (or one, <c>userId</c>). Shared with Task 3's write answers.
    /// </summary>
    internal sealed record PeopleBook(
        IReadOnlyDictionary<Guid, int> StoreOrder, IReadOnlyDictionary<Guid, int> RoleOrder, ILookup<Guid, (Guid RooftopId, Guid RoleId)> Assignments,
        IReadOnlySet<Guid> Administrators, IReadOnlyDictionary<Guid, DateTime> Invitations);

    /// <summary>Reads a <see cref="PeopleBook"/> on <paramref name="db"/> (bound to <paramref name="tenantId"/>), for every person or one.</summary>
    internal static async Task<PeopleBook> PeopleBookAsync(PlatformDbContext db, Guid tenantId, Guid? userId, CancellationToken ct)
    {
        var stores = await StoresAsync(db, tenantId, ct);
        var roles = await AssignableRolesAsync(db, tenantId, ct);
        var roleIds = roles.Select(r => r.Id).ToList();
        var assignments = await db.Set<UserRooftopRole>().AsNoTracking()
            .Where(a => a.TenantId == tenantId && (userId == null || a.UserId == userId) && roleIds.Contains(a.RoleId))
            .Select(a => new { a.UserId, a.RooftopId, a.RoleId })
            .ToListAsync(ct);
        var administrators = await PeopleRoles.AdministratorIds(db, tenantId).Where(id => userId == null || id == userId).ToListAsync(ct);
        return new PeopleBook(
            stores.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i),
            roles.Select((r, i) => (r.Id, i)).ToDictionary(x => x.Id, x => x.i),
            assignments.ToLookup(a => a.UserId, a => (a.RooftopId, a.RoleId)),
            administrators.ToHashSet(),
            await InvitationExpiriesAsync(db, userId, ct));
    }

    /// <summary>
    /// When each open invitation of the dealership (or of <paramref name="userId"/>) expires, through <c>platform.usp_ListInvitations</c>: the
    /// app login may not read <c>identity.Invite</c> itself (ProcOnly). Only the user id and expiry come back.
    /// </summary>
    internal static async Task<Dictionary<Guid, DateTime>> InvitationExpiriesAsync(PlatformDbContext db, Guid? userId, CancellationToken ct)
    {
        var user = new SqlParameter("@UserId", SqlDbType.UniqueIdentifier) { Value = (object?)userId ?? DBNull.Value };
        var rows = await db.Database.SqlQueryRaw<InvitationRow>("EXEC platform.usp_ListInvitations @UserId = @UserId", user).ToListAsync(ct);
        // At most one open invitation per user (identity.usp_CreateInviteV2, like usp_CreateInvite before it, revokes the earlier ones); the latest
        // wins should that ever change.
        return rows.GroupBy(r => r.UserId).ToDictionary(g => g.Key, g => DateTime.SpecifyKind(g.Max(r => r.ExpiresAt), DateTimeKind.Utc));
    }

    /// <summary>Every store of the dealership, by name then id.</summary>
    private static Task<List<StoreRow>> StoresAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct) =>
        db.Set<Rooftop>().AsNoTracking().Where(r => r.TenantId == tenantId).OrderBy(r => r.Name).ThenBy(r => r.Id)
            .Select(r => new StoreRow(r.Id, r.Name)).ToListAsync(ct);

    /// <summary>The dealership's assignable roles (template roles but Group Admin), in template order.</summary>
    private static async Task<List<RoleRow>> AssignableRolesAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        var codes = PeopleRoles.Assignable.ToList();
        var rows = await db.Set<Role>().AsNoTracking().Where(r => r.TenantId == tenantId && r.TemplateCode != null && codes.Contains(r.TemplateCode))
            .Select(r => new RoleRow(r.Id, r.Name, r.TemplateCode!)).ToListAsync(ct);
        return [.. rows.OrderBy(r => codes.IndexOf(r.TemplateCode))];
    }

    /// <summary>
    /// A person as a dealer administrator sees them: id, name, address, state, whether it is the caller, whether they are an administrator
    /// (<see cref="PeopleRoles.AdministratorIds"/>), the expiry of their open invitation (only while Invited), whether their invitation was
    /// withdrawn (Deactivated and never linked to an account), and per store (by name) their assignable roles (in template order). Never the
    /// account subject, a token or another dealership's anything.
    /// </summary>
    internal static PersonView ProjectPerson(PersonRow person, Guid? callerId, PeopleBook book)
    {
        var stores = book.Assignments[person.Id]
            .GroupBy(a => a.RooftopId)
            .Where(g => book.StoreOrder.ContainsKey(g.Key))
            .OrderBy(g => book.StoreOrder[g.Key])
            .Select(g => new PersonStoreView(g.Key, [.. g.Select(a => a.RoleId).Distinct().OrderBy(id => book.RoleOrder[id])]))
            .ToList();
        DateTime? expires = person.Status == UserStatus.Invited && book.Invitations.TryGetValue(person.Id, out var at) ? at : null;
        return new PersonView(person.Id, person.DisplayName, person.Email, PersonState.Of(person.Status), callerId == person.Id,
            book.Administrators.Contains(person.Id), expires, person.Status == UserStatus.Disabled && !person.Linked, stores);
    }
}
