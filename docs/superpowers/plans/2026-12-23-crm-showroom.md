# CRM Showroom Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A greeter, a salesperson and a sales manager run the showroom floor from one page, `/crm/showroom`: the up queue, who is in the showroom now, the visits that left on a chosen day, logging a walk-in, ending a visit, and a "You're up" toast.

**Architecture:** Seven additive server pieces first (a "move one person" queue operation, `canTakeCustomers` on queue entries, an open-visits query, a `no-time-zone` answer on the board, `customerCreated` on the walk-in answer, the acting user on `crm.showroom.visit_started` with a personal push to the salesperson), then the twelve showroom operations enter the OpenAPI document and the typed client. The web adds one feature folder `src/features/crm/showroom` inside the existing CRM area, following every rule the daily-work project established; live updates and the toast go through the existing `useCrmLive`.

**Tech Stack:** ASP.NET Core (.NET 10), EF Core on SQL Server with row-level security, Microsoft.AspNetCore.OpenApi, SignalR, React 19 + TypeScript, TanStack Query 5, openapi-fetch, React Hook Form + Zod 4, Radix + CSS Modules, MSW, Vitest + vitest-axe, Playwright against the Aspire stack.

**Spec:** `docs/superpowers/specs/2026-12-23-crm-showroom-design.md` (authority; sections 2 and 8 bind every task). The rules established while project 1 was built are in `docs/superpowers/specs/2026-12-18-crm-daily-work-design.md` section 12 and bind this project too.

## Global Constraints

From the design, section 8 and its anti-goals (binding on every task):
- Typed client generated from the OpenAPI document; reads with `readApi`, writes only through `useAppMutation`; realtime only through `src/api/realtime.ts` and `useCrmLive`.
- Strict content security policy: no inline styles or style props, colours only from the tokens file. Own `src/ui` components on Radix and CSS Modules; no other UI kit.
- WCAG 2.1 AA: keyboard, labels, focus, contrast; an axe check for every page and dialog state in unit tests and at every visited state in the end-to-end run. Status is never colour alone.
- Injected clock for anything that depends on time (no bare `Date`); the store's time zone for "today" and for every time shown.
- Words in words modules; "store" never "rooftop" in anything a dealer reads; no em dashes anywhere; dates like 23 Dec 2026, times like 8:00 AM.
- Every write: one save at a time; an unclear outcome (`isUnclearOutcome` in `features/crm/crmProblems.ts`: every 5xx except a 503 of type service-unavailable, and network failures) says "We could not tell whether ..." and re-reads; nothing is resent by itself.
- Never the native `disabled` attribute on a control that can hold focus (`aria-disabled`); focus is never left on the page body after a write, a reload, or a row disappearing (tests assert `toHaveFocus`).
- Dialogs are held at page level and survive their row leaving the list. Cache keys carry the store; a store or person change resets page state and memories. Filters and memories never go to the address, history state or browser storage.
- A record is judged by its own store, never the selected store.
- Anti-goals: a walk-in logged twice after an unclear outcome; a customer's name, phone or email in a URL, log, console, error report, push or browser storage; a control shown to someone who may not use it; one store's queue or visitors under another store; a queue order acted on stale without saying so; any weakening of store scoping, the queue's fairness rules or the customer-matching rule.

Repository rules:
- Public repository: made-up people (Morgan Example, Riley Example, Avery Fictional, Pat Sample, Harbor Motors), `example.com` addresses, 555 numbers (`+15550100xx`), no secrets, key values, tenant ids or real names in any committed file, picture or mockup.
- No `AllowImpersonatedWrite` on any new endpoint; the web impersonation allow-list is not changed; the CRM is not shown under staff view-as.
- Store scoping on the server: a store outside the person's stores for the route's permission answers 404 (`not-found`), never 403. The path segment stays `{rooftop}` as in `ShowroomEndpoints.cs` (the file's header says why).
- No schema change is expected. Frozen `Sql/*.sql` files and applied migrations are never edited. If a builder finds a schema change is truly needed, stop and hand back with the reason. Any SQL is Azure SQL Database compatible. No `EXECUTE AS OWNER`.
- Events and pushes carry ids only. No personal data in logs.
- .NET build: 0 warnings. Web: `npm run check:api`, `typecheck`, `lint`, `npm test`, `npm run build` clean (remove the `src/DealerPlatform.Api/wwwroot` build output afterwards).
- After any API change: regenerate `src/DealerPlatform.Web/openapi/v1.json` and `src/api/schema.d.ts` as `src/DealerPlatform.Web/README.md` "Regenerating API types" says.
- The CRM feature folder imports only itself, `src/features/shared/`, `src/app`, `src/api` and `src/ui`.
- Commits end with:
  ```
  Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
  Claude-Session: https://claude.ai/code/session_01EXwUJSfHAVhcEZtD4x7jAz
  ```
- Test machine: two cores and 7 GB. ONE test or build process at a time. `DealerPlatform.Platform.Tests` and `DealerPlatform.Crm.Tests` are never run whole: while working run only the task's test classes (`--filter`); at the end of a server task run the affected suite in its two filtered parts (Platform A = `FullyQualifiedName~DealerPlatform.Platform.Tests.Api.`, B = the rest; Crm A = the Messaging, Onboarding, Api and Campaigns namespaces, B = the rest), each via `nohup` into a log whose first line names the commit. Web: `npx vitest run <paths>` while working, the five web checks once at the task's end.
- Unit tests never use real waits. End-to-end waits are on visible conditions only, and tests pass at any time of day.

Every web task that adds or changes a screen ends with two steps:
- **Mockups:** each screen and important state as a `.dc.html` artboard under `docs/design/crm/mockups/` (same structure as the existing ones, made-up data, the real built wording), listed in `docs/design/crm/README.md` and `docs/design/crm/mockups/canvas.json`.
- **Website:** each artboard as an `<article class="screen">` (unique `id` prefixed `crm-showroom-`) on a new page `website/screens/crm-showroom.html`, group "CRM: showroom", linked from `website/screens.html` with its count; picture `website/images/mockups/<name>.jpg` captured at 1280 px from the artboard (JPG quality 30, 4:4:4, progressive) and thumbnail (quality 75, 640 px), as `website/README.md` describes. Update the screen totals wherever they are stated.

## Review Focus

1. **A manager presses Move up on a queue that changed a second earlier** (a walk-in sent its taker to the bottom): the request names the neighbour the screen showed (`passingUserId`); the server refuses with 409 when they are no longer neighbours, the screen shows "The queue changed. It has been reloaded." with the fresh queue and focus on a sensible control, and nothing reverts the walk-in. Server test in the Task 1 review fix (first commit of Task 2), web test in Task 4.
2. **A visit left open overnight at a store whose "today" has moved on, and at a store with no time zone:** it is still listed under "In the showroom now" with its date, can be ended, and the no-time-zone store makes no board request. Server test in Task 2, web tests in Task 5.
3. **An unclear outcome while logging a walk-in** (the server answered 500 after committing): the dialog stays with what was typed, says it could not tell, re-reads the open visits, shows the customer as already in the showroom, and a second press cannot log a second visit for them. Web test in Task 6.
4. **A queue member who was disabled or no longer works leads at the store:** shown as "Cannot take customers here", never named as "Next up", skipped exactly as the server skips them; a manager can remove them. Server test in Task 1, web test in Task 4.
5. **A push for another store, or for a visit the person logged themselves:** no toast; another store's push reads nothing. A visit that ends under an open End visit dialog never closes it silently. Web tests in Task 7 and Task 5.

---

### Task 1: Server: the up queue says who can take customers, and one person can be moved (design 6.5, 6.6)

**Files:**
- Modify: `src/DealerPlatform.Crm/Showroom/UpQueueService.cs`, `src/DealerPlatform.Crm/Showroom/ShowroomResult.cs` (if a new outcome is needed)
- Modify: `src/DealerPlatform.Api/Endpoints/Crm/ShowroomEndpoints.cs`
- Test: `tests/DealerPlatform.Crm.Tests/ShowroomTests.cs` (service), `tests/DealerPlatform.Crm.Tests/Api/` (a new `ShowroomApiTests.cs` if none covers the routes)

**Interfaces:**
- Produces: `UpQueueEntry(Guid UserId, string DisplayName, int Position, string Status, bool CanTakeCustomers)`; `CanTakeCustomers` is `LeadRouter.IsEligibleAsync(db, userId, rooftopId)` for that member (the rule `ShowroomService.StartVisitAsync` uses), computed for the whole queue without a query per member beyond what `IsEligibleAsync` itself costs today (a batched form beside it is welcome, with a test that it equals the single form).
- Produces: `UpQueueService.MoveAsync(Guid rooftopId, Guid userId, MoveDirection direction, CancellationToken ct)` with `enum MoveDirection { Up, Down }`: under the queue lock, swaps the member with the neighbour in that direction; a move past either end changes nothing (no event); a non-member is `NotInQueue`.
- Produces: `POST /api/showroom/{rooftop}/up-queue/move {userId, direction: "up" | "down"}` (`lead.assign`; store outside scope 404; non-member 404 "No such member of the up queue."; bad direction 400) answering 200 with the queue, like the other queue changes.

- [ ] **Step 1: Failing tests** in `ShowroomTests`: `Move_up_swaps_with_the_member_above_and_enqueues_changed`; `Move_down_from_the_bottom_changes_nothing_and_enqueues_nothing`; `Move_applies_to_the_queue_as_it_is_now` (seed A,B,C; a walk-in sends A to the bottom giving B,C,A; `Move(C, Up)` gives C,B,A and A stays at the bottom); `Move_of_a_non_member_is_NotInQueue`; `List_marks_a_disabled_member_and_one_without_lead_write_as_unable_to_take_customers`; `CanTakeCustomers_matches_who_an_unnamed_walk_in_goes_to` (the first entry with Status Available and CanTakeCustomers true is the taker). API tests: permission (`lead.write` only is 403, `lead.assign` 200), scope 404, non-member 404, direction 400.
- [ ] **Step 2: Run them** (`dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~Showroom"`): expected FAIL (members do not exist).
- [ ] **Step 3: Implement** `MoveAsync` through the existing `ChangeAsync` (same lock, same names-before-transaction rule, same `crm.upqueue.changed`), the field on `ListAsync`, and the route.
- [ ] **Step 4: Run the filter again**: expected PASS. Then the Crm suite parts A and B, one at a time, logs kept.
- [ ] **Step 5: Commit** `feat(crm): move one person in the up queue; queue entries say who can take customers`.

### Task 2: Server: open visits, the board without a time zone, new-or-existing customer, who logged it (design 6.2, 6.3, 6.4, 6.7)

**Files:**
- Modify: `src/DealerPlatform.Crm/Showroom/ShowroomService.cs`, `ShowroomResult.cs`, `src/DealerPlatform.Crm/Contracts/CrmEvents.cs`
- Modify: `src/DealerPlatform.Api/Endpoints/Crm/ShowroomEndpoints.cs`, `src/DealerPlatform.Api/Hosting/ProblemTypes.cs`
- Modify: `src/DealerPlatform.Workers/Handlers/RealtimeNotificationHandler.cs`
- Test: `tests/DealerPlatform.Crm.Tests/ShowroomTests.cs`, the API test file of Task 1, the realtime handler's existing test class

**Interfaces:**
- Produces: `ShowroomService.OpenVisitsAsync(Guid rooftopId, CancellationToken ct)` returning `OpenVisits(IReadOnlyList<BoardVisit> Visits, bool More)`: visits at the store with `DepartedAt == null`, the 200 newest by `ArrivedAt` (const `MaxOpenVisits = 200`), answered oldest first; `More` true when others exist. Names as `BoardAsync` reads them (one customer read, one people-directory read). Needs no time zone.
- Produces: `GET /api/showroom/{rooftop}/open-visits` (`lead.read`; scope 404) answering `{visits: [...], more}`.
- Produces: `GET .../board` at a store with no or an unknown time zone answers 409 with problem type `ProblemTypes.NoTimeZone` (`Base + "no-time-zone"`, title "The store has no time zone."), through `RooftopClock.TryZoneForAsync`. Nothing else about the board changes.
- Produces: `VisitStarted(Guid VisitId, Guid CustomerId, Guid OpportunityId, Guid SalespersonId, bool CustomerCreated)` and `StartVisitResponse(..., bool CustomerCreated)`: false when `CustomerId` was given or `CreateFromMatchAsync` reused an existing customer (use what `CustomerFromMatch` already reports; if it does not report it, add the flag there with a test).
- Produces: `ShowroomVisitStartedEvent(Guid VisitId, Guid RooftopId, Guid SalespersonId, Guid? ActorUserId = null)`, set from `db.Tenant.UserId` in `StartVisitAsync` (as `LeadAssignedEvent.ActorUserId` is set); a payload without the member still deserialises.
- Produces: the realtime handler sends the personal copy (`NotificationsHub.AssignedMethod`, the same client method the lead assignment uses, with the event type and payload) to `u:{salespersonId}` for `crm.showroom.visit_started` when that user belongs to the event's tenant. The tenant-wide `notify` is unchanged.

- [ ] **Step 1: Failing tests**: `Open_visits_include_one_that_arrived_on_an_earlier_day`; `Open_visits_are_capped_at_the_newest_and_answered_oldest_first` (seed 201: the oldest is missing, `More` true, order ascending); `Open_visits_never_include_another_store`; `Open_visits_answer_at_a_store_with_no_time_zone`; `Board_at_a_store_with_no_time_zone_is_no_time_zone_not_an_error` (API: 409 and the type); `Start_reports_customerCreated_true_for_a_new_person_and_false_for_a_match_and_for_a_given_customer`; `Visit_started_carries_the_actor`; handler tests `Visit_started_also_goes_to_the_salesperson_personally` and `...not_to_a_user_of_another_tenant`; API permission and scope tests for the new route; a name that cannot be decrypted reads `PeopleDirectory.UnavailableName`.
- [ ] **Step 2: Run** the Showroom filter and the handler's class: expected FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run again**: PASS. Then Crm parts A and B and Platform parts A and B (the handler and `ProblemTypes` are shared), one at a time.
- [ ] **Step 5: Commit** `feat(crm): open showroom visits, a no-time-zone answer, and who logged a walk-in`.

### Task 3: The showroom operations in the OpenAPI document and the typed client (design 6.1)

**Files:**
- Modify: `src/DealerPlatform.Api/Endpoints/Crm/ShowroomEndpoints.cs` (maps only: `.Documented().WithName().WithTags("Crm").Produces.../WithProblem`, as the other CRM endpoint files do)
- Modify: `tests/DealerPlatform.Platform.Tests/Api/OpenApiTests.cs` (the CRM operations table)
- Modify (generated): `src/DealerPlatform.Web/openapi/v1.json`, `src/DealerPlatform.Web/src/api/schema.d.ts`

**Interfaces:**
- Produces operation ids: `getUpQueue`, `joinUpQueue`, `leaveUpQueue`, `stepAwayFromUpQueue`, `returnToUpQueue`, `reorderUpQueue`, `moveInUpQueue`, `removeFromUpQueue`, `startShowroomVisit`, `endShowroomVisit`, `getShowroomBoard`, `getOpenShowroomVisits`. Typed responses: the queue as an array of `UpQueueEntry`; `BoardVisit` rows; `{visits, more}`; `StartVisitResponse`; problems 400, 403, 404, 409 (`no-salesperson-available`, `visit-already-ended`, `conflict`, `no-time-zone`) and 503 where the names are read.
- No impersonation headers on any of them.

- [ ] **Step 1: Extend the OpenAPI test table** with the twelve ids, methods and paths, and the documented status codes: run `--filter "FullyQualifiedName~OpenApiTests"`: FAIL.
- [ ] **Step 2: Document the maps**, regenerate the document and the types.
- [ ] **Step 3: Run** the OpenAPI tests (PASS), `npm run check:api`, `npm run typecheck`. Platform part A.
- [ ] **Step 4: Commit** `feat(api): showroom operations in the OpenAPI document`.

### Task 4: Web: the Showroom page, its fake server, and the up queue (design 5.1, 5.2 "Up queue panel")

**Files:**
- Create: `src/features/crm/showroom/ShowroomPage.tsx`, `ShowroomPage.module.css`, `UpQueuePanel.tsx`, `showroomWords.ts`, `showroomQueries.ts`, `queueWrites.ts`, and their tests
- Create: `src/test/fixtures/crmShowroom.ts` (MSW handlers and state, typed from the schema)
- Modify: `src/features/crm/area/crmPages.ts` (`showroom: (a) => a.can("lead.read")`), `CrmShell.tsx` (menu entry "Showroom" after Appointments), the CRM route table and `src/app/paths.ts` (`paths.crm.showroom`), `src/features/crm/crmKeys.ts` (`upQueue(store)`, `openVisits(store)`, `showroomBoard(store, day)`), `src/test/fixtures/crm.ts` (register the handlers)

**Interfaces:**
- The fake server keeps the real rules: join adds at the bottom (409 when a member), leave closes the gap, away keeps the position, back restores, move swaps only when `passingUserId` is still the neighbour in that direction (409 otherwise), remove 404 for a non-member, permissions 403, store scoping 404, `canTakeCustomers` from a per-person switch the tests can flip. Its state resets after each test.
- Produces: `useUpQueue(store)`; `useQueueChange(store)` (join, leave, away, back, move, remove), each replacing the cached queue with the answer; a refusal that means the queue moved (409 conflict, 404 on move or remove) re-reads and returns the words "The queue changed. It has been reloaded.".
- The page header follows `CrmPageHeader` (store name and the store's today; no date at a store with no time zone).

- [ ] **Step 1: Fake server tests first** (`crmShowroom` handlers exercised through the typed client): the rules above.
- [ ] **Step 2: Failing page tests**, each with an axe check: the menu entry and a direct visit follow `lead.read` at the selected store (and change when the store changes); loading; empty ("Nobody is in the up queue."); members in order with position, name and status words; "Next up: {name}" is the first Available member with `canTakeCustomers`, and "Nobody is available. A walk-in needs a named salesperson." otherwise; a member with `canTakeCustomers` false reads "Cannot take customers here"; my own actions by state (not a member: Join; member Available: Leave, Step away; Away: Leave, I'm back; With a customer: Leave, Step away) only with `lead.write`; manager controls only with `lead.assign`, no Move up on the first row and no Move down on the last; Remove confirms naming the person; after a move focus is on the same person's button and the change is announced in a polite status line; Review Focus 1 (the stored queue changed before the press: the move sends `passingUserId`, the fake answers 409, the reloaded queue and the words are shown, the walk-in's taker stays at the bottom); a refused change shows the reloaded queue and the words; an unclear outcome re-reads and says so; one save at a time; a 503 says names cannot be read right now; switching the store shows the other store's queue and never the first one's rows.
- [ ] **Step 3: Implement.** The board area renders a placeholder heading only (Task 5 fills it).
- [ ] **Step 4: The five web checks.**
- [ ] **Step 5: Mockups and website** (page with a full queue as a salesperson; as a manager; empty).
- [ ] **Step 6: Commit** `feat(web): Showroom page and the up queue` and `docs: showroom mockups and website screens (queue)`.

### Task 5: Web: who is in the showroom, earlier visits, ending a visit (design 5.2, 5.4)

**Files:**
- Create: `src/features/crm/showroom/OpenVisits.tsx`, `LeftOnDay.tsx`, `EndVisitDialog.tsx`, `visitWrites.ts`, `showroomTime.ts` (time in store, "since yesterday") and tests
- Modify: `ShowroomPage.tsx`, `showroomQueries.ts`, `showroomWords.ts`, `src/test/fixtures/crmShowroom.ts`

**Interfaces:**
- Produces: `useOpenVisits(store)`; `useShowroomBoard(store, day)` enabled only when the store has a time zone (from `/api/me`); `useEndVisit(store)`.
- The day memory lives in the CRM area's memory keyed by store and person (as the dashboard range does), default the store's today.
- Quick outcomes (words module): "Sold", "Left a deposit", "Will come back", "Left without buying", "Went to finance".

- [ ] **Step 1: Failing tests**, each state with axe: open visits oldest first with customer (a link only with `customer.read`), up type in words, salesperson, arrival time in the store's zone, time in store from the injected clock; a visit from an earlier day shows its date and "since yesterday" or "since {date}" (Review Focus 2); `more` shows "Only the 200 most recent open visits are shown."; empty "Nobody is in the showroom."; End visit only with `lead.write`; the Left section lists only ended visits of the chosen day, newest first, with both times, time in store and outcome; days after today refused before any request; the day is remembered per store and reset on a person change; a store with no time zone shows the section's message and makes NO board request while the queue and open visits work; each part loads and fails on its own with Try again; End visit: outcome required, 200 characters with a counter, a quick choice fills the text; `visit-already-ended` says "Someone already ended this visit." and reloads; unclear outcome re-reads and keeps the text; the dialog survives its row leaving the list (a re-read removes the visit while the dialog is open: the dialog stays and says the visit has ended); after saving, focus is on the "In the showroom now" heading; clock-change day and month-end cases for the times.
- [ ] **Step 2: Implement.**
- [ ] **Step 3: The five web checks.**
- [ ] **Step 4: Mockups and website** (full floor; overnight visit; no time zone; End visit; an earlier day).
- [ ] **Step 5: Commits** as in Task 4.

### Task 6: Web: Log a walk-in (design 5.3)

**Files:**
- Create: `src/features/crm/showroom/LogWalkInDialog.tsx`, `walkInForm.ts` (Zod schema and mapping), tests
- Modify: `ShowroomPage.tsx` ("Log a walk-in", only with `lead.write`), `visitWrites.ts` (`useStartVisit(store)`), `showroomWords.ts`, the fake server (matching rule: same email, or same phone and last name; `customerCreated`; `no-salesperson-available`; a named person who cannot take customers 400)

**Interfaces:**
- Consumes: the customer picker used by Book and Add task in project 1 (`useCustomerPick`), `PersonPicker` limited to the store's assignable people (the look-up project 1 added), the appointments list filtered by customer for today's hint (Sales type, Scheduled or Confirmed, this store, the store's today).
- Produces: `<LogWalkInDialog store customer? onLogged />`, where a given `customer` fixes the customer step (Task 8 uses it).

- [ ] **Step 1: Failing tests**, each state with axe: find a customer or type a new one (first or last name required, 100 characters, phone and email checked as the customer forms check them); the help line "If this person is already a customer (same email, or same phone and last name), the visit is logged for them."; up type radios with Fresh preselected; the appointment hint preselects Appointment and the appointment's salesperson, only for a Sales appointment today, and the person can change both; "Next up: {name}" default, "Someone else" with the picker; with nobody available the default is unavailable with the explanation and "Someone else" is preselected; a customer already in the showroom at this store cannot be logged: "{Name} is already in the showroom with {person} since 2:10 PM." with a link to the row; success closes the dialog, shows the visit and the toast "Walk-in logged for {salesperson}."; `customerCreated` false after typing a new customer adds "An existing customer was used: {name}."; each refusal in plain words (409 nobody available offers Someone else; 400 on the salesperson; 400 on the customer; field errors under their fields); one save at a time; Review Focus 3 (500 after commit: dialog stays with what was typed, "We could not tell whether the walk-in was logged.", open visits re-read, the customer now shown as already in the showroom, a second press sends nothing); no customer data in the address or storage; focus returns to "Log a walk-in" on cancel.
- [ ] **Step 2: Implement.**
- [ ] **Step 3: The five web checks.**
- [ ] **Step 4: Mockups and website** (find a customer; new customer; appointment hint; nobody available; already in the showroom).
- [ ] **Step 5: Commits.**

### Task 7: Web: live updates and "You're up" (design 5.6)

**Files:**
- Modify: `src/api/realtime.ts` (accept `crm.upqueue.changed`, `crm.showroom.visit_started`, `crm.showroom.visit_ended`; copy `visitId`, `salespersonId`, `actorUserId`, `rooftopId` as ids), `src/features/crm/area/useCrmLive.ts`, `src/features/crm/crmWords.ts` (`live.youAreUp`, `live.openShowroom`), their tests

**Interfaces:**
- Keys re-read: `crm.upqueue.changed` → `crmKeys.upQueue(store)`; `visit_started` and `visit_ended` → `upQueue`, `openVisits`, and `showroomBoard(store, today)`; only for a store that is one of the person's CRM stores.
- Toast: a PERSONAL `crm.showroom.visit_started` whose `salespersonId` is the person, whose `actorUserId` is not, and where the person holds `lead.read` at that store: "You're up: a customer is waiting in the showroom." with the link "Open the showroom" to `paths.crm.showroom`; opening it selects that store when it is not the selected one (as the lead toast's page judges by its own store). Key `crm.showroom.visit_started:{visitId}`; the existing queue, duplicate and person-change rules apply.

- [ ] **Step 1: Failing tests**: the event table (each event, its keys, another store dropped, malformed dropped); Review Focus 5 (own action no toast; the tenant-wide twin raises none; another store none); the toast's words carry no name; a push while the End visit or Log dialog is open keeps the dialog and its text; a reconnect re-reads the three queries.
- [ ] **Step 2: Implement.**
- [ ] **Step 3: The five web checks.**
- [ ] **Step 4: Mockup and website** (the toast on My day).
- [ ] **Step 5: Commits.**

### Task 8: Web: starting a walk-in from the customer and lead pages (design 5.5)

**Files:**
- Modify: the customer page's and the lead page's action areas under `src/features/crm/customers` and `src/features/crm/leads`, their words modules and tests; `showroomQueries.ts` (a customer's open visit at a store, from the open-visits query already cached or read)

- [ ] **Step 1: Failing tests**: "Log a showroom visit" only with `lead.write` at the acting store (the lead's own store on the lead page, the selected store on the customer page); it opens `LogWalkInDialog` with the customer fixed; when the customer has an open visit at that store the control reads "In the showroom now" and links to the Showroom page (selecting that store); the dialog is held at page level; axe for each state; nothing of the customer goes to the address.
- [ ] **Step 2: Implement.**
- [ ] **Step 3: The five web checks.**
- [ ] **Step 4: Mockups and website** (customer page with the button; re-capture pictures of pages whose header changed).
- [ ] **Step 5: Commits.**

### Task 9: End to end (design section 9)

**Files:**
- Create: `src/DealerPlatform.Web/e2e/crm-showroom.spec.ts`
- Modify: `e2e/support/crm.ts` (helpers), `e2e/production-build.spec.ts` (open the Showroom page and a dialog under the CSP listener), `README.md` (duration)

- [ ] **Step 1: Write the journey** (serial; sign-ins kept to three: a manager and two salespeople at one test store with a time zone): both salespeople join; the manager sees no Join problem and moves the second up; the manager logs a walk-in for a new customer with nobody named: the first-up salesperson's open CRM page shows "You're up" and the manager's page shows no such toast (the watcher for the personal frame is attached before the action); the queue shows that salesperson "With a customer" at the bottom; the visit appears under "In the showroom now"; a second walk-in for the same customer is refused on screen; the salesperson ends the visit with a quick outcome; it appears under Left today with the outcome and the salesperson is Available again; the manager starts a walk-in from a customer page; a salesperson sees no Move or Remove controls; the manager removes a member. An accessibility check at both widths at every visited state. No fixed sleeps; passes at any time of day; only made-up data; test dealers closed afterwards as the existing CRM spec does.
- [ ] **Step 2: Run** on the Aspire stack, on the committed tree with a clean `git status`: the new spec alone twice, then `npm run e2e` (whole set) and `npm run e2e:build`. Logs name the commit. Expected: all pass.
- [ ] **Step 3: Commit** `test(e2e): CRM showroom end to end`.

### Task 10: Dealer guide, README, As built

**Files:**
- Create: `docs/operations/crm-showroom.md`
- Modify: `docs/operations/crm-daily-work.md` (the "What is not here yet" line and a pointer), `README.md` (Status cell, Documentation list), `website/screens.html` totals if not already right, `docs/superpowers/specs/2026-12-23-crm-showroom-design.md` (status line; a new section 12 "As built": every departure, what was not verified, known gaps, questions for the owner)

- [ ] **Step 1: Write the guide** for the greeter, the salesperson and the manager: every label quoted exactly as the words modules have it; the queue's rules as the server applies them; who can do what; what the screens refuse and why; what is not here yet. No way around any rule; staff never named; "store" throughout.
- [ ] **Step 2: As built**, from the working ledger: complete and honest, in the form of section 12 of the daily-work design.
- [ ] **Step 3: Check** links, no em dashes, no "rooftop" in dealer-facing text, public-repository data rules.
- [ ] **Step 4: Commit** `docs: CRM showroom guide, README and as built`.

## Decisions made while planning

1. The personal push for a walk-in reuses the client method the lead assignment uses (`assigned`), told apart by the event type, so the web's realtime module needs no new subscription.
2. `canTakeCustomers` is computed when the queue is read, not stored: the queue answer is always as fresh as the roles table.
3. The whole-order `reorderUpQueue` is documented (it exists and is tested) but no screen calls it.
4. One open visit per customer per store is a screen rule (design call 8); the fake server and the real server both accept a second one, and the end-to-end test checks the screen's refusal only.
5. Mockups and website entries are produced inside each web task, not in a task of their own, as in project 1.
