# Dealer Administration Area and "View as Dealer" (Plan 7) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A dealership's administrators sign in and see their own onboarding progress, contract limits, usage, approved lead sources and history, change their messaging settings and enter the keys of their own Twilio or SendGrid account; DealerDynamo staff can open that same area as the dealer, visibly and audited, to walk a dealer through it or change settings for them.

**Architecture:**
- **One area, two ways in.** The dealer administration screens live in `src/features/admin` and are written once. A dealership administrator reaches them at `/admin/...`. Staff reach the same screens at `/view-as/:tenantId/...` after starting an impersonation session. The screens never know which: they get everything through one `AdminAreaContext` (who is looking, which dealer, how to read and write).
- **The context decides what travels.** In dealer mode requests carry nothing extra. In view-as mode the context adds the two impersonation headers, and only to the requests the server allows them on. A runtime allow-list in the API client refuses the headers anywhere else, so a mistake in a screen cannot send them to a key write or to `/ops`.
- **The server stays the authority.** What staff may change while viewing as a dealer is the server's list (today: changing a dealer setting, nothing else). The screens hide what is not allowed; the server refuses it regardless.
- **Small server additions first** (Task 1), found by reading the code against the design: the area needs the dealer's name and stores, a usable history, a way to find and explain sessions, and a dealer's own "clear this store's value".

**Tech Stack:** unchanged from Plan 6: React 19, TypeScript (strict), Vite, React Router, TanStack Query, `openapi-typescript` + `openapi-fetch`, React Hook Form + Zod (jitless), Radix UI primitives, CSS Modules with the existing tokens, Vitest + Testing Library + MSW + `vitest-axe`, Playwright. Server: .NET 10, ASP.NET Core, Aspire 17 AppHost for local development.

**Spec:** `docs/superpowers/specs/2026-12-08-admin-console-design.md` (sections 7.1, 7.3, 7.5, 7.6, 7.7 and all of section 12). Mockups: `docs/design/admin-console/mockups/Keys.dc.html` (the provider keys screen, drawn while staff view as the dealer) and `Main.dc.html` (the "View as dealer admin" entry on a dealer row). Guides: `docs/operations/admin-console.md`, `docs/operations/staff-console.md`.

**Execution order:** 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11.

**Every screen task starts by reading the server.** Before writing code, the implementer reads the real endpoints the task consumes and reports any difference from this plan, with options, and waits for a ruling. Plan 6 found a difference in every task.

## Decisions this plan makes where the design and the code differ

The owner reviews these with the plan. Each says what it costs to change later.

1. **A dealer enters the Auth Token (and optional API key), not the Account SID.** The design says the dealer enters both. In the code staff save the Account SID when they set up the connection, and the dealer's key entry is checked against it. The keys screen shows "DealerDynamo set up this connection" and takes the token. *Changing it later: a new dealer-facing endpoint to create a connection; security review.*
2. **A dealer's keys do not switch a new connection on.** Staff switch it on in the staff console's Keys step, as today. The dealer's screen says "DealerDynamo will switch this on". *Changing it later: one server rule.*
3. **No users and roles screen.** The design's table of areas (7.1) does not list one, and the server has no users or roles API at all. *Adding it later: its own plan (server and screens).*
4. **"Usage and alerts" shows usage with its 80% and 100% marks.** There is no list of alerts on the server and no live push in the web app. *Adding live alerts later: the realtime hub client, which the chat project brings.*
5. **A Closed dealer's area cannot be viewed as the dealer.** The server needs a session to open the area and refuses sessions for Closed dealers (design section 12 already records "a session even to view"). "View as dealer" is not offered for a Closed dealer; staff use the staff console, which is read-only for Closed. *Changing it later: a server rule for read-only sessions.*
6. **While viewing as a dealer, staff can change dealer settings and nothing else.** They cannot clear a store's value (they do that in the staff console, with a reason), enter keys, or do anything outside the area. This keeps the server's write list at exactly one endpoint. *Widening later: one marker per endpoint, each a security decision.*
7. **Dealership users who are not administrators still see the placeholder page**, including general managers and sales managers, who may change settings through the API but have no screens until the CRM screens exist (design call 14).
8. **A session is kept in the browser tab's memory only.** Reloading the tab does not lose it: the app asks the server for the staff member's open session for that dealer and carries on. Nothing about a session is written to browser storage.
9. **Viewing does not extend itself.** The banner shows the time left; near the end staff choose "Stay 30 more minutes" (up to 8 hours from the start, the server's cap). When it ends, staff are returned to the staff console with a notice.

## Global Constraints

**Carried over (unchanged):**
- The repo is PUBLIC: no secrets, vault names, real domains, real phone numbers or tenant ids in committed files, including fixtures, MSW handlers, e2e specs and OpenAPI examples. Use `example.com`, `+15550100`-style numbers and obviously fake keys that are not shaped like real provider keys.
- Provider secrets are write-only: sent once, never read back, stored, logged or echoed; never in React state after the request, in a cache, the URL, router state, browser storage, error text or an announcement. Key inputs are `type="password"`, `autocomplete="new-password"`, cleared after every submit.
- No PII or secrets in logs, the browser console or thrown errors.
- Web: screens read through `readApi` (GET only) and write only through `useAppMutation`; no raw `fetch`; no inline styles (CSP `style-src 'self'`, no `unsafe-eval`); injected clocks, no real clock in feature folders that compute dates (`src/features/admin` joins `limits` and `onboarding` under that lint rule); unit tests never use real waits.
- Writes send `If-Match` from the version pinned when the panel opened, never from live props; 412 and 428 keep the typed input and explain; a form with typed input is never unmounted by a background re-read; one write per change; a busy panel resets on unmount.
- Session rules of Plan 6: results arriving after sign-out are silenced; the query cache is cleared on arrival at sign-in; cross-tab sign-out and sign-in are propagated.
- Server: tenant isolation by RLS, grants through the `security.*` manifests (direct grants only for roles the manifest cannot reach, documented in `src/DealerPlatform.Data/Sql/README.md`), no `EXECUTE AS OWNER`, frozen `Sql/*.sql` and existing migrations never edited, roll-forward migrations with `Down`, no PII in logs. .NET build: 0 warnings. After any API change: regenerate `src/DealerPlatform.Web/openapi/v1.json` and `src/api/schema.d.ts`.
- WCAG 2.1 AA; focus moves only for the person's own actions; changes announced once; states in words, not colour alone. Works from 1280 px down to 1024 px. Plain wording, no em dashes; dates as `9 Dec 2026`.

**New in this plan (exact values):**
- **The impersonation write list stays exactly one endpoint: `PUT /api/settings/{key}`.** No task adds `AllowImpersonatedWrite` anywhere.
- Impersonation headers: `X-Impersonate-Tenant: <tenant id>` and `X-Impersonation-Session: <session id>`, always both, sent only on `GET /api/admin/*`, `GET /api/settings` and `PUT /api/settings/{key}`. Never on `/ops/*`, `/api/account/*`, `/api/me`, `PUT /api/admin/connections/{id}/secret` or `DELETE /api/settings/{key}`. The client enforces this at runtime and a config test proves it.
- The session id lives in memory only. It is never written to `localStorage`, `sessionStorage`, a cookie, the URL or a log.
- Every impersonated request, reads included, writes an audit row on the server. In view-as mode: no polling, no refetch on window focus, `staleTime` 5 minutes, reads only for the page on screen.
- Query keys for the area start with `["admin", mode, tenantId, sessionId ?? "self"]`. Stopping a view, losing a session, switching dealer and signing out remove every `["admin"]` query.
- Routes: dealer `/admin`, `/admin/onboarding`, `/admin/providers`, `/admin/settings`, `/admin/limits`, `/admin/usage`, `/admin/history`. Staff `/view-as/:tenantId` and the same seven sub-paths. `/admin` and `/view-as` are not server prefixes (the reserved-prefix test keeps that true).
- Session timing (server): 30 minutes, renewable only before it expires, only by the staff member who started it, up to 8 hours from its start. The banner warns at 5 minutes left.
- Wording for the dealer is the dealer's voice ("your Twilio account", "DealerDynamo will..."), never the staff guide's ("the dealer..."). Onboarding messages come from the server's `message`; the app does not reword reason codes for dealers except for key entry refusals, whose words are listed in Task 8 and coupled to the server by a config test.

**Commits** end with:
```
Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
Claude-Session: https://claude.ai/code/session_01EXwUJSfHAVhcEZtD4x7jAz
```

## Review Focus

1. **A provider key and a staff member in the same room.** Expect no key field at all while viewing as a dealer, the impersonation headers never on the key write even if a screen tried, and the server's refusal shown plainly if it ever comes. *(Task 2 `Impersonation_headers_are_refused_outside_the_allow_list`; Task 8 `No_key_entry_while_viewing_as_the_dealer`.)*
2. **One dealer's figures on another dealer's screen.** Staff stop viewing dealer A and open dealer B, or sign out and a dealer signs in on the same browser. Expect nothing of A on screen or in the cache. *(Task 2 `Leaving_the_area_removes_its_cached_data`; Task 10 `Switching_dealer_never_shows_the_previous_dealers_data`.)*
3. **A session that ends while staff are typing.** It expires, or another staff member ends it. Expect the next request's refusal to stop the view, say why, keep nothing half-saved, and return to the staff console; never a sign-out, never an error page. *(Task 10 `A_session_ended_elsewhere_stops_the_view_and_says_why`.)*
4. **A reloaded or duplicated tab.** Expect the view to carry on with the same session, not a second session and not a dead end. *(Task 10 `Reload_resumes_the_open_session`.)*
5. **A dealership user who is not, or is no longer, an administrator.** Expect the placeholder page, no flash of the area, and a plain "you no longer have access" if the right is removed mid-visit. *(Task 3 `Non_admin_sees_the_placeholder`, `Losing_admin_mid_visit_is_explained`.)*

---

## File Structure

**Server**
- `src/DealerPlatform.Api/Endpoints/Admin/AdminEndpoints.cs`: overview gains name and stores; history gains what changed; usage for all stores.
- `src/DealerPlatform.Api/Endpoints/Settings/SettingsEndpoints.cs`: a dealer's clear of a store value.
- `src/DealerPlatform.Api/Endpoints/Ops/OpsImpersonationEndpoints.cs`, `src/DealerPlatform.Api/Auth/ImpersonationSessions.cs`, `TenantResolutionMiddleware.cs`: list open sessions; reason codes on an invalid session.
- `src/DealerPlatform.Api/OpenApi/OpenApiSetup.cs`: the ownership enum.
- Tests beside the existing ones (`AdminEndpointTests`, `SettingsEndpointTests`, `ImpersonationSessionTests`, `OpenApiSnapshotTests`).

**Web app** (`src/DealerPlatform.Web/src`)
- `api/client.ts`: the impersonation header allow-list. `api/impersonation.ts`: header names and the allow-list table.
- `features/admin/area/`: `AdminAreaContext.ts`, `DealerAdminProvider.tsx`, `ViewAsProvider.tsx`, `useAdminQuery.ts`, `useAdminMutation.ts`, `adminKeys.ts`, `AdminShell.tsx`, `useAdminOverview.ts`.
- `features/admin/onboarding/`, `providers/`, `settings/`, `limits/`, `usage/`, `history/`: one page each with its tests.
- `features/viewas/`: `StartViewAsDialog.tsx`, `ViewAsBanner.tsx`, `useViewAsSession.ts`, `sessionStore.ts`.
- `app/routes.tsx`, `app/paths.ts`, `app/RequireStaff.tsx` (role guard gains "dealerAdmin"), `app/returnPath.ts`.
- `test/fixtures/admin.ts`: the fake dealer administration server, with its own tests.
- `config/adminAreaPaths.test.ts`, `config/impersonationHeaders.test.ts`, `config/dealerReasonWords.test.ts`.
- `e2e/dealer-admin.spec.ts`, `e2e/view-as.spec.ts`.

**Docs**
- `docs/operations/dealer-admin.md` (new, for dealership administrators), `docs/operations/staff-console.md`, `docs/operations/admin-console.md`, `README.md`, the design's final dated section.

---

### Task 1: Server additions the area needs

**Files:**
- Modify: the server files listed under File Structure; `src/DealerPlatform.Web/openapi/v1.json`, `src/api/schema.d.ts`; `docs/operations/admin-console.md`
- Test: `tests/DealerPlatform.Crm.Tests/Api/AdminEndpointTests.cs`, `SettingsEndpointTests.cs`, `tests/DealerPlatform.Platform.Tests/.../ImpersonationSessionTests.cs`, `OpenApiSnapshotTests.cs`

**Interfaces (produces):**
- `GET /api/admin/overview` adds `name: string` (the dealer's name) and `rooftops: [{ rooftopId: string, name: string }]` (every store of the dealer, by name). Nothing else changes.
- `GET /api/admin/usage/stores` (`adminGetUsageByStore`): `[{ rooftopId: string | null, usage: AdminUsageView[] }]`, the group entry first, then one per store; the same figures as the existing per-store call. One request, so one audit row under a session.
- `GET /api/admin/history` rows add `settingKey: string | null`, `rooftopId: string | null` and `what: "Setting" | "ContractLimit" | "Connection" | "AccountStatus" | "StaffView"`. One row per change: when a staff change wrote both an entity row and an `Ops:` row, only one is returned. No values, no reasons, no staff names: `actor` stays as it is.
- `DELETE /api/settings/{key}?rooftopId=` (`clearSetting`): a dealer clears a store's own value back to the group value. Requires `crm.configure` at that store, `If-Match` (428 without, 412 stale), a Dealer-tier key whose scope allows a store value; `rooftopId` is required (a group value cannot be removed: 400 `errors.rooftopId`); 404 when the store has no value of its own; the same quiet-hours pair check as the staff clear. 204. **Not** marked `AllowImpersonatedWrite`.
- `GET /ops/tenants/{tenantId}/impersonation` (`listImpersonationSessions`): the open (started, not ended, not expired) sessions for that dealer: `[{ sessionId, startedAt, expiresAt, mine: boolean }]`. Operator policy; the impersonation header is refused as on every `/ops` route. No staff names or reasons.
- An invalid session answers 403 as today, now with `reasonCode`: `impersonation-expired`, `impersonation-ended`, `tenant-closed`, or `impersonation-invalid` (anything else: wrong dealer, another staff member's session, unknown id). The status, title and the absence of detail about other people's sessions do not change.
- The OpenAPI document says `AdminConnectionView.ownership` is `"Managed" | "Dealer"`, which is what the server sends.

- [ ] **Step 1: Write the failing tests**
  - `Overview_names_the_dealer_and_every_store`; `Overview_under_a_session_is_the_same`.
  - `Usage_by_store_matches_the_single_store_reads`; `Usage_by_store_never_includes_another_dealers_store`.
  - `History_says_what_changed_once`: a staff setting change through `/ops`, a dealer setting change, a contract limit change, a status change and a session start and end give one row each, with `what`, and `settingKey` and `rooftopId` where they apply; `History_never_carries_values_reasons_or_staff_names`.
  - `Dealer_clears_a_store_value_back_to_the_group_value`; theory `Clear_refusals` (no `If-Match` 428, stale 412, no store value 404, missing `rooftopId` 400, Operator-tier key 403, store outside the caller's stores 404, the quiet-hours pair rule); `Clear_is_refused_under_an_impersonation_session` (403, nothing deleted, the row version unchanged).
  - `Open_sessions_are_listed_with_mine_marked`; `Ended_and_expired_sessions_are_not_listed`; `Listing_refuses_the_impersonation_header`; `Listing_another_dealers_sessions_shows_none_of_this_dealers`.
  - Theory `Invalid_session_says_why`: expired, ended, dealer Closed, another operator's session, unknown id, wrong dealer.
  - `Impersonated_write_list_is_exactly_one_endpoint`: enumerate the endpoint metadata; exactly `PUT /api/settings/{key}` carries the marker.
  - `OpenApi_ownership_enum_matches_what_is_sent`; the snapshot test passes after regeneration.
- [ ] **Step 2:** Run the three filters (`AdminEndpointTests`, `SettingsEndpointTests`, `ImpersonationSessionTests`). Expected: the new tests FAIL.
- [ ] **Step 3:** Implement. Promote the private test helpers the later web tasks cannot use anyway but later server tests will (`StartSessionAsync`, dealer-owned connection set-up) to the shared test project.
- [ ] **Step 4:** Run the Crm, Platform and Data suites; `dotnet build` 0 warnings; regenerate the snapshot and `schema.d.ts`; `npm run check:api && npm run typecheck`.
- [ ] **Step 5:** Commit `feat(api): dealer administration reads, a dealer's clear, and findable impersonation sessions`.

### Task 2: The area's foundation in the web app

**Files:**
- Create: `src/api/impersonation.ts`; `src/features/admin/area/*`; `src/test/fixtures/admin.ts` (+ test); `config/adminAreaPaths.test.ts`, `config/impersonationHeaders.test.ts`
- Modify: `src/api/client.ts`, `eslint.config.js`

**Interfaces:**
- Consumes: `readApi`, `useAppMutation`, `currentSessionGeneration`, the generated types.
- Produces:
  - `impersonationHeaderAllowList`: the exact method-and-path pairs from Global Constraints. `client.ts` throws `ImpersonationHeaderError` before sending when a request carries either header and is not on the list, or carries only one of the two. The check reads the final request (method, path template), not the caller's intent.
  - `AdminAreaContext`: `{ mode: "dealer" | "viewAs"; tenantId: string; sessionId: string | null; viewerName: string | null; canEnterKeys: boolean; canChangeSettings: boolean; canClearStoreValues: boolean }`. Dealer mode: all three true. View-as mode: `canEnterKeys` false, `canChangeSettings` true, `canClearStoreValues` false.
  - `useAdminQuery(operation, params, options)`: reads through `readApi`, adds the headers in view-as mode, builds the key with `adminKey(context, ...)`, and in view-as mode sets `staleTime` 5 minutes, `refetchOnWindowFocus: false`, no interval.
  - `useAdminMutation(...)`: wraps `useAppMutation`; adds the headers only for operations on the allow-list; for any other write in view-as mode it throws before sending.
  - `DealerAdminProvider` (dealer mode, from `useAuth().user`) and the context shape `ViewAsProvider` will fill in Task 10 (a test double is enough here).
  - `removeAdminQueries(queryClient)`; called on sign-out arrival (existing cache clear covers it), on leaving the area, on stop and on dealer change.
  - `useAdminOverview()`: `adminGetOverview` with the name and stores from Task 1.
  - `fakeAdminServer(options)`: MSW handlers for every `/api/admin` route, `GET`/`PUT`/`DELETE /api/settings`, matching the real server's status codes, reason codes and order of checks; it records which requests carried impersonation headers and refuses as the server does (a key write or a clear with headers: 403).
  - Lint: `src/features/admin/**` may import only `useAdminQuery`/`useAdminMutation` for requests (not `readApi` or `useAppMutation` directly), and joins the no-real-clock rule.

- [ ] **Step 1: Write the failing tests**
  - `Impersonation_headers_are_refused_outside_the_allow_list` (Review Focus 1): theory over the key write, the clear, three `/ops` routes, `/api/me`, `/api/account/logout`; nothing reaches the network.
  - `One_header_without_the_other_is_refused`.
  - `Dealer_mode_sends_no_impersonation_headers`; `View_as_mode_sends_both_on_allowed_requests`.
  - `View_as_reads_do_not_refetch_on_focus_or_poll`.
  - `Leaving_the_area_removes_its_cached_data` (Review Focus 2).
  - `A_write_outside_the_allow_list_in_view_as_mode_is_not_sent`.
  - `config/adminAreaPaths.test.ts`: every `/api` or `/ops` path literal under `src/features/admin` starts with `/api/admin/` or `/api/settings`; the folder never names a header.
  - `config/impersonationHeaders.test.ts`: the allow-list equals the operations whose OpenAPI entry documents the two headers, minus none, plus none; the key write and the clear are not on it.
  - Fixture tests: one per refusal the fake server models.
- [ ] **Step 2:** Run `npm test -- src/api src/features/admin config`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): dealer administration area foundation and the impersonation header allow-list`.

### Task 3: Dealer sign-in routing, the area's shell and the overview

**Files:**
- Create: `src/features/admin/area/AdminShell.tsx`, `src/features/admin/AdminHomePage.tsx`, tests
- Modify: `src/app/routes.tsx`, `paths.ts`, `RequireStaff.tsx`, `returnPath.ts`, `Shell.tsx` (share the menu and focus handling, do not fork them), `features/placeholder/DealerUserPlaceholderPage.tsx`

**Interfaces:**
- Consumes: `useAuth()` (`user.isTenantAdmin`), `useAdminOverview`.
- Produces:
  - `RequireRole` accepts `needs: "dealerAdmin"`. A dealership administrator's home is `/admin`; any other dealership user's home stays `/welcome`. An administrator who opens `/welcome` goes to `/admin`; a non-administrator who opens `/admin/...` goes to `/welcome`.
  - `paths.admin.*` and `paths.viewAs(tenantId).*` built from one table of the seven pages, so the two trees cannot drift.
  - `AdminShell`: the dark side menu with the dealer's name and "Admin" (from the overview), the entries Onboarding progress, Messaging providers, Messaging settings, Contract and limits, Usage, History, the disabled "Chat with DealerDynamo (coming)", the signed-in person and Sign out (dealer mode only). It renders a slot above the page for the view-as banner (Task 10).
  - `AdminHomePage` (`/admin`): the dealer's name, account status in words with the trial end day (read by UTC date, the Plan 6 rule), and per channel "Managed by DealerDynamo" or "Your own account" and "Live" or "Not live yet", each linking to its page.
  - A 403 `forbidden` from any area read in dealer mode (the right was removed) shows "You no longer have access to the administration area" with a link home, and re-reads `/api/me`; a 403 `tenant-access-denied` follows the existing access-denied handling.

- [ ] **Step 1: Write the failing tests:** `Admin_lands_on_the_area_after_sign_in`; `Non_admin_sees_the_placeholder` (no area request is made) (Review Focus 5); `Admin_opening_welcome_is_sent_to_the_area`; `Return_path_into_the_area_is_kept_for_an_admin_only`; `Menu_shows_the_dealers_name_and_seven_entries`; `Overview_shows_status_and_each_channel`; `Trial_end_is_read_by_UTC_date`; `Losing_admin_mid_visit_is_explained` (Review Focus 5); `Staff_cannot_open_the_dealer_paths` (staff at `/admin` go to `/dealers`); `Page_change_moves_focus_to_the_heading`; axe clean.
- [ ] **Step 2:** Run the tests. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): dealer administrators sign in to their own area`.

### Task 4: Onboarding progress (read-only)

**Files:** Create `src/features/admin/onboarding/OnboardingProgressPage.tsx`, `progressModel.ts`, tests.

**Interfaces:**
- Consumes: `adminGetOnboarding` (`AdminStepView`: `step`, `status`, `updatedAt`, `hasProfile`, `adopted`, `reasonCode`, `message`), `useAdminOverview` (store names, account mode per channel).
- Produces: one page with a section per channel (Texting, Email) and, inside it, the group's steps then each store's, by store name. Each step: its dealer-facing name, its status in words (the six statuses), when it last changed, and the server's `message` when there is one. No actions of any kind. A line at the top of each channel says who does what: "DealerDynamo staff run these steps. If a step needs something from you, it says so here." Steps that do not apply to the channel's account mode are not shown (reuse the staff catalog's mode rules through a shared, tested function; do not copy the table).
- Step names for dealers come from one map checked against the server's step list by the existing step coupling test, extended to this map.
- Dealer mode refreshes when the page is opened and with a "Refresh" button; no polling in either mode.

- [ ] **Step 1: Write the failing tests:** `Steps_are_grouped_by_channel_then_store_by_name`; `Each_status_has_its_words`; `Server_message_is_shown_as_given`; `No_step_has_a_control`; `Steps_of_the_other_account_mode_are_left_out`; `Unknown_step_from_the_server_is_shown_by_its_code_not_dropped`; `Refresh_reads_once`; `Empty_channel_says_not_in_your_contract`; axe clean.
- [ ] **Steps 2 to 4:** fail, implement, full web chain.
- [ ] **Step 5:** Commit `feat(web): dealers see their onboarding progress`.

### Task 5: Contract and limits, and approved lead sources (read-only)

**Files:** Create `src/features/admin/limits/AdminLimitsPage.tsx`, tests. Modify `src/features/limits/limitRows.ts` only to accept the slimmer dealer shape through a shared type (no behaviour change for staff; the staff tests must pass untouched).

**Interfaces:**
- Consumes: `adminListEntitlements` (`key`, `value`, `rooftopId`, `effectiveFrom`, `effectiveTo`), `adminListLeadSources`, `useAdminOverview`; the staff `limitCatalog` for labels and value formatting.
- Produces: the limits in effect, and any scheduled change with its start day, grouped as the staff page groups them, with store names; values in the same words as the staff page ("Unlimited", "Not included"). No change controls, no contract reference, no reasons. A closing line: "These come from your contract. To change them, talk to DealerDynamo." Below: "Approved lead sources" with each source's name and the day it was approved, and one line on what approval means for texting leads from that source; empty state "None yet".
- Dates follow the Plan 6 rules (a start at midnight UTC read by UTC date, any other start by local date).

- [ ] **Step 1: Write the failing tests:** `Limits_in_effect_and_scheduled_changes_are_shown_in_words`; `Store_limits_are_named_by_store`; `Nothing_can_be_changed_here`; `Approved_lead_sources_are_listed_with_their_day`; `Staff_limits_page_is_unchanged` (the existing suite); axe clean.
- [ ] **Steps 2 to 4:** fail, implement, full web chain.
- [ ] **Step 5:** Commit `feat(web): dealers see their contract limits and approved lead sources`.

### Task 6: Usage

**Files:** Create `src/features/admin/usage/UsagePage.tsx`, tests.

**Interfaces:**
- Consumes: `adminGetUsageByStore` (Task 1); `AdminUsageView` (`channel`, `periodStart`, `units`, `allowance`, `unlimited`, `blocksAtAllowance`, `crossed80At`, `crossed100At`).
- Produces: per store (and the group line when it has figures), per channel: this month's count, the allowance or "Unlimited", a `ProgressBar` with the figures in text, and notices in words: "Reached 80% on 9 Dec 2026", "Reached the allowance on ...". When `blocksAtAllowance` is true: "Sending stops when the allowance is reached"; when false with an allowance: "You are billed by your own provider; this is a guide only". The month is named with the note that it follows the store's own time zone. One read per visit; "Refresh" re-reads once.

- [ ] **Step 1: Write the failing tests:** `Usage_is_shown_per_store_and_channel_with_figures_in_text`; `Eighty_and_hundred_percent_marks_are_dated`; `Blocking_and_guide_only_are_told_apart`; `Unlimited_has_no_bar`; `One_request_per_visit`; axe clean.
- [ ] **Steps 2 to 4:** fail, implement, full web chain.
- [ ] **Step 5:** Commit `feat(web): dealers see their usage`.

### Task 7: Messaging settings

**Files:** Create `src/features/admin/settings/AdminSettingsPage.tsx`, `AdminSettingChangeForm.tsx`, `AdminClearStoreValue.tsx`, tests. Share with the staff screens only pure pieces (`settingCatalog`, `settingRows`, value inputs and their validation) by moving them to a neutral module both import; `src/features/settings` keeps its `/ops`-only test.

**Interfaces:**
- Consumes: `listSettings` (`GET /api/settings?rooftopId=`), `putSetting` (`{ rooftopId?, value }`, no reason), `clearSetting` (Task 1), `AdminAreaContext`.
- Produces:
  - The Dealer-tier settings, for the group and, with a store selector kept in `?store=`, for one store: value, where it comes from in words ("your group's value", "this store's own value", "the default", "limited by your contract"), and "Change" when `editable`. Operator-tier settings are shown read-only with "DealerDynamo sets this".
  - `AdminSettingChangeForm`: the same inputs and validation as the staff form, no reason field; pins the row version when opened; sends `If-Match` only when a row exists; 412 and 428 keep the input and offer Reload; an unchanged value is not sent; the summary sentence says exactly what will change and for which stores.
  - `AdminClearStoreValue` ("Use the group's value again", or "Use the default again" for store-only settings): shown only when `canClearStoreValues` and the store has its own value; pinned version; confirmation states the value that will apply afterwards.
  - View-as mode: "Change" works and the form carries a line "Recorded as DealerDynamo staff acting for the dealer, with the reason you gave when you started viewing"; the clear control is absent, with one line pointing to the staff console.
  - A 403 "cannot be changed at your level" from the server is shown in plain words and nothing else changes.

- [ ] **Step 1: Write the failing tests:** `Dealer_tier_settings_can_be_changed_and_operator_tier_cannot`; `Change_sends_no_reason_and_the_pinned_version`; `Stale_change_keeps_the_input_and_offers_reload` (version refetched behind the open form); `Unchanged_value_is_not_sent`; `Store_value_is_cleared_back_with_a_confirmation`; `Clear_is_absent_in_view_as_mode`; `View_as_change_sends_both_headers_and_says_how_it_is_recorded`; `Contract_limited_setting_says_so_and_cannot_be_turned_on`; `Quiet_hours_pair_rule_is_explained`; `Staff_settings_screens_are_unchanged` (existing suites and `settingsOpsOnly`); axe clean.
- [ ] **Steps 2 to 4:** fail, implement, full web chain.
- [ ] **Step 5:** Commit `feat(web): dealers change their messaging settings`.

### Task 8: Messaging providers (the dealer's keys)

**Files:** Create `src/features/admin/providers/ProvidersPage.tsx`, `DealerKeysForm.tsx`, `dealerKeyWords.ts`, tests; `config/dealerReasonWords.test.ts`. Generalise `src/features/onboarding/ConnectionKeysForm.tsx` only by extracting its field set, validation and clear-after-submit behaviour into a shared piece both forms use; the staff form's tests must pass untouched.

**Interfaces:**
- Consumes: `adminListConnections` (`id`, `channel`, `provider`, `rooftopId`, `ownership`, `status`, `secretHint`, `secretSetAt`, `secretSetBy`, `lastVerifiedAt`, `lastErrorCode`, `rowVersion`), `adminPutConnectionSecret` (`{ credentials }`, `If-Match` required; 400 with the reason in `errors.credentials` and a new ETag; 409 `account-changed` with a new ETag; 412/428 without one), `useAdminOverview`.
- Produces:
  - A card per channel, as the mockup: heading "Texting: your own Twilio account" or "Texting: managed by DealerDynamo" (same for Email with SendGrid), and a state pill in words (Keys verified, Keys needed, Keys not working, Waiting for DealerDynamo to switch this on, Switched off).
  - Managed channel: "DealerDynamo runs this account for you, so there are no keys to enter", when it goes live, and "Want to use your own provider? That is part of your contract. Ask DealerDynamo."
  - Dealer-owned connection (one card section per connection, named by store when it belongs to one): "DealerDynamo set up this connection" (decision 1), the key shown only as "Key ending 1234" or "No key saved yet", "Last changed 9 Dec 2026 by {name}", the last problem in the dealer's words, and "Enter keys" or "Replace keys".
  - `DealerKeysForm`: Twilio: Auth Token (required) and optional API key SID and secret, with the advice the staff guide gives; SendGrid: the API key, with the eight permissions it needs. `If-Match` from the version pinned at open; a refusal with a new ETag re-pins from the refusal; 412/428 re-read and say the connection changed. Secret fields `type="password"`, `autocomplete="new-password"`, cleared after every submit (accepted, refused, or no answer); the mutation holds no secret after the run. Refusal words come from `dealerKeyWords.ts` (one entry per code the server can answer on this route), in the dealer's voice with what to do in Twilio or SendGrid.
  - After the first keys on a Draft connection: "Your keys were accepted. DealerDynamo will switch this on." (decision 2).
  - View-as mode (`canEnterKeys` false): no button and no form; the mockup's note "While staff are viewing as you, keys can't be entered or replaced here. Staff replace keys from the staff console."
  - A channel that is dealer-owned by contract but has no connection yet: "DealerDynamo is setting up the connection. You will be able to enter your keys here."

- [ ] **Step 1: Write the failing tests:** `No_key_entry_while_viewing_as_the_dealer` (Review Focus 1: no button, no form, and no request can be produced); `Key_fields_are_cleared_and_never_persisted` (page text, query cache, mutation cache at the time of the request and after, router, both storages, every console method); `Rejected_key_shows_the_dealers_words_and_retry_uses_the_new_etag`; `Account_changed_is_explained`; `Stale_connection_is_re_read`; `Stored_key_shows_its_ending_only`; `Managed_channel_has_no_keys`; `First_keys_on_a_draft_connection_say_who_switches_it_on`; `Sendgrid_form_lists_the_eight_permissions`; `No_answer_keeps_nothing_and_says_so`; `config/dealerReasonWords.test.ts` (every code `ProviderConnectionService` and the admin key handler can answer has dealer words; none mention staff-only remedies); `Staff_keys_form_is_unchanged`; axe clean.
- [ ] **Steps 2 to 4:** fail, implement, full web chain.
- [ ] **Step 5:** Commit `feat(web): dealers enter the keys of their own provider account`.

### Task 9: History

**Files:** Create `src/features/admin/history/HistoryPage.tsx`, `historyWords.ts`, tests.

**Interfaces:**
- Consumes: `adminListHistory?take=` (`at`, `actor`, `what`, `settingKey`, `rooftopId`, `action`), `useAdminOverview`, `settingCatalog` labels.
- Produces: the latest 50 changes, newest first, each in one sentence built from `what`, the setting's label, the store's name and the actor ("DealerDynamo staff changed Quiet hours start for Example North Store", "You changed ...", "DealerDynamo staff started viewing your administration area"). An unknown `what` or key is shown by its code, never dropped. "Show more" reads up to 200. Times in the viewer's zone with the zone shown. No values and no reasons are shown because none are sent.

- [ ] **Step 1: Write the failing tests:** `Each_kind_of_change_reads_as_a_sentence`; `Staff_changes_are_attributed_to_DealerDynamo_staff`; `Unknown_kinds_are_shown_by_code`; `Show_more_reads_up_to_two_hundred`; axe clean.
- [ ] **Steps 2 to 4:** fail, implement, full web chain.
- [ ] **Step 5:** Commit `feat(web): dealers see the history of changes to their account`.

### Task 10: View as dealer

**Files:**
- Create: `src/features/viewas/*`, `src/features/admin/area/ViewAsProvider.tsx`, tests
- Modify: `src/app/routes.tsx`, `features/dealers/DealerListPage.tsx`, `features/dealers/DealerLayout.tsx`, `src/app/AuthProvider.tsx` (stop on sign-out and on a cross-tab session change)

**Interfaces:**
- Consumes: `startImpersonation` (`{ reason }` 1 to 500 characters; 201 `{ sessionId, expiresAt }`; 409 `tenant-closed`), `renewImpersonation` (200 `{ expiresAt }`; 409 `impersonation-expired`; 403 when not the starter), `endImpersonation` (204), `listImpersonationSessions` and the session reason codes (Task 1); everything from Tasks 2 to 9.
- Produces:
  - "View as dealer admin" on each dealer row and on the dealer page, for Trial, Active and Suspended dealers; for a Closed dealer it is absent, with a line on the dealer page saying why (decision 5).
  - `StartViewAsDialog`: the dealer's name, what viewing means ("You will see exactly what this dealer's administrator sees. What you change is recorded as staff acting for the dealer."), a required reason with its count, and Start. If the staff member already has an open session for this dealer (from the list), the dialog offers "Carry on viewing" without a new reason, and "End it". Single-flight; a lost response is followed by a read of the list before anything is sent again.
  - `/view-as/:tenantId/*` under the staff guard renders `ViewAsProvider` then `AdminShell` with the same seven pages. `ViewAsProvider` holds the session in memory (`sessionStore`, a module-level map by tenant id, never storage); with no session in memory it reads the list: a session of mine resumes; none shows the start dialog in place.
  - `ViewAsBanner`, always on screen and above everything: "You are viewing as {dealer}'s administrator. Changes are recorded as staff acting for the dealer.", the time left (injected clock, updated each minute, announced only at the 5-minute warning), "Stay 30 more minutes" from 5 minutes left (renew; shows the new end; at the 8-hour cap it says viewing must end and when), and "Stop and return to staff console" (ends the session, removes the area's cached data, goes to the dealer's page).
  - A Suspended dealer: a second line in the banner, "This dealer is Suspended. Settings can still be changed."
  - Any area request answered 403 with a session reason code stops the view at once: the cached data is removed, the session is forgotten, and staff land on the dealer's page with a notice in words for that code (expired; ended by someone else; the dealer was closed; no longer valid). A typed, unsaved setting is not sent and the notice says nothing was saved. This is never treated as a sign-out.
  - Expiry by the clock does the same without waiting for a request.
  - Signing out, a cross-tab sign-out or account change, and leaving `/view-as` by navigation all forget the in-memory session and remove the cached data; only "Stop" and "End it" end the session on the server (leaving by navigation keeps it so "Carry on viewing" works, and says so in a toast with the time left).
  - Switching straight from dealer A's view to dealer B's (a pasted address) shows the start flow for B and nothing of A.
  - The staff menu and staff pages are not shown inside the view; the browser title starts with "Viewing as {dealer}".

- [ ] **Step 1: Write the failing tests:** `Start_needs_a_reason_and_opens_the_dealers_area`; `Closed_dealer_has_no_view_as`; `Banner_is_on_every_page_of_the_view`; `Stop_ends_the_session_and_returns_to_the_dealer_page`; `A_session_ended_elsewhere_stops_the_view_and_says_why` (Review Focus 3; theory over the four codes, with a setting form open and typed in); `Expiry_by_the_clock_stops_the_view`; `Stay_longer_renews_and_shows_the_new_end`; `The_eight_hour_cap_is_explained`; `Reload_resumes_the_open_session` (Review Focus 4: one list read, no second start); `An_open_session_offers_carry_on_instead_of_a_new_reason`; `Switching_dealer_never_shows_the_previous_dealers_data` (Review Focus 2); `Leaving_by_navigation_keeps_the_session_and_says_so`; `Sign_out_forgets_the_view`; `The_session_id_is_never_in_storage_the_url_or_the_console`; `Ops_requests_inside_the_view_carry_no_impersonation_headers`; `Keys_page_in_the_view_has_no_key_entry`; `Double_press_on_start_sends_one_request`; axe clean on the dialog, the banner and one page.
- [ ] **Step 2:** Run the tests. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): staff can view a dealer's administration area as the dealer`.

### Task 11: End-to-end tests, accessibility pass and documentation

**Files:**
- Create: `e2e/dealer-admin.spec.ts`, `e2e/view-as.spec.ts`; `docs/operations/dealer-admin.md`
- Modify: `e2e/support/*`, `docs/operations/staff-console.md`, `docs/operations/admin-console.md`, `README.md`, the design document (append to the final dated section only)

**Requirements:**
- Playwright, against the local Aspire stack, localhost only (the existing guard), no real provider accounts:
  1. Staff create a dealer; the invitation link is read from the development mail sink the stack already uses (say in the report how; never from a real mailbox); the administrator accepts it, sets up the authenticator and lands on `/admin` with the dealer's name in the menu.
  2. The administrator changes a messaging setting and sees it in History as their own change.
  3. Staff start "View as dealer admin" with a reason, see the banner, change a setting, stop, and are back on the dealer's page; the dealer's History shows "DealerDynamo staff".
  4. In the view, the Messaging providers page has no key entry.
  5. Keyboard only: start a view from the dealer list, reach "Stop" in the banner and return.
- If a browser or the stack cannot run in the build environment, do not fake a pass: commit the suite, report DONE_WITH_CONCERNS and say exactly which scenarios did not run.
- Accessibility pass over every new page (`vitest-axe` per page already; a written keyboard walk-through per page in the report; real-browser axe with contrast where the suite runs). Fix what it finds, each with a test.
- `docs/operations/dealer-admin.md`, for dealership administrators, plain language, no internal names: signing in and two-factor, each of the seven pages, what "DealerDynamo staff" in History means, entering and replacing keys (what is stored, what is never shown, the previous token's grace period only if the code confirms it for this path), what they cannot change and whom to ask.
- `staff-console.md`: a "Viewing as a dealer" section (starting, the banner, what can and cannot be done, how it ends, that every page opened is recorded). `admin-console.md`: the new endpoints and reason codes, and corrections where it says a dealer enters the Account SID. README status line. The design's final section gains this plan's decisions (the nine above and any rulings made while building).

- [ ] **Step 1:** Write the e2e specs.
- [ ] **Step 2:** Run `npm run e2e` with the stack running. Expected: FAIL only where the app has a real defect; fix those.
- [ ] **Step 3:** Accessibility walk-through and fixes; write the documents.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test && npm run check:api && npm run build`, then the Data, Platform and Crm suites with `DP_REQUIRE_WEB_BUILD=1`. Expected: PASS.
- [ ] **Step 5:** Commit `test(web): dealer administration and view-as end to end; docs: dealer administration guide`.
