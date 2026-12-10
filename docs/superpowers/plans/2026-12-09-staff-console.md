# Staff Console (Plan 6) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The first application screens: a web app where DealerDynamo staff sign in, see every dealer, create a dealer, change its account status, set contract limits and settings, and run texting and email onboarding as a step-by-step wizard, in both managed and bring-your-own modes.

**Architecture:**
- **One React + TypeScript single-page app** in `src/DealerPlatform.Web`, built with Vite. It talks only to the existing JSON API, through a typed client generated from the API's OpenAPI document. A committed copy of that document is checked against the server by a .NET test, so the app cannot drift from the API.
- **Same origin.** In production the API serves the built app as static files with a fallback to `index.html`. In development the Vite dev server proxies API paths to the API, and Aspire starts both.
- **The server stays the source of truth.** Wizard progress, status, limits and settings are always read from the API. The app keeps no copy of progress and never marks a step done itself.
- **Staff console only.** The dealer administration area and "view as dealer" are Plan 7. A signed-in dealership user sees a placeholder page.

**Tech Stack:** React 19, TypeScript (strict), Vite, React Router, TanStack Query, `openapi-typescript` + `openapi-fetch`, React Hook Form + Zod, Radix UI primitives, CSS Modules with CSS variables, Vitest + React Testing Library + MSW + `vitest-axe`, Playwright (smoke). Server: .NET 10, ASP.NET Core, Aspire 13.x (`Aspire.Hosting.JavaScript`). Use the current stable release of each front-end package; `package-lock.json` records the exact versions.

**Spec:** `docs/superpowers/specs/2026-12-08-admin-console-design.md` (read it in full, including section 12). Mockups: `docs/design/admin-console/mockups/` (`Main.dc.html` dealer list, `Wizard.dc.html` one wizard step, `Limits.dc.html` contract limits; `Keys.dc.html` is Plan 7). Staff guide: `docs/operations/admin-console.md` (what each action does and what every reason code means).

**Execution order:** 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16.

## Global Constraints

**Carried over (unchanged):**
- The repo is PUBLIC: no secrets, real domains, real phone numbers or tenant ids in committed files, including test fixtures, MSW handlers and screenshots. Use `example.com`, `+15550100`-style numbers, and obviously fake keys.
- Provider secrets are write-only: the app sends them once and never reads, stores, logs or echoes them. No key value is kept in React state after a successful save, in `localStorage`/`sessionStorage`, in a URL, or in an error report.
- No PII or secrets in the browser console or in thrown errors: log reason codes and ids only.
- Every update that needs `If-Match` sends the ETag it read; 412 offers "reload and try again"; 428 is a programming error and must not happen.
- Server rules from Plans 1 to 5 are not changed by this plan except where a task says so: RLS, grants through the `security.*` manifests, no `EXECUTE AS OWNER`, roll-forward migrations with `Down`, no PII in logs, at-most-once sending, consent rules.
- .NET build: 0 warnings. Test containers request 4 CPUs (capped at host NCPU).

**New in this plan (exact values):**
- App location: `src/DealerPlatform.Web`. Node 22. Package manager: npm.
- API paths the dev server proxies and the production fallback must never answer: `/api`, `/ops`, `/openapi`, `/intake`, `/webhooks`, `/u`, `/health`, `/hubs`.
- Antiforgery: `GET /api/account/antiforgery` returns the token; every non-GET request sends it in `X-CSRF-TOKEN`. Requests use `credentials: "same-origin"`.
- Sessions are cookies set by the API (`__Host-` cookies: HTTPS only, so the dev server runs HTTPS).
- Who is signed in: `GET /ops/me` 200 means staff; otherwise `GET /api/me` 200 means a dealership user; both 401 means signed out.
- Dealer list page size 50; search debounce 300 ms; the API caps `take` at 100.
- Onboarding polling: while any step on screen is InProgress, re-read onboarding every 15 seconds; stop when none is, and when the tab is hidden.
- Accessibility: WCAG 2.1 AA. Every interactive control reachable and operable by keyboard, visible focus, labelled inputs, dialogs trap focus and restore it, status never by colour alone, `vitest-axe` clean on every page test.
- Layout: works from 1280 px wide down to 1024 px without horizontal scrolling of the page; phone layout is not a goal.
- Content Security Policy for HTML responses: `default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'`. Also `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`. No inline scripts or styles in the built app.
- Wording: plain language for non-programmer staff. Dates as `9 Dec 2026`; times in the viewer's local time with the zone shown. No em dashes in UI text.
- The stop-reply endpoint (Task 2) answers 204 when the value already matches; it introduces no new reason code.

**Commits** end with:
```
Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
Claude-Session: https://claude.ai/code/session_01EXwUJSfHAVhcEZtD4x7jAz
```

## Review Focus

1. **A provider key typed into the app.** Expect it sent once, never shown back, never in app state after the save, the console, storage or the URL; a rejected key leaves the form open with the reason and an empty key field. *(Task 14 `Key_fields_are_cleared_and_never_persisted`.)*
2. **Two staff members editing the same thing.** Expect the second save to get "someone else changed this; reload and try again", with nothing overwritten and their typed values kept on screen. *(Task 4 `Stale_write_offers_reload_and_keeps_input`; Task 11 `Limit_change_conflict_keeps_the_form`.)*
3. **A session that expires mid-task.** Expect the next request's 401 to take the user to sign-in and return them to the same page afterwards; no half-saved state, no error page. *(Task 6 `Expired_session_returns_to_the_same_page_after_sign_in`.)*
4. **A wizard step that fails or waits for days.** Expect the server's state shown as it is: the reason in plain words with the remedy, inputs kept, "Next" disabled until the server says Done, and no way to mark a provider-backed step done from the app. *(Task 13 `Failed_step_shows_reason_and_remedy_and_blocks_next`, `Provisioned_steps_have_no_mark_done_control`.)*
5. **A dealer whose figures cannot be read, or an API that is slow or down.** Expect the list to load with that row marked, loading states that do not jump, and a retry, never a blank page. *(Task 8 `Row_without_summary_says_so`, `Failed_load_offers_retry`.)*

---

## File Structure

**Server**
- `src/DealerPlatform.Api/Hosting/SpaHosting.cs`: static files, fallback, security headers.
- `src/DealerPlatform.Api/Endpoints/Ops/OpsConnectionEndpoints.cs`: stop-reply endpoint (added).
- `src/DealerPlatform.AppHost/Program.cs`: the Vite app resource.
- `tests/DealerPlatform.Platform.Tests/Api/SpaHostingTests.cs`, `OpenApiSnapshotTests.cs`.

**Web app** (`src/DealerPlatform.Web/`)
- `package.json`, `vite.config.ts`, `tsconfig.json`, `eslint.config.js`, `playwright.config.ts`, `index.html`
- `openapi/v1.json`: committed copy of the API description. `src/api/schema.d.ts`: generated types (committed).
- `src/api/`: `client.ts` (fetch client, antiforgery, credentials), `problem.ts` (problem details to `ApiError`), `etag.ts`, `queryClient.ts`, `reasonCodes.ts` (staff-facing message and remedy per reason code).
- `src/ui/`: design tokens (`tokens.css`) and primitives, one folder each with its CSS module and test: `Button`, `Field`, `TextInput`, `Select`, `Checkbox`, `Table`, `Pill`, `Tabs`, `Dialog`, `Toast`, `Banner`, `ProgressBar`, `Spinner`, `EmptyState`, `ErrorState`, `PageHeader`.
- `src/app/`: `App.tsx`, `routes.tsx`, `AuthProvider.tsx`, `RequireStaff.tsx`, `Shell.tsx` (side menu, signed-in user, sign out).
- `src/features/auth/`: `SignInPage`, `TwoFactorPage`, `RecoveryPage`, `EnrollAuthenticatorPage`, `ForgotPasswordPage`, `ResetPasswordPage`, `AcceptInvitePage`.
- `src/features/dealers/`: `DealerListPage`, `CreateDealerPage`, `DealerLayout` (header, status, tabs), `StatusDialog`.
- `src/features/limits/`: `ContractLimitsPage`, `LimitChangeForm`, `limitCatalog.ts` (label, help text, value kind per entitlement key).
- `src/features/settings/`: `SettingsPage`, `LeadSourcesPanel`.
- `src/features/onboarding/`: `WizardLayout` (step rail + current step), `useOnboarding.ts`, `stepCatalog.ts` (title, description, primary action per track/step/mode), `texting/` and `email/` step components, `ConnectionKeysForm`.
- `src/features/placeholder/`: `DealerUserPlaceholderPage`, `NotFoundPage`.
- `src/test/`: `server.ts` (MSW), `handlers/` (typed from `schema.d.ts`), `render.tsx` (providers), `fixtures/`.
- `e2e/`: Playwright smoke tests.

---

### Task 1: Serve the web app from the API

**Files:**
- Create: `src/DealerPlatform.Api/Hosting/SpaHosting.cs`; `tests/DealerPlatform.Platform.Tests/Api/SpaHostingTests.cs`
- Modify: `src/DealerPlatform.Api/Program.cs`; `src/DealerPlatform.Api/Auth/TenantResolutionMiddleware.cs` only if the fallback cannot be marked like the health endpoints; `.gitignore` (`src/DealerPlatform.Api/wwwroot/`)

**Interfaces:**
- Produces:
  - `SpaHosting.UsePlatformSpa(this WebApplication app)`: serves files from the API's `wwwroot` and, for a GET or HEAD whose path does not start with a reserved prefix (`/api`, `/ops`, `/openapi`, `/intake`, `/webhooks`, `/u`, `/health`, `/hubs`) and matched no endpoint, answers `index.html`. Reserved-prefix paths that match no endpoint keep today's answers (401/403/404 problem details), never HTML.
  - The fallback and static files are anonymous and skip tenant resolution, exactly as the health endpoints do. Nothing else becomes anonymous.
  - `index.html` is sent `Cache-Control: no-cache`; files under `/assets/` (fingerprinted names) are sent `Cache-Control: public, max-age=31536000, immutable`.
  - Every HTML response carries the Content Security Policy, `X-Content-Type-Options` and `Referrer-Policy` from Global Constraints. JSON API responses gain `X-Content-Type-Options: nosniff` only.
  - If `wwwroot/index.html` does not exist (a server run without a built app), non-API paths answer 404 as today; nothing throws at startup.

- [ ] **Step 1: Write the failing tests** (the test host writes a tiny `index.html` and one `/assets/app-abc123.js` into a temporary web root)
  - `Unknown_app_path_serves_index_html_anonymously`: `GET /dealers/123` with no cookie → 200 HTML.
  - `Reserved_prefixes_never_fall_back_to_html`: theory over the eight prefixes with an unknown sub-path → the same status and content type as before this task, not HTML.
  - `Index_is_not_cached_and_assets_are_immutable`.
  - `Html_carries_the_security_headers`: exact CSP string.
  - `Api_responses_carry_nosniff`.
  - `Non_get_to_an_app_path_is_not_served`: `POST /dealers` → not 200 HTML.
  - `Missing_build_answers_404_and_startup_succeeds`.
  - `Existing_anonymous_and_authenticated_routes_are_unchanged`: health, `/api/me` unauthenticated 401, `/ops/me` unauthenticated 401.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~SpaHostingTests"`. Expected: FAIL.
- [ ] **Step 3:** Implement `UsePlatformSpa` and call it in `Program.cs` after the endpoint mappings.
- [ ] **Step 4:** Run the filter, then the full Platform suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(api): serve the web app with a fallback and security headers`.

### Task 2: Server follow-ups the console needs

**Files:**
- Modify: `src/DealerPlatform.Crm/Intake/HeldLeadReleaseJobHandler.cs` (query literal); `src/DealerPlatform.Crm/Messaging/Providers/ProviderConnectionService.cs`; `src/DealerPlatform.Api/Endpoints/Ops/OpsConnectionEndpoints.cs`; `src/DealerPlatform.Api/Endpoints/Admin/DealerReasonCodes.cs`; `src/DealerPlatform.Api/Endpoints/Crm/LeadEndpoints.cs` (lead views gain `releasedAt`); `docs/operations/admin-console.md`, `docs/operations/crm-intake.md`
- Create: `src/DealerPlatform.Web/openapi/v1.json` (generated by `dotnet msbuild src/DealerPlatform.Api -t:GenerateOpenApiDocument`, then copied); `tests/DealerPlatform.Platform.Tests/Api/OpenApiSnapshotTests.cs`
- Test: `tests/DealerPlatform.Crm.Tests/Intake/HeldLeadTests.cs` (add), `tests/DealerPlatform.Crm.Tests/Messaging/Providers/StopReplyTests.cs`

**Interfaces:**
- Produces:
  - The held-lead release query writes the status as the literal `N'Held'` so SQL Server can use `IX_LeadRawPayload_Held`.
  - `ProviderConnectionService.SetProviderHandlesStopReplyAsync(PlatformDbContext db, Guid connectionId, bool value, string reason, byte[] ifMatch, string actor, CancellationToken ct) → Task<ConnectionWriteResult>`: Twilio connections only (else `Invalid`); writes a JSON boolean to the `providerHandlesStopReply` member of `ConfigJson` and nothing else; audit `Ops:SetProviderHandlesStopReply` with operator, old value, new value and reason.
  - `POST /ops/tenants/{tenantId}/connections/{connectionId}/stop-reply` body `{providerHandlesStopReply: bool, reason: string}`; If-Match required; reason 1 to 500 characters; 204 with the new ETag; operation id `setProviderHandlesStopReply`; refuses impersonation like the rest of `/ops`.
  - The connection list views (`opsListConnections`, `adminListConnections`) gain `providerHandlesStopReply` (bool, Twilio only, null otherwise).
  - `DealerReasonCodes` gains fixed dealer-facing messages for `twilio-forbidden` and `sendgrid-forbidden`.
  - Lead response views gain `releasedAt` (nullable).
  - `OpenApiSnapshotTests.Committed_snapshot_matches_the_served_document`: reads `src/DealerPlatform.Web/openapi/v1.json` from the repository and compares it, as parsed JSON, with `GET /openapi/v1.json`. The failure message says: run the generation command and copy the result. Regenerate the snapshot at the end of this task so it includes this task's changes.

- [ ] **Step 1: Write the failing tests**
  - `Release_query_uses_the_held_index`: with the index forced by hint the release batch query succeeds (it fails with error 8622 while the status is a parameter).
  - `Stop_reply_can_be_changed_with_reason_and_is_audited`; `Stop_reply_refused_for_sendgrid`; `Stop_reply_needs_if_match_and_reason`; `Stop_reply_change_is_used_by_the_next_stop_confirmation` (true → no confirmation sent by us; false → sent).
  - `Connection_lists_show_the_stop_reply_flag`.
  - `Lead_views_carry_released_at`.
  - `Committed_snapshot_matches_the_served_document`.
- [ ] **Step 2:** Run the filters for the three test files. Expected: FAIL.
- [ ] **Step 3:** Implement; update both guides (the "can only be set at creation" wording, the index sentence); regenerate and commit the snapshot.
- [ ] **Step 4:** Run the filters, then the Platform and Crm suites. Expected: PASS.
- [ ] **Step 5:** Commit `feat(ops): stop-reply setting, lead release time, OpenAPI snapshot; fix held-lead index use`.

### Task 3: Web app scaffold, tooling and Aspire wiring

**Files:**
- Create: `src/DealerPlatform.Web/` with `package.json`, `package-lock.json`, `vite.config.ts`, `tsconfig.json`, `eslint.config.js`, `index.html`, `src/main.tsx`, `src/app/App.tsx`, `src/api/schema.d.ts`, `src/test/setup.ts`, `README.md`
- Modify: `src/DealerPlatform.AppHost/Program.cs` and its csproj (`Aspire.Hosting.JavaScript`); `.gitignore` (`node_modules/`, `dist/`, Playwright output); `README.md` ("Run it locally")

**Interfaces:**
- Produces npm scripts, exactly these names:
  - `dev` (Vite dev server, HTTPS), `build` (type-check, then build into `../DealerPlatform.Api/wwwroot`, emptying it first), `preview`
  - `lint` (ESLint, zero warnings allowed), `typecheck` (`tsc --noEmit`), `test` (Vitest, run once), `test:watch`, `e2e` (Playwright)
  - `gen:api` (`openapi-typescript openapi/v1.json -o src/api/schema.d.ts`), `check:api` (regenerates to a temporary file and fails if it differs from the committed `schema.d.ts`)
- `vite.config.ts`: dev server on HTTPS; proxies the reserved prefixes from Global Constraints to the API origin read from the environment variable Aspire injects for the `api` resource (document the fallback variable `DP_API_ORIGIN` for running without Aspire); `secure: false` for the dev certificate only.
- AppHost: a Vite app resource named `web` for `../DealerPlatform.Web`, with a reference to `api`, waiting for it; `npm install` runs before `dev`.
- TypeScript: `strict`, `noUncheckedIndexedAccess`, `exactOptionalPropertyTypes`. ESLint: the React hooks and `jsx-a11y` rule sets.
- The built app contains no inline script or style (it must pass the CSP in Task 1).

- [ ] **Step 1: Write the failing tests**
  - `src/app/App.test.tsx` `renders_the_app_shell_placeholder`: App renders a heading "DealerDynamo".
  - `src/api/schema.test.ts` `generated_types_expose_known_operations`: a type-level test that `paths["/ops/tenants"]["get"]` and `paths["/api/account/login"]["post"]` exist (compile-time).
- [ ] **Step 2:** Run `npm test` in `src/DealerPlatform.Web`. Expected: FAIL (nothing exists).
- [ ] **Step 3:** Scaffold the app, generate `schema.d.ts`, wire the AppHost.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test && npm run check:api && npm run build`. Expected: all pass; `src/DealerPlatform.Api/wwwroot/index.html` exists and contains no inline `<script>` body or `style=` attribute. Then `dotnet build DealerPlatform.sln` (0 warnings) and start the AppHost; confirm `web` reaches Running and the dev URL serves the page. If the AppHost cannot run in the build environment, say so in the report instead of claiming it ran.
- [ ] **Step 5:** Commit `feat(web): React app scaffold, typed API types and Aspire wiring`.

### Task 4: API client, errors and concurrency

**Files:**
- Create: `src/api/client.ts`, `problem.ts`, `etag.ts`, `queryClient.ts`, `reasonCodes.ts`; `src/test/server.ts`, `src/test/render.tsx`, `src/test/handlers/index.ts`
- Test: `src/api/client.test.ts`, `problem.test.ts`, `reasonCodes.test.ts`

**Interfaces:**
- Produces:
  - `api`: an `openapi-fetch` client typed with `paths`, `credentials: "same-origin"`, with middleware that (a) fetches the antiforgery token once per session from `GET /api/account/antiforgery` and adds `X-CSRF-TOKEN` to every non-GET request, refetching once and retrying once if a request is refused for a stale token; (b) never retries any other non-GET request.
  - `class ApiError extends Error { status: number; reasonCode?: string; fieldErrors?: Record<string, string[]>; etag?: string; }` and `toApiError(response, body)`: built from the problem details body (`reasonCode`, `errors`) and the `ETag` response header. `message` is safe to show: it never includes request bodies.
  - `ifMatch(etag: string): { "If-Match": string }`; `readEtag(response): string | undefined`.
  - `queryClient`: TanStack Query client; queries retry twice on network errors and 5xx, never on 4xx; mutations never retry; a 401 from any request calls the handler registered by `onUnauthorized(fn)`.
  - `reasonCodes.ts`: `describeReason(code: string | undefined): { title: string; remedy: string }` with an entry for every reason code in section 7 of `docs/operations/admin-console.md`, in the guide's words shortened to one sentence each, and a generic entry for unknown codes that shows the code itself.
  - `renderWithProviders(ui, { route? })` and MSW `server` for tests; unhandled requests fail the test.

- [ ] **Step 1: Write the failing tests**
  - `Non_get_requests_carry_the_antiforgery_token`; `Token_is_fetched_once_and_reused`; `Stale_token_is_refetched_once`.
  - `Problem_details_become_api_error_with_reason_and_fields`.
  - `Stale_write_offers_reload_and_keeps_input` (Review Focus 2): a tiny form using a mutation that gets 412 shows the conflict message with a Reload action and still shows the typed value.
  - `Unauthorized_calls_the_registered_handler`.
  - `Mutations_are_never_retried`; `Queries_do_not_retry_4xx`.
  - `Every_guide_reason_code_has_a_message`: reads the codes from a fixture list copied from the guide's table and asserts none falls back to the generic entry.
- [ ] **Step 2:** Run `npm test -- src/api`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): typed API client, error mapping and conflict handling`.

### Task 5: Design tokens and UI primitives

**Files:**
- Create: `src/ui/tokens.css` and the primitives listed in File Structure, each `Name.tsx`, `Name.module.css`, `Name.test.tsx`; `src/ui/index.ts`
- Reference: the three staff mockups for colours, spacing, type sizes, pill colours and table style.

**Interfaces:**
- Produces (props are the contract later tasks use):
  - `Button { variant: "primary" | "secondary" | "danger" | "link"; busy?: boolean; ...button props }`: `busy` disables it and announces "Working".
  - `Field { label: string; help?: string; error?: string; required?: boolean; children }`: wires `label`, `aria-describedby`, `aria-invalid`.
  - `TextInput`, `Select`, `Checkbox`: forward refs, work inside `Field` and with React Hook Form.
  - `Table<T> { columns: Column<T>[]; rows: T[]; rowKey; caption: string; empty: ReactNode }`: a real `<table>` with a visually hidden caption.
  - `Pill { tone: "neutral" | "good" | "warn" | "bad" | "info"; children }`: text always carries the meaning.
  - `Tabs` (Radix), `Dialog { title; description?; onClose; children; footer }` (Radix; traps and restores focus; Escape closes unless `busy`), `Toast` (polite live region), `Banner { tone; title; children; action? }`, `ProgressBar { value: number; max: number; label: string }`, `Spinner { label }`, `EmptyState`, `ErrorState { title; detail?; onRetry? }`, `PageHeader { title; breadcrumb?; actions? }`.
- Tokens: colour, spacing, radius and type scale as CSS variables taken from the mockups; text contrast at least 4.5:1, verified in a test table for each tone.

- [ ] **Step 1: Write the failing tests:** one file per primitive: renders, keyboard operation where interactive, the ARIA wiring named above, and `vitest-axe` clean. Named tests later tasks rely on: `Dialog_traps_focus_and_restores_it`, `Field_links_label_help_and_error`, `Button_busy_is_disabled_and_announced`, `Pill_tones_meet_contrast`.
- [ ] **Step 2:** Run `npm test -- src/ui`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): design tokens and accessible UI primitives`.

### Task 6: Sign-in

**Files:**
- Create: `src/app/AuthProvider.tsx`, `src/features/auth/*` pages listed in File Structure, their tests
- Modify: `src/app/routes.tsx`, `src/app/App.tsx`

**Interfaces:**
- Consumes: `login`, `loginTwoFactor`, `loginRecovery`, `logout`, `getAuthenticator`, `verifyAuthenticator`, `forgotPassword`, `resetPassword`, `acceptInvite`, `getCurrentOperator`, `getMe` (operation ids in the API description).
- Produces:
  - `AuthProvider` with `useAuth(): { state: "loading" | "signedOut" | "staff" | "dealerUser"; operator?: { id; email }; user?: MeResponse; refresh(): Promise<void>; signOut(): Promise<void> }`, decided as Global Constraints say.
  - Routes: `/sign-in`, `/sign-in/two-factor`, `/sign-in/recovery`, `/account/authenticator` (enrolment: shows the setup key and the `otpauth` link as text and as a QR code drawn locally, then verifies a code and shows the recovery codes once with a "I have saved these" confirmation), `/account/forgot-password`, `/account/reset-password`, `/account/accept-invite` (reads `token` from the query string, removes it from the address bar at once).
  - `LoginResponse.requiresTwoFactor` → two-factor page; `mfaEnrollmentRequired` → enrolment page before anything else.
  - Sign-in errors show one generic message ("That email or password is not right, or the account is locked"), never which part was wrong.
  - `onUnauthorized` → remember the current path, go to `/sign-in`, and return there after a successful sign-in (same-origin paths only; anything else goes to `/`).
  - Passwords, codes and recovery codes are never logged and are cleared from state on unmount.

- [ ] **Step 1: Write the failing tests**
  - `Staff_sign_in_lands_on_the_dealer_list`; `Dealer_user_sign_in_lands_on_the_placeholder`.
  - `Two_factor_and_recovery_code_paths`; `Enrolment_is_forced_when_required_and_shows_recovery_codes_once`.
  - `Wrong_password_shows_the_generic_message`.
  - `Expired_session_returns_to_the_same_page_after_sign_in` (Review Focus 3).
  - `Return_path_must_be_same_origin`.
  - `Invite_token_is_removed_from_the_address_bar`.
  - `Sign_out_clears_cached_data`: after sign-out the query cache is empty.
- [ ] **Step 2:** Run `npm test -- src/features/auth src/app`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): sign-in, two-factor, enrolment, password reset and invite`.

### Task 7: App shell and routing by role

**Files:**
- Create: `src/app/Shell.tsx`, `RequireStaff.tsx`, `src/features/placeholder/*`
- Modify: `src/app/routes.tsx`

**Interfaces:**
- Produces:
  - `Shell`: side menu "Dealers", a disabled "Chat (coming)" entry, the signed-in email, "Sign out"; a skip link to the main content; the page title updates on navigation and is announced.
  - `RequireStaff`: staff see children; a dealership user is sent to `/welcome`; signed-out goes to sign-in.
  - `/welcome` (`DealerUserPlaceholderPage`): "Your DealerDynamo workspace is being set up" with sign out; no staff data is requested for a dealership user.
  - `NotFoundPage` for unknown app paths.
  - Route table for later tasks: `/dealers`, `/dealers/new`, `/dealers/:tenantId` (redirects to `texting`), `/dealers/:tenantId/texting`, `/email`, `/limits`, `/settings`.

- [ ] **Step 1: Write the failing tests:** `Staff_see_the_shell_and_menu`; `Dealer_user_never_calls_ops_endpoints_after_the_role_check` (MSW fails the test on any `/ops/tenants` call); `Skip_link_moves_focus_to_main`; `Unknown_path_shows_not_found`; `Title_updates_on_navigation`.
- [ ] **Step 2:** Run `npm test -- src/app src/features/placeholder`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): app shell and routing by role`.

### Task 8: Dealer list

**Files:**
- Create: `src/features/dealers/DealerListPage.tsx`, `useDealerList.ts`, tests
- Reference: `docs/design/admin-console/mockups/Main.dc.html`

**Interfaces:**
- Consumes: `listTenants` (`search`, `status`, `includeClosed`, `skip`, `take`) → `{ total, items: TenantSummary[] }`.
- Produces:
  - Columns: Dealer (name, links to the dealer), Account (pill: Trial with its end date, Active, Suspended, Closed), Stores, Texting, Email (each "3 of 5 live", "Not started" when 0 of N, with "Own account" when dealer-owned), Created.
  - Search box (debounced 300 ms), status filter (All, Trial, Active, Suspended, Closed), "Show closed" (off by default; choosing status Closed implies it). Search, status and page live in the URL query string so a link reproduces the view.
  - Paging 50 per page with "Showing 1 to 50 of 132", Previous and Next.
  - A trial whose end date has passed shows "Trial ended 3 Dec 2026" in the warning tone.
  - `summaryAvailable: false` → the row shows "Figures unavailable" in the three figure cells.
  - "New dealer" button → `/dealers/new`.
  - Loading keeps the previous page visible (no layout jump); an error shows `ErrorState` with Retry.

- [ ] **Step 1: Write the failing tests:** `Shows_dealers_with_status_and_live_counts`; `Search_is_debounced_and_in_the_url`; `Status_filter_and_show_closed`; `Paging_requests_the_next_page_and_keeps_filters`; `Ended_trial_is_flagged`; `Row_without_summary_says_so` and `Failed_load_offers_retry` (Review Focus 5); `Empty_result_explains_and_offers_clear_filters`; axe clean.
- [ ] **Step 2:** Run `npm test -- src/features/dealers/DealerListPage`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): dealer list with search, filters and paging`.

### Task 9: Create a dealer

**Files:**
- Create: `src/features/dealers/CreateDealerPage.tsx`, test

**Interfaces:**
- Consumes: `createTenant` body `{ name, planCode, rooftopName, dealerCode, timeZone, adminEmail, adminDisplayName }` → `{ tenantId, inviteSent }`; `resendInvite`.
- Produces:
  - A single form: Dealer group name, First store name, Dealer code, Time zone (a select of IANA zones for the United States and Canada, default the browser's zone when it is in the list), Plan, First administrator's name and email. Read the allowed plan codes and field rules from the API description and the endpoint's validation; do not invent plans.
  - Server field errors (`errors`) are shown on the matching fields; other errors in a banner with the reason.
  - On success go to `/dealers/{tenantId}`; when `inviteSent` is false show a banner "The dealer was created but the invitation email could not be sent" with "Send again".
  - The submit button is disabled while saving; a double click creates one dealer.

- [ ] **Step 1: Write the failing tests:** `Creates_a_dealer_and_opens_it`; `Server_field_errors_land_on_fields`; `Invite_failure_offers_resend`; `Double_submit_sends_one_request`; `Required_fields_are_marked_and_validated_before_sending`; axe clean.
- [ ] **Step 2:** Run `npm test -- src/features/dealers/CreateDealerPage`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): create a dealer`.

### Task 10: Dealer page, tabs and account status

**Files:**
- Create: `src/features/dealers/DealerLayout.tsx`, `StatusDialog.tsx`, `useDealer.ts`, tests

**Interfaces:**
- Consumes: `getTenant` → summary plus `rooftops [{id, name, timeZone}]`; `setTenantStatus` body `{ status, reason, trialEndsAt? }`.
- Produces:
  - `DealerLayout`: breadcrumb "Dealers / {name}", the account pill, stores count, tabs Texting, Email, Contract limits, Settings (each a route), and a "Change status" menu.
  - `useDealer(tenantId)` → `{ tenant, rooftops, isClosed, isActive }` for the tab pages.
  - `StatusDialog`, one dialog per target status, each stating in plain words what will happen (from guide sections 1 and 2):
    - Suspend: sign-in, sending, leads and website switch off; campaigns pause; leads are held; STOP still works.
    - Reactivate (to Active): held leads are released in arrival order with their response clock starting now; campaigns resume with their original content.
    - Set to Trial: an end date field (must be in the future; nothing happens automatically when it passes; leaving it empty clears any existing date, and the dialog says so and pre-fills the current date).
    - Close: cannot be undone; requires typing the dealer's name to enable the button.
  - Reason required, 1 to 500 characters, with a live count.
  - A Closed dealer: no "Change status" menu, a banner "This dealer is closed", and every tab read-only (tab pages read `isClosed`).
  - 409 `tenant-closed` and other refusals are shown through `describeReason`.
  - After a change the dealer and the list queries are refreshed.

- [ ] **Step 1: Write the failing tests:** `Tabs_route_and_keep_the_dealer_header`; `Suspend_needs_a_reason_and_explains_the_effect`; `Trial_needs_a_future_date_and_prefills_the_current_one`; `Close_requires_typing_the_name`; `Closed_dealer_is_read_only_with_no_status_menu`; `Refusal_shows_reason_and_keeps_the_dialog_open`; `Unknown_dealer_shows_not_found`; axe clean.
- [ ] **Step 2:** Run `npm test -- src/features/dealers`. Expected: new tests FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): dealer page, tabs and account status changes`.

### Task 11: Contract limits

**Files:**
- Create: `src/features/limits/ContractLimitsPage.tsx`, `LimitChangeForm.tsx`, `limitCatalog.ts`, tests
- Reference: `docs/design/admin-console/mockups/Limits.dc.html`

**Interfaces:**
- Consumes: `listEntitlements`, `grantEntitlement`, `endEntitlement`, `getTenantUsage`, `listThirdPartyConsentSources` (count only), `useDealer`.
- Produces:
  - `limitCatalog.ts`: for every entitlement key the API returns, `{ group: "texting" | "email" | "allowance"; label; help; kind: "yesNo" | "count"; groupOnly?: boolean }`. An unknown key is shown under "Other" with its raw key, never hidden.
  - Three tables as in the mockup: Limit, Value, Applies to (Whole group or a store name), In effect (start date or "Default"), Change. A store override is its own row.
  - Monthly allowances show a usage bar from `getTenantUsage` ("8,214 used, 82%"); at 80% the bar is in the warning tone and a banner appears with "Raise the allowance"; at 100% the bad tone. For a dealer-owned channel the bar is shown with "Usage is counted but never blocked".
  - The two "Account" rows (managed or own account) are read-only once the channel has any connection, with the note "Set during onboarding. Changing it needs engineering."
  - "Scheduled changes": entitlement periods starting in the future, each with Cancel (ends that period).
  - `LimitChangeForm` (a panel on the page, as in the mockup): New value, Applies to (group, or a store, hidden for group-only limits), Starts (today or a future date), Reason (required). Saving grants a new period; replacing a current value ends the old period at the new start.
  - Conflicts (412) and refusals keep the form open with the typed values.
  - Read-only for a Closed dealer.

- [ ] **Step 1: Write the failing tests:** `Lists_limits_by_group_with_store_overrides`; `Allowance_shows_usage_and_warns_at_80_percent`; `Dealer_owned_allowance_says_never_blocked`; `Account_rows_lock_once_connected`; `Change_grants_a_new_period_with_reason`; `Scheduled_change_can_be_cancelled`; `Limit_change_conflict_keeps_the_form` (Review Focus 2); `Unknown_limit_key_is_shown_under_other`; `Closed_dealer_is_read_only`; axe clean.
- [ ] **Step 2:** Run `npm test -- src/features/limits`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): contract limits with usage and scheduled changes`.

### Task 12: Settings and approved lead sources

**Files:**
- Create: `src/features/settings/SettingsPage.tsx`, `LeadSourcesPanel.tsx`, tests

**Interfaces:**
- Consumes: `opsListSettings`, `opsPutSetting` (`{ rooftopId?, value, reason }`, If-Match), `listThirdPartyConsentSources`, `addThirdPartyConsentSource`, `removeThirdPartyConsentSource` (`reason` query parameter, required), `useDealer`.
- Produces:
  - Settings grouped by area, each row: name, description, current value, where it comes from (Default, Group, or a store), who may change it (Dealer or Staff only), Change. System-tier settings are shown read-only. The control matches the setting's type from the API (yes/no, number with its limits, choice, text, time of day).
  - A group or store selector at the top; a store value overrides the group value and can be cleared back to the group value.
  - Changing a staff-only setting requires a reason; a dealer-tier setting does not.
  - `LeadSourcesPanel`: the approved third-party lead sources (name, legal name, added date), Add (name, legal name, reason) and Remove (reason required, confirm dialog stating that leads from this source will no longer count as consent).
  - Read-only for a Closed dealer.

- [ ] **Step 1: Write the failing tests:** `Shows_settings_with_source_and_tier`; `Store_override_and_clear_back_to_group`; `Staff_only_setting_needs_a_reason`; `Number_setting_enforces_its_limits_before_sending`; `System_settings_are_read_only`; `Conflict_keeps_the_typed_value`; `Lead_source_add_and_remove_need_reasons`; `Closed_dealer_is_read_only`; axe clean.
- [ ] **Step 2:** Run `npm test -- src/features/settings`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): dealer settings and approved lead sources`.

### Task 13: Onboarding wizard framework and managed texting

**Files:**
- Create: `src/features/onboarding/WizardLayout.tsx`, `useOnboarding.ts`, `stepCatalog.ts`, `StepPanel.tsx`, `texting/TextingWizardPage.tsx`, `texting/managed/*` (one component per step), tests
- Reference: `docs/design/admin-console/mockups/Wizard.dc.html`; guide section 6 and Plan 4's operator guide `docs/operations/crm-intake.md` for what each step does.

**Interfaces:**
- Consumes: `getOnboarding` (tracks → units → steps with `status`, `lastError`, `updatedAt`, `rowVersion`, `hasProfile`, `throughputPerMinute`, `adopted`), `putBusinessProfile`, `provisionSmsSubaccount`, `provisionSmsBusinessProfile`, `provisionSmsBrand`, `getCampaignText`, `setCampaignThroughput`, `provisionSmsCampaign`, `provisionSmsMessagingService`, `provisionSmsNumber`, `sendSmsTest`, `setOnboardingStep` (manual steps only), `revertBrandUnit`, `opsListConnections`, `createConnection`, `listEntitlements`, `useDealer`.
- Produces:
  - `useOnboarding(tenantId)` → `{ tracks, isDealerOwned(channel), refetch }`, polling as Global Constraints say.
  - `stepCatalog.ts`: for each `(track, step, mode)` → `{ title; description; waitingNote?; manual: boolean }`. `manual` is true only for `carrier-optout`, `SmsRooftop/live`, `EmailGroup/live`.
  - `WizardLayout { steps: WizardStep[]; current; onSelect; children }`: the step rail down the side with each step's status in words and an icon (Not started, In progress, Waiting, Needs attention, Done), and the current step's panel. One step at a time.
  - `StepPanel { step; onRun?; runLabel?; children }`: shows the description, the step's inputs (children), the server status, "Last checked {time}" for a waiting step with "Check now" (refetch), a failure as `describeReason(lastError)` title and remedy with the inputs kept, and the primary action. "Next" is enabled only when the step's server status is Done. Provider-backed steps have no control that marks them done; manual steps have a "Mark as done" action with a confirmation.
  - Texting wizard, managed mode: if texting is not in the contract, a notice linking to Contract limits and no steps. Otherwise: Business details (the brand's legal name, tax ID, address and contact, saved with `putBusinessProfile`; a unit switcher when a store registers on its own), Register business, Register brand, Campaign (shows the campaign text from `getCampaignText` read-only, and the throughput setting), Messaging service, Carrier opt-out (manual, with the checklist from the operator guide), then per store: Phone number (area code input), Test text (to a number the staff member types; says the test goes to a real phone), Go live (manual sign-off with a confirmation that states what going live means).
  - The first incomplete step is selected on load; the selected step is in the URL.
  - Read-only for a Closed dealer; for a Suspended dealer steps can be viewed and run except test sends, which show the `tenant-inactive` explanation.

- [ ] **Step 1: Write the failing tests**
  - `Selects_the_first_incomplete_step_and_keeps_it_in_the_url`.
  - `Next_is_disabled_until_the_server_says_done`.
  - `Failed_step_shows_reason_and_remedy_and_blocks_next` and `Provisioned_steps_have_no_mark_done_control` (Review Focus 4).
  - `Waiting_step_polls_and_offers_check_now`; `Polling_stops_when_nothing_is_in_progress_and_when_hidden`.
  - `Manual_step_can_be_marked_done_with_confirmation`.
  - `Business_details_save_and_conflict_keeps_input`.
  - `Store_with_its_own_brand_gets_a_unit_switcher`.
  - `Texting_not_in_contract_links_to_limits`.
  - `Test_text_explains_tenant_inactive_for_a_suspended_dealer`.
  - `Closed_dealer_is_read_only`; axe clean on the layout and each step.
- [ ] **Step 2:** Run `npm test -- src/features/onboarding`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): onboarding wizard and managed texting steps`.

### Task 14: Bring-your-own texting

**Files:**
- Create: `src/features/onboarding/ConnectionKeysForm.tsx`, `texting/own/*` (step components), tests
- Modify: `texting/TextingWizardPage.tsx`, `stepCatalog.ts`

**Interfaces:**
- Consumes: `createConnection` (`ownership: "Dealer"`, `accountSid`, `providerHandlesStopReply`), `opsPutConnectionSecret` (If-Match; the refusal carries a new ETag), `setProviderHandlesStopReply` (Task 2), `listSmsAdoptionCandidates`, `adoptSmsService` (`{ rooftopId?, messagingServiceSid, replaceWebhooks }`), `adoptSmsNumber`, `sendSmsTest`, `setOnboardingStep`, `setConnectionStatus`.
- Produces, when the texting channel is dealer-owned (`isDealerOwned("sms")`):
  - Steps: Twilio account (Account SID; the "Twilio already sends STOP replies for this account" choice with both consequences spelled out from the guide: ticked when Twilio's replies are off means the customer gets no confirmation; unticked when they are on means our confirmation may be blocked), Keys, Choose messaging service, Carrier opt-out (manual), then per store: Choose number, Test text, Go live.
  - `ConnectionKeysForm { provider: "Twilio" | "SendGrid"; connection; onSaved }`: Twilio fields Auth Token (required) and an optional API key SID and secret, with the guide's advice (use a Standard key or the token alone); shows only "Key ending 1234, set 9 Dec 2026 by …, verified" for a stored key. A rejection shows `describeReason` and uses the ETag from the refusal for the retry. Key inputs are `type="password"`, `autocomplete="off"`, cleared after every submit (success or failure), and never placed in query cache, router state or storage.
  - Choose messaging service: the candidates list (name, campaign status in words, number count, where its webhooks point by host and whether that is DealerDynamo), a "list was cut short" note when `truncated`. Choosing one whose webhooks point elsewhere, or at another DealerDynamo connection, opens a confirmation naming the host(s) that will be replaced, then calls with `replaceWebhooks: true`. Refusals (`campaign-not-approved`, `no-numbers`, `inbound-webhook-on-number`, `inbound-method-not-post`, `service-already-adopted`, `mode-switch-not-supported`) are shown with their remedies and nothing else changes.
  - Choose number: the adopted service's numbers; one already used by another store is shown disabled with the reason.
  - A drift banner on the wizard when a step carries `webhooks-changed`, `adopted-service-missing`, `twilio-auth-failed` or `twilio-forbidden`, with the guide's repair action ("Connect the same service again" or "Enter working keys").
  - The STOP-reply choice can be changed later from the Twilio account step (calls `setProviderHandlesStopReply`, reason required).

- [ ] **Step 1: Write the failing tests**
  - `Key_fields_are_cleared_and_never_persisted` (Review Focus 1): after a successful save and after a rejected save the inputs are empty; the query cache, `localStorage`, `sessionStorage`, the URL and `console` calls contain neither test secret.
  - `Rejected_key_shows_reason_and_retry_uses_the_new_etag`.
  - `Stored_key_shows_hint_only`.
  - `Candidates_show_campaign_status_and_webhook_hosts`; `Truncated_list_says_so`.
  - `Replacing_foreign_webhooks_needs_confirmation`.
  - `Adopt_refusals_show_their_remedies` (theory over the six codes).
  - `Number_used_by_another_store_is_disabled`.
  - `Drift_banner_offers_the_repair`.
  - `Stop_reply_choice_explains_both_directions_and_can_be_changed_with_a_reason`.
  - axe clean.
- [ ] **Step 2:** Run `npm test -- src/features/onboarding`. Expected: new tests FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): bring-your-own Twilio onboarding`.

### Task 15: Email onboarding (managed, own domain, bring-your-own)

**Files:**
- Create: `src/features/onboarding/email/EmailWizardPage.tsx`, `email/managed/*`, `email/own/*`, `email/DnsRecordsTable.tsx`, tests
- Modify: `stepCatalog.ts`

**Interfaces:**
- Consumes: `provisionEmailSubuser`, `provisionEmailSubdomain`, `sendEmailTest`, `provisionEmailOwnDomain`, `verifyEmailOwnDomain`, `adoptEmailAccount` (`{ replaceWebhook }`), `createConnection`, `opsPutConnectionSecret`, `setOnboardingStep`, `getOnboarding`, `ConnectionKeysForm` (Task 14).
- Produces:
  - Managed mode: Email account, Sending domain (the shared-domain subdomain), Test email (to an address the staff member types), Go live (manual), plus an optional "Use the dealer's own domain" section for the group or for one store: Request domain, then `DnsRecordsTable` (type, host, value, each with a Copy button and its verification state), Verify (waiting step with "Check now"), Go live for that domain. The DMARC requirement is stated with the record the dealer must publish.
  - Dealer-owned mode: SendGrid account (states that EU-region accounts are not supported and asks staff to confirm the region before continuing), Keys (`ConnectionKeysForm` for SendGrid, listing the eight permissions the key needs from the guide), Connect account (`adoptEmailAccount`; a foreign or other-connection webhook needs the same confirmation as Task 14; `webhook-limit-reached`, `sendgrid-webhook-create-forbidden`, `sendgrid-region-not-supported`, `mode-switch-not-supported` shown with remedies), Own domain (required: at least one), Test email, Go live.
  - The wizard shows the four go-live conditions for dealer-owned email as a checklist with each one's state, and "Go live" is enabled only when the server allows it; the server's refusal (`own-domain-required`, `sendgrid-not-connected`) is shown if it comes.
  - A store without a usable own domain in dealer-owned mode is listed as "Not live: needs its own domain".
  - Drift banner for `webhooks-changed`, `sendgrid-auth-failed`, `sendgrid-forbidden` with the guide's repair.
  - Read-only for a Closed dealer.

- [ ] **Step 1: Write the failing tests:** `Managed_email_steps_in_order`; `Own_domain_shows_dns_records_with_copy_and_states`; `Verify_waits_and_checks_now`; `Dealer_owned_steps_and_go_live_checklist`; `Eu_region_must_be_confirmed_before_keys`; `Sendgrid_keys_list_the_eight_permissions`; `Connect_refusals_show_their_remedies`; `Store_without_own_domain_is_listed_not_live`; `Drift_banner_offers_the_repair`; `Email_not_in_contract_links_to_limits`; axe clean.
- [ ] **Step 2:** Run `npm test -- src/features/onboarding/email`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(web): email onboarding in managed, own-domain and bring-your-own modes`.

### Task 16: End-to-end smoke tests, accessibility pass and documentation

**Files:**
- Create: `src/DealerPlatform.Web/e2e/*.spec.ts`, `playwright.config.ts`; `docs/operations/staff-console.md`
- Modify: `README.md`, `docs/operations/admin-console.md` (link, and replace "no screens yet" wording), `docs/superpowers/specs/2026-12-08-admin-console-design.md` (append to the final dated section only: decisions made in this plan)

**Requirements:**
- Playwright smoke suite against the real stack started by the Aspire AppHost (development seed dealer and development operator; providers are the Logging/fake providers the development configuration uses), Chromium only:
  1. Sign in as the development operator (including authenticator enrolment if the seed requires it), see the seeded dealer in the list, sign out.
  2. Create a dealer, open it, suspend it with a reason, see the Suspended pill in the list, reactivate it.
  3. Change a contract limit with a reason and see it in the table.
  4. Open the texting wizard and see the first step selected with its server status.
  5. Keyboard only: reach and operate the status dialog, and close it with Escape, focus returning to the menu button.
- If Chromium cannot be installed or the AppHost cannot run in the build environment, do not fake a pass: commit the suite, mark the task DONE_WITH_CONCERNS, and state exactly which of the five were not run. The Vitest suite remains the gate.
- Accessibility pass over every page with `vitest-axe` (already per page) plus a written keyboard walk-through of each page recorded in the report: tab order, focus visibility, dialog focus, error announcement. Fix what it finds.
- A production build check: `npm run build`, then the Task 1 test host serving the real build: the app loads under the CSP with no console error or CSP violation (one Playwright test against the API serving `wwwroot`, or a .NET test asserting no inline script or style in the built `index.html` and that every referenced asset exists).
- `docs/operations/staff-console.md` for staff, plain language, no internal names: signing in and two-factor, the dealer list, creating a dealer, changing status, contract limits, settings and lead sources, running the texting and email wizards in both modes, what the drift banners mean. It describes the screens that now exist and links to `admin-console.md` for the rules.
- README: "Run it locally" covers the web app (one command with Aspire, the dev URL, how to sign in with the development operator); a status line for this plan.

- [ ] **Step 1:** Write the e2e specs and the production-build check.
- [ ] **Step 2:** Run `npm run e2e` with the AppHost running. Expected: FAIL only where the app has a real defect; fix those.
- [ ] **Step 3:** Do the accessibility walk-through and fixes; write the documents.
- [ ] **Step 4:** Run `npm run lint && npm run typecheck && npm test && npm run check:api && npm run build`, then the Data, Platform and Crm suites. Expected: PASS.
- [ ] **Step 5:** Commit `test(web): end-to-end smoke tests and accessibility pass; docs: staff console guide`.
