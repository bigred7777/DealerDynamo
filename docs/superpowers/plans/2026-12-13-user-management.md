# User Management Implementation Plan

Where section 10 ("As built") of the design (`docs/superpowers/specs/2026-12-13-user-management-design.md`) disagrees with this plan, section 10 is what was built.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A dealership administrator can invite people, set their roles per store, make or unmake administrators, and deactivate or reactivate them, from a "People" page in the administration area.

**Architecture:** New endpoints under `/api/admin/people` over the existing `platform.User`, `platform.Role`, `platform.UserRooftopRole` and `identity.Invite`; no new tables expected. Invitation sending is extracted from the staff console into one shared service and gains a production email sender. The web adds three pages to the administration area, read-only under "view as".

**Tech Stack:** ASP.NET Core (.NET 10), EF Core on SQL Server with row-level security, Redis rate limiting, React 19 + TypeScript, Radix + CSS Modules, MSW, Vitest, Playwright.

**Spec:** `docs/superpowers/specs/2026-12-13-user-management-design.md` (calls U1 to U16). The spec is the authority; this plan argues from it.

## Global Constraints

- Every endpoint is under `/api/admin` (requires `tenant.admin` at every store) and none carries `AllowImpersonatedWrite`; nothing is writable while staff view as the dealer.
- Tenant isolation is by row-level security; an id from another dealership answers 404. No `EXECUTE AS OWNER` routines.
- Frozen `Sql/*.sql` files and applied migrations are never edited; new SQL goes in new files; repeatable files may change.
- The invitation token is never returned by an API, logged or audited. No secrets, provider keys or PII in logs; audit rows hold ids and role names, never a token.
- The repository is public: fixtures use `example.com`, made-up names and ids, numbers like `+15550100`, and no realistic-looking credentials.
- Dealer's voice in dealer areas; staff are never named to a dealer. No em dashes. Dates like 13 Dec 2026.
- Unit tests never use real waits. A fix or rule that cannot be written test-first gets a recorded kill check. .NET build has 0 warnings.
- After API changes the OpenAPI snapshot and `schema.d.ts` are regenerated (needs `wwwroot`; delete it afterwards and rebuild the API with `--no-incremental`).
- Web keeps its own `src/ui` components (Radix + CSS Modules + tokens).
- Exact values: invitation life 7 days; at most 20 invitation emails per dealership per hour; address at most 254 bytes in UTF-8, trimmed, compared case-insensitively; name 1 to 100 characters after trimming; permission changes apply within 60 seconds.
- Error codes, exactly: `person-address-in-use`, `last-administrator`, `cannot-change-yourself`, `person-not-invitable`, `person-not-joined`, `invite-email-failed`. Validation answers the house 400 `validation-failed` with field messages in `errors`.

## Review Focus

1. Two administrators demoting or deactivating each other at the same moment: the dealership must keep one Active administrator (Task 3, concurrency test).
2. An address that differs only by case or surrounding spaces from an existing person's: refused as in use, not created twice (Task 3).
3. The email provider failing or timing out during an invite: the person exists, the answer says the email was not sent, a second "Send again" works and voids the first link (Task 3).
4. A person deactivated while signed in with an open chat connection: refused and disconnected within the existing window; the colleague sees them read-only (Task 6, end to end).
5. Staff viewing as the dealer calling any People write directly: refused by the server, not only hidden by the web (Task 3 server test, Task 4 web test).

---

### Task 1: Production sender for account emails (U16)

**Files:** builder locates `IAccountEmailSender`, `LoggingAccountEmailSender`, `DevelopmentMailFolder`, `IdentitySetup`, `StartupValidation`, and the SendGrid client in `DealerPlatform.Messaging`.

**Interfaces:**
- Consumes: `IAccountEmailSender.SendAsync(AccountEmail email, CancellationToken ct)`; `AccountEmail(AccountEmailKind kind, string to, string link)`.
- Produces: a production `IAccountEmailSender` registered when the platform email settings are present; options class `Account:Email` with `Provider` ("SendGrid"), `FromAddress`, `FromName`, and the API key read from the existing secret configuration path (never a literal in a file).

- [ ] Tests first: sends the right recipient, subject and a body containing the link for each `AccountEmailKind`; provider 4xx/5xx/timeout surfaces as a failure the callers already handle; the key and the link never appear in logs; start-up outside Development fails with a clear message when the settings are missing; Development keeps the folder sender.
- [ ] Implement, reusing the Messaging SendGrid client if it can be used without a tenant; otherwise a minimal typed HttpClient sender.
- [ ] Plain-text and simple HTML bodies in the platform's voice; wording in one file.
- [ ] Document the settings in `docs/operations/admin-console.md` (go-live checks) and the README's development note.
- [ ] Commit.

### Task 2: People read model and shared invitation sending

**Interfaces:**
- Produces: `GET /api/admin/people` [adminListPeople] returning `PersonView { id, displayName, email, state: "Invited"|"Active"|"Deactivated", isYou, isAdministrator, invitationExpiresAt?, invitationWithdrawn, stores: [{ rooftopId, roleIds[] }] }`; `GET /api/admin/people/options` [adminGetPeopleOptions] returning `{ stores: [{ id, name }], roles: [{ id, name, description }] }` with Group Admin left out; `InvitationSender.SendAsync(tenant context, userId, ct)` returning sent / email-failed, used by the staff console's `resendInvite` and by Task 3.
- `isAdministrator` = holds the Group Admin role at every store of the dealership (same rule as `/api/me` `isTenantAdmin`, computed for each person).

- [ ] Tests first: list shows the first administrator as Active, administrator, `isYou`; an Invited person with expiry; a Disabled never-linked person as Deactivated with `invitationWithdrawn`; another dealership's people never appear; options list nine roles and every store; a non-administrator gets 403; view-as (read) is allowed.
- [ ] Role descriptions: one table in code keyed by template code, one plain sentence each.
- [ ] Extract invitation sending from `OpsEndpoints` into the shared service without changing `resendInvite` behaviour (its existing tests stay green).
- [ ] OpenAPI snapshot and `schema.d.ts`. Commit.

### Task 3: People writes, guards, audit, limit

**Interfaces:**
- Produces: `POST /api/admin/people` [adminInvitePerson] body `{ email, displayName, administrator, assignments: [{ rooftopId, roleIds[] }] }` → 201 `{ person: PersonView, invitationSent }`; `PUT /api/admin/people/{id}` [adminUpdatePerson] body `{ displayName, administrator, assignments }` → 200 `PersonView`; `POST /{id}/invitation` [adminSendInvitation] → 204; `POST /{id}/deactivate` [adminDeactivatePerson] → 204; `POST /{id}/reactivate` [adminReactivatePerson] → 204.
- Rules: U3 to U9 of the spec. Deactivate on an Invited person is "withdraw" (Disabled, link voided). `invitation` on a withdrawn person returns them to Invited. Reactivate applies only to a person who has accepted.

- [ ] Tests first, one per rule: each endpoint's success; each error code in Global Constraints; 400 `validation-failed` cases (bad address, empty name, unknown store or role, Group Admin passed as a role id, nothing assigned); case and space variants of an existing address; hourly limit (21st is 429, with Redis down the existing fail-open rule); email failure leaves the person created with `invitationSent: false`; send again voids the earlier token; accepted invitation yields an Active person with exactly the assigned roles.
- [ ] Guard tests: last Active administrator cannot be deactivated or demoted (an Invited administrator does not count); cannot deactivate or demote yourself; two administrators demoting each other concurrently (many iterations) never leave zero.
- [ ] Impersonation: every write refused under view-as.
- [ ] Audit: one row per change with before and after role names per store; no token; shown by `adminListHistory` (extend its allow-list and its wording data: invited, invitation sent again, invitation withdrawn, invited again, name changed, roles changed, made administrator, no longer administrator, deactivated, reactivated).
- [ ] Permission cache invalidated for the changed person as existing role changes do.
- [ ] OpenAPI snapshot and `schema.d.ts`. Commit.

### Task 4: Web: People list, menu entry, view-as

**Interfaces:**
- Consumes: Task 2 operations. Produces: route `/admin/people` (and `/view-as/{tenantId}/people`), `adminPages` entry `people` labelled "People" after Overview; MSW fixtures `src/test/fixtures/people.ts` (a fake people server other tasks reuse); query keys under `["admin", "people"]`.

- [ ] Tests first: three groups with counts, empty groups hidden; name sort; filter box by name or address; "You" and "Administrator" marks; Invited row shows "Invitation expires 20 Dec 2026" or "Invitation expired"; withdrawn shows "Invitation withdrawn"; loading, failed with retry, and the one-person state ("You are the only person here. Invite a colleague."); under view-as no "Invite a person" control and no write request; axe clean.
- [ ] Implement with existing `src/ui` parts. Commit.

### Task 5: Web: invite page, person page, History wording

**Interfaces:**
- Consumes: Task 3 operations and Task 4 fixtures. Produces: `/admin/people/invite`, `/admin/people/{id}`; shared `RoleAssignments` component (per-store role checkboxes; single list with one store).

- [ ] Tests first, invite: field errors from 400 `validation-failed`; `person-address-in-use` links to the existing person; nothing-assigned error; success notice on the list; "email could not be sent" notice with "Send again"; 429 wording; double submit sends once.
- [ ] Tests first, person: each state's actions (Invited: send again, withdraw; Active: edit, deactivate; Deactivated: reactivate or invite again); last-administrator switch disabled with the reason; no deactivate on yourself; server refusals `last-administrator` and `cannot-change-yourself` explained; confirm dialogs for withdraw and deactivate; "changes apply within a minute" note after saving roles of an Active person; not found; read-only under view-as.
- [ ] History page renders the ten new entries in the dealer's words.
- [ ] Commit.

### Task 6: End to end, guides

- [ ] `e2e/people.spec.ts` on the real stack: administrator invites a colleague as Salesperson; the invitation email appears in the development mail folder; the colleague accepts and lands on `/chat`; the administrator sees them Active; colleague chat both directions without reload (reuse `e2e/support/chat.ts`); administrator deactivates the colleague; the colleague's next request is refused and the administrator sees the conversation read-only; History shows the entries. Trace off; tokens never in step titles; test dealer closed in `afterAll`; within the sign-in limits.
- [ ] Keyboard-only pass of invite and person pages; axe at 1280 and 1024 px.
- [ ] Guides: `docs/operations/dealer-admin.md` (People), `admin-console.md` (operations, guards, limits, email settings), `chat.md` and README (colleague chat now has people); remove the "only its first administrator" statements where no longer true.
- [ ] Run `npm run e2e` and `npm run e2e:build`; save logs in the plan workspace. Commit.

### Task 7: Mockups

- [ ] Draw every People screen and state on the design canvas (list with all three groups, one-person state, filter with no match, loading, failed; invite form empty, with errors, address in use, email not sent; person in each state, last-administrator guard, confirm dialogs, read-only under view-as; History with the new entries) using the generator scripts and the built wording.
- [ ] Add them to `website/screens.html` as a "People" group with descriptions; images in `website/images/mockups/` with thumbnails; update the Chat group's "nobody to talk to" sentence. Separate branch from main for the website; pull request only when the owner says so.
