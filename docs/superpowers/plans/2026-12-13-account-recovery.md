# Account Recovery Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** DealerDynamo staff can appoint or invite a dealership administrator, and an administrator or staff can reset a dealership person's two-factor, all audited and shown in the dealer's History.

**Architecture:** One identity-side reset operation reused by a new dealer endpoint under `/api/admin/people` and by new staff endpoints under `/ops/tenants/{tenantId}`. Staff people operations run under the dealership's existing People lock, take a required reason, and reuse the dealer-side rules. The web adds one action to the person page and grows the staff dealer page's invitations section into "People and access".

**Tech Stack:** ASP.NET Core (.NET 10), ASP.NET Core Identity, EF Core on SQL Server with row-level security, Redis rate limiting, React 19 + TypeScript, MSW, Vitest, Playwright.

**Spec:** `docs/superpowers/specs/2026-12-13-account-recovery-design.md` (calls R1 to R12). The spec is the authority.

## Global Constraints

- Nothing here works while staff "view as" a dealer: no endpoint carries `AllowImpersonatedWrite`; the "view as" allow-list stays at exactly twelve operations.
- Staff endpoints are operators only (`/ops`), require `reason` (1 to 500 characters, trimmed), write an audit row holding the operator and the reason, and refuse a Closed dealer with 409 `tenant-closed`.
- The dealer's History shows staff actions as "DealerDynamo staff" and never shows a reason or an operator. Staff are never named to a dealer.
- Staff see of a dealership's people only: userId, displayName, state, isAdministrator, joined. Never an address or roles.
- A reset removes the authenticator and every recovery code, turns two-factor off, and changes the security stamp. It never changes the password. No authenticator key, recovery code, token or link is returned, logged or audited.
- All people changes run under the dealership's People lock (`LockPeopleAsync`), 1205 retried up to 3 times, 503 when busy; the dealer-side caller is re-checked inside the lock.
- Limits, exactly: 10 two-factor resets per dealership per hour, dealer and staff together, 429 with Retry-After, counted inside the lock after every refusal; staff invitations do not count toward the 20-an-hour invitation limit.
- Error codes, exactly: `person-not-joined`, `cannot-change-yourself`, `person-not-active`, `person-address-in-use`, `tenant-closed`, `invite-email-failed`.
- Frozen `Sql/*.sql` and applied migrations are never edited. Public repository: example.com fixtures, made-up names, no realistic credentials. No em dashes. Dates like 13 Dec 2026. No real waits in unit tests; a rule that cannot be written test-first gets a recorded kill check. .NET build 0 warnings. OpenAPI snapshot and `schema.d.ts` regenerated after API changes.
- Web keeps its own `src/ui` components.

## Review Focus

1. A reset racing a sign-in in progress (password accepted, code step pending) or an open session: the old authenticator and old recovery codes must stop working and open sessions must end (Task 1).
2. A reset for a person whose account is shared state with nothing else: confirm one account maps to one person, and that a reset for person A can never touch another dealership's person or a staff account (Task 1).
3. The notice email failing: the change stands, the caller is told, nothing is retried silently, and no email content reaches a log (Tasks 1, 2).
4. Staff making an administrator of someone who was deactivated or withdrawn a moment earlier, or inviting an address that was invited by the dealer a moment earlier (Task 2, concurrency under the lock).
5. Any of the new dealer or staff writes attempted under "view as", by a non-administrator, by a Disabled user with a live cookie, or against another dealership's id (Tasks 1, 2).

---

### Task 1: Two-factor reset: identity operation and the dealer endpoint

**Interfaces:**
- Produces: an identity-side `TwoFactorReset.ResetAsync(personRef, ct)` returning Reset / NotJoined (the builder decides how the person's account is reached given the application login cannot read `IdentityProviderSubject`; a narrow routine, no broad grant); `POST /api/admin/people/{id}/two-factor-reset` [adminResetPersonTwoFactor] -> 200 `{ noticeSent: boolean }`; audit action `People:TwoFactorReset`; History entry kind for it; `PeopleResetLimit` (10 per hour per dealership) reused by Task 2; `SecurityNotices.SendAsync(kind, person, ct)` for the notice email, reused by Task 2.

- [ ] Tests first: after a reset the old authenticator code and every old recovery code are refused; the next password sign-in answers `mfaEnrollmentRequired`; an open session is refused after the stamp revalidation; the password still works; resetting twice is harmless; a person who has not joined answers 409 `person-not-joined`; yourself answers 409 `cannot-change-yourself`; unknown or other-dealership id answers 404; a non-administrator, a demoted administrator with warm caches, and any caller under view-as are refused with nothing changed; the 11th reset in an hour is 429 and changes nothing; a notice email failure answers 200 with `noticeSent: false` and the reset stands; no key, code or address in any log, problem body or audit row; History shows "reset {person}'s two-factor" with the administrator's name.
- [ ] Notice email wording for a reset and for "made administrator" in the one wording file (platform voice, no staff names, says to contact their administrator or DealerDynamo if unexpected).
- [ ] OpenAPI snapshot and `schema.d.ts`. Commit.

### Task 2: Staff operations

**Interfaces:**
- Consumes: Task 1's reset, limit and notices; the existing invite rules and `InvitationSender`; `LockPeopleAsync`.
- Produces: `GET /ops/tenants/{tenantId}/people` [listTenantPeople] -> `[{ userId, displayName, state, isAdministrator, joined }]`; `POST .../people/{userId}/administrator` [makeTenantAdministrator] body `{ reason }` -> 200 `{ noticeSent }`; `POST .../administrators` [inviteTenantAdministrator] body `{ email, displayName, reason }` -> 201 `{ userId, invitationSent }`; `POST .../people/{userId}/two-factor-reset` [resetTenantPersonTwoFactor] body `{ reason }` -> 200 `{ noticeSent }`. Audit actions `Ops:MakeAdministrator`, `Ops:InviteAdministrator`, `Ops:ResetTwoFactor` with operator and reason. History shows each as "DealerDynamo staff".

- [ ] Tests first: each success; reason missing, blank or over 500 characters is a validation error; Closed dealer 409 `tenant-closed`; make administrator on Invited, Deactivated or withdrawn person 409 `person-not-active`, on an existing administrator 200 with no change and no audit row; invite with the dealer's address rules, in-use refusal with `personId`, email failure answering 201 with `invitationSent: false`; staff invitations not counted toward the dealer's hourly invitation limit; staff resets counted toward the reset limit with the dealer's; the list never contains an address or a role and never another dealership's people; every operation refused for a non-operator and with an impersonation header; History entries read as staff and never contain the reason or operator; audit rows contain both.
- [ ] Concurrency under the lock: dealer deactivates a person while staff make them administrator; dealer and staff invite the same address at once (one success, one in-use, never two rows).
- [ ] OpenAPI snapshot and `schema.d.ts`. Commit.

### Task 3: Web: reset on the dealer's person page

- [ ] Tests first: "Reset two-factor" shown only for an Active person who is not you, and never under view-as; confirm dialog; success notice; the "email could not be sent" variant; each refusal explained (`person-not-joined`, `cannot-change-yourself`, 403, 404, 429 with minutes, 503); left-page toasts follow the existing rule (unknown outcome says "could not confirm"); single flight; focus rules as the other actions; History renders the new entry for an administrator and for staff, and the staff "made administrator" and "invited as an administrator" entries.
- [ ] Fake people server gains the reset and mirrors the server's order of checks and limit. Commit.

### Task 4: Web: staff console "People and access"

- [ ] Tests first: section replaces "Administrator invitations" on the staff dealer page and is hidden for Closed; pending administrators with "Send invitation again" unchanged; "Invite an administrator" dialog (name, address, reason) with field errors, in-use, email-not-sent and success; people list with "Make administrator" for Active non-administrators and "Reset two-factor" for anyone who has joined, each through a reason dialog; every outcome shown in place and focused; refusals explained; single flight; nothing of it under view-as or for a dealer; no address anywhere in the list; axe clean.
- [ ] Commit.

### Task 5: End to end, guides

- [ ] E2E on the real stack: (a) a dealership whose only administrator is deactivated by raw setup has nobody able to open People; staff invite a new administrator with a reason; the email arrives; they accept and open People; History shows the staff entry. (b) Staff make an Active colleague an administrator; the colleague sees Administration after reload. (c) An administrator resets a colleague's two-factor: the colleague's open page is signed out, their old code is refused, they sign in with their password, set up a new authenticator and get new recovery codes; the notice email is in the mail folder. (d) Staff reset the administrator's own two-factor with a reason. No codes, keys or tokens in titles, failure messages or logs; trace off; test dealers closed in `afterAll`; within sign-in limits.
- [ ] Guides: staff-console.md (People and access, reasons, what the dealer sees), dealer-admin.md (Reset two-factor; what a colleague experiences; contact DealerDynamo when no administrator can help), admin-console.md (operations, limits, error codes; remove the "only administrator gone" and "no two-factor reset" gaps; state what remains), README. Spec gains an "As built" section if the build departed.
- [ ] Run `npm run e2e` and `npm run e2e:build`; save logs in the plan workspace. Commit.

### Task 6: Mockups

- [ ] Draw every new screen and state on the design canvas and add them to `website/screens.html` (separate website branch; pull request only when the owner says so): person page with Reset two-factor, its confirm dialog and notices; staff "People and access" with each dialog and outcome; History with the new entries.
