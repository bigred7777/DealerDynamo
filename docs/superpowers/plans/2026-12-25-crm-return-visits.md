# CRM return visits Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The server guarantees one open showroom visit per customer per store, always records a return visit, makes a resent walk-in one visit, and lets a stopped greeter or salesperson call the visit's salesperson, hand the visit to the next person up, or take it.

**Architecture:** Three rules are added inside the existing walk-in transaction of `ShowroomService` (retry key, earlier-day close, same-day refusal), plus two small writes on a visit (call, hand over) that reuse the up queue's lock, eligibility rule and the personal "You're up" push. The web's browser-side "same person" memory is deleted and replaced by one stop state in the walk-in dialog driven by the server's 409.

**Tech Stack:** ASP.NET Core (.NET 10), EF Core on SQL Server (Azure SQL Database-compatible), outbox + RabbitMQ + SignalR; React 19 + TypeScript, TanStack Query, own `src/ui` on Radix + CSS Modules; Vitest, Playwright on the Aspire stack.

**Spec:** `docs/superpowers/specs/2026-12-25-crm-return-visits-design.md` (authority). Background: `docs/superpowers/specs/2026-12-23-crm-showroom-design.md` section 12.

## Global Constraints

- Public repository: only made-up data (names like "Jordan Sample", `+15550100`, `example.com`); no secrets.
- .NET build 0 warnings. Frozen `Sql/` files and applied migrations are never edited; one new additive, generated migration only.
- Lock order unchanged: the store's up-queue rows first (`UpQueueService.LockAsync`), then the customer row, the opportunity, the visit.
- Store scoping, permissions and optimistic checks are never weakened; a caller outside the visit's store gets 404, never 403.
- Events and logs carry ids only; no customer name, phone, address or message text in a URL, log, console or error report.
- No `AllowImpersonatedWrite`; CRM is not shown while staff view as a dealer.
- Web: controls follow permissions (no shown-then-403); one save at a time per store; the outcome of every write is said (a toast if the dialog is gone); an unclear outcome (network, 5xx except 503 `service-unavailable`) says so and re-reads; "read again" is claimed only after a read answered; never branch on a problem's title; `aria-disabled`, not native `disabled`; focus never on the body; accessible names start with the visible words; words live in words modules; strict CSP; tokens; injected clock.
- Words: "store", never "rooftop", to dealers; no em dashes; dates "25 Dec 2026", times "8:00 AM".
- Fixed texts (verbatim): outcome of a visit closed by the system `Ended when the customer came back.`; problem type `customer-already-in-showroom`; activity texts `{actor} asked {salesperson} to come back to the customer.` and `The visit was handed from {from} to {to}.` (names resolved on the server when the activity is written, as other activities do; ids only in events).
- Wait before "Hand to the next person up" is offered when the salesperson was told: 2 minutes, one constant.
- Every new or changed screen state gets a mockup under `docs/design/crm/mockups/` and a picture on the website Screens page (JPG full q30 4:4:4 progressive; thumbs q75 640 px).
- Machine: 2 cores, one heavy process at a time; server suites only as the filtered parts used on the showroom work; logs' first line names the commit.

## Review Focus

1. Two walk-ins for one customer at one store sent at the same instant: exactly one visit, the other answered 409 `customer-already-in-showroom` (Task 1 test).
2. A new customer typed with a phone that matches an existing customer who is here today: refused like a chosen customer, and nothing the refused walk-in wrote (contact points) is kept (Task 1 test).
3. A retry key replayed after the first visit has ended, or at another store: the first answers the same visit with `replayed: true`; the second 409 `conflict`; neither writes (Task 1 tests).
4. A store whose day turned at its own midnight in a zone far from UTC: yesterday's open visit is closed and a new one recorded; a store with no time zone refuses instead (Task 1 tests, two zones).
5. Hand over to the next person up when the only available member is the visit's own salesperson, or nobody: 409 `no-salesperson-available`, no change, no event (Task 2 test).

---

### Task 1: Server: retry key, earlier-day close, same-day refusal

**Files:**
- Modify: `src/DealerPlatform.Data/Crm/ShowroomVisit.cs` (property + index), new generated migration `ShowroomVisitClientKey`
- Modify: `src/DealerPlatform.Crm/Showroom/ShowroomService.cs`, `ShowroomResult.cs`
- Modify: `src/DealerPlatform.Api/Endpoints/Crm/ShowroomEndpoints.cs` (`StartAsync` request/response, problem mapping)
- Test: `tests/DealerPlatform.Crm.Tests/ShowroomTests.cs`, `tests/DealerPlatform.Crm.Tests/Api/ShowroomApiTests.cs`, Data tests for the index

**Interfaces:**
- Produces:
  - `ShowroomVisit.ClientKey : Guid?`; filtered unique index `IX_ShowroomVisit_ClientKey (TenantId, ClientKey) WHERE [ClientKey] IS NOT NULL`.
  - `StartVisit(..., Guid? ClientKey)` (new last parameter).
  - `ShowroomOutcome.CustomerAlreadyHere`, `ShowroomOutcome.Conflict` (reuse if one exists); `ShowroomResult.OpenVisit : OpenVisitRef?` with `record OpenVisitRef(Guid VisitId, DateTime ArrivedAt, Guid? SalespersonId)`.
  - `VisitStarted(..., bool Replayed, Guid? EndedEarlierVisitId)`.
  - HTTP: request `clientKey?: uuid`; 201 body gains `replayed: boolean`, `endedEarlierVisitId: uuid | null`; 409 `customer-already-in-showroom` with extensions `visitId`, `arrivedAt`, `salespersonId`.
  - `internal Task<bool> EndInTransactionAsync(ShowroomVisit visit, List<UpQueue> queue, string outcome, DateTime now, CancellationToken ct)`: the body of today's depart (sets `DepartedAt`/`Outcome`, frees the salesperson's queue status under the same condition, enqueues `visit_ended`, returns whether the queue changed), used by `DepartAsync` and by the earlier-day close.

- [ ] **Step 1: failing service tests** in `ShowroomTests.cs` (names are the contract):
  - `A_replayed_key_answers_the_first_visit_and_writes_nothing` (same store, same customer; also after that visit ended)
  - `A_key_used_at_another_store_or_for_another_customer_is_a_conflict`
  - `An_open_visit_from_an_earlier_store_day_is_ended_and_a_new_one_recorded` (theory: `America/New_York`, `Pacific/Kiritimati`; asserts old `Outcome == "Ended when the customer came back."`, `DepartedAt ==` new `ArrivedAt`, old salesperson's queue status freed when they have no other open visit, `visit_ended` then `visit_started` enqueued, `EndedEarlierVisitId` set, the new visit takes the next turn)
  - `An_open_visit_from_today_refuses_the_walk_in` (asserts `OpenVisit` ids, no row, no event, queue untouched)
  - `A_typed_customer_who_matches_someone_here_today_is_refused_and_nothing_is_kept`
  - `A_store_with_no_time_zone_refuses_as_today`
  - `Two_walk_ins_at_once_for_one_customer_make_one_visit`
  - `Visits_that_are_already_double_can_each_be_ended`
- [ ] **Step 2: run them, see them fail** (filtered: `FullyQualifiedName~ShowroomTests`).
- [ ] **Step 3: entity, index, migration.** Add the property and index; `dotnet ef migrations add ShowroomVisitClientKey` (generated, additive, reversible). Data test: the index exists, is unique and filtered.
- [ ] **Step 4: implement in `StartInTransactionAsync`.** Order: queue lock; key lookup (found: answer or conflict, before any other check); the existing refusals; customer matched or created and its row locked; open-visit check by `(TenantId, RooftopId, CustomerId, DepartedAt IS NULL)` with `UPDLOCK`; day comparison through `RooftopClock` (the store's day of `ArrivedAt` against the store's today); earlier day: `EndInTransactionAsync` for each such visit, then continue; today or no zone: abort with `CustomerAlreadyHere`. Choose the taker AFTER the earlier-day close so a salesperson it freed can be chosen. Unique violation on the key index: run the unit again (it then replays).
- [ ] **Step 5: endpoint.** Bind `clientKey`; map the new outcome to 409 `customer-already-in-showroom` (title `The customer is in the showroom already.`), `Conflict` to 409 `conflict`; add the two response fields. API tests: shapes, statuses, a bad `clientKey` is 400, the extensions carry ids only.
- [ ] **Step 6: run** Data tests, Crm parts A and B. Expected: all pass, 0 warnings.
- [ ] **Step 7: commit** (`feat(crm): one open showroom visit per customer, return visits and a retry key`).

### Task 2: Server: call the salesperson, hand over; OpenAPI

**Files:**
- Modify: `ShowroomService.cs`, `ShowroomResult.cs`, `ShowroomEndpoints.cs`, `src/DealerPlatform.Crm/Showroom/ShowroomEvents.cs` (or where the events live), the Workers' `RealtimeNotificationHandler`
- Modify: `src/DealerPlatform.Web/openapi/v1.json`, `src/api/schema.d.ts` (regenerated)
- Test: `ShowroomTests.cs`, `Api/ShowroomApiTests.cs`, `tests/DealerPlatform.Platform.Tests/Realtime/RealtimeNotificationHandlerTests.cs`, the OpenAPI tests

**Interfaces:**
- Consumes: `UpQueueService.LockAsync`, `LeadRouter.IsEligibleAsync`/`EligibleUsersAsync`, `UpQueueService.MoveToBottom`, `HasOpenVisitAsync`, `EndInTransactionAsync`'s queue-freeing rule (extract it as `FreeIfIdle(queue, salespersonId, exceptVisitId)` and reuse).
- Produces:
  - `Task<ShowroomResult> CallSalespersonAsync(Guid visitId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)`; result carries `Called : bool` (false inside the one-minute window or when the visit has no salesperson).
  - `Task<ShowroomResult> HandOverAsync(Guid visitId, HandOverTo to, Guid? expectedSalespersonId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)`; `enum HandOverTo { Next, Me }`; result carries the new `SalespersonId`.
  - Events (ids only): `crm.showroom.visit_called (VisitId, RooftopId, SalespersonUserId, ActorUserId)`; `crm.showroom.visit_handed_over (VisitId, RooftopId, FromUserId?, ToUserId, ActorUserId)`.
  - Realtime: `visit_called` pushes the existing personal client method `assigned` to the salesperson (same payload shape as a started visit, so the web shows "You're up"); `visit_handed_over` pushes `assigned` to `ToUserId` (unless they are the actor) and a new personal client method `handedOver { visitId, rooftopId, toUserId }` to `FromUserId` (unless they are the actor); both after the handler's tenant check.
  - HTTP: `POST /api/showroom/visits/{id:guid}/call` (`lead.write`) → 200 `{ called: boolean }`; `POST /api/showroom/visits/{id:guid}/handover` body `{ to: "next" | "me", expectedSalespersonId: uuid | null }` → 200 `{ salespersonId }`. `to: "next"` needs `lead.write`; a caller holding `lead.assign` may hand over whether or not the salesperson was told (the tell-first wait is a page rule for others). `to: "me"`: the caller must pass `LeadRouter.IsEligibleAsync` at the visit's store, else 403 is NOT used: answer 400 `to` "You cannot take customers at this store." Ended visit or another salesperson than expected: 409 `conflict`. Nobody to hand to: 409 `no-salesperson-available`. Outside the caller's stores or unknown: 404.
  - Operation ids: `callShowroomVisitSalesperson`, `handOverShowroomVisit`.
  - The one-minute call window: the latest `visit_called` activity of the visit (the activity written by the call carries the visit's opportunity and `OccurredAt`); no new column.

- [ ] **Step 1: failing tests** (names are the contract):
  - `A_call_tells_the_salesperson_and_is_recorded_once_a_minute`
  - `A_call_for_a_visit_with_no_salesperson_or_an_ended_visit_sends_nothing`
  - `Hand_over_to_the_next_person_up_takes_that_persons_turn` (new salesperson `WithCustomer` and at the bottom; old one freed when idle; opportunity's salesperson follows the visit as `ApplyVisit` does; activity written; event enqueued before `upqueue.changed`)
  - `Hand_over_skips_the_visits_own_salesperson_and_people_who_cannot_take_customers`
  - `Hand_over_with_nobody_available_changes_nothing`
  - `A_salesperson_may_take_the_visit_and_no_turn_is_taken` (queue order unchanged; their status `WithCustomer` if they are a member)
  - `Someone_who_cannot_take_customers_here_cannot_take_the_visit`
  - `Hand_over_of_a_visit_whose_salesperson_changed_is_a_conflict`
  - Realtime handler: called → `assigned` to the salesperson only; handed over → `assigned` to the new, `handedOver` to the old, nothing to the actor, nothing across tenants.
  - API: statuses and shapes of both routes; 404 outside the store; permissions.
- [ ] **Step 2: run, see them fail.**
- [ ] **Step 3: implement** services (each in `LeadTransaction.RunAsync`, queue lock first, visit row `UPDLOCK`), endpoints with documentation metadata, events, handler.
- [ ] **Step 4: regenerate OpenAPI and types** (`npm run check:api` passes; 151 operations).
- [ ] **Step 5: run** Crm parts A and B, Platform parts A and B. Expected: all pass, 0 warnings.
- [ ] **Step 6: commit** (`feat(crm): call a visit's salesperson and hand a visit over`), then the OpenAPI commit.

### Task 3: Web: the stop in the walk-in dialog, the retry key, the browser memory removed

**Files:**
- Modify: `src/DealerPlatform.Web/src/features/crm/showroom/LogWalkInDialog.tsx`, `visitWrites.ts`, `showroomWords.ts`, `walkInRules.ts`, `CustomerVisitAction.tsx`, `src/test/fixtures/crmShowroom.ts`
- Delete: `walkInTries.ts` and its uses
- Create: `showroom/AlreadyHere.tsx` (+ test, CSS module), `showroom/handOver.ts` (the two writes)
- Test: `LogWalkInDialog.test.tsx`, `AlreadyHere.test.tsx`, `walkInRules.test.ts`, `CustomerVisitAction.test.tsx`, `fixtures/crmShowroom.test.ts`

**Interfaces:**
- Consumes: Task 1 and 2 HTTP contracts; `crmKeys.upQueue/openVisits/showroomBoards`; the store's people (names by id) the page already holds; `/api/me` permissions and whether the caller can take customers at the store (`UpQueueEntry.CanTakeCustomers` for members; for a non-member use the caller's `lead.write` at the store plus the server's answer: show "Take this customer myself" to a caller with `lead.write` who is a salesperson role member per `/api/me`; if `/api/me` cannot tell, show it to members of the up queue only).
- Produces:
  - `useCallSalesperson(store)`, `useHandOver(store)` in `handOver.ts`: `mutate({ visitId, to, expectedSalespersonId })`; on success invalidate up queue, open visits, boards.
  - `<AlreadyHere visit={{ visitId, arrivedAt, salespersonId }} store canTake canAssign onShowVisit onDone />`.
  - `HAND_OVER_WAIT_MS = 120_000` in `showroomWords.ts`'s sibling constants module.
  - Fake server: follows section 4 of the spec (key replay, earlier-day close with the fake clock's store day, same-day 409, call window, hand over rules).

- [ ] **Step 1: fake server first**, with its own tests for each server rule (names mirror Task 1 and 2 tests).
- [ ] **Step 2: failing component tests:**
  - the dialog makes one `clientKey` when it opens and sends the same key on every try; a new open makes a new key
  - 409 `customer-already-in-showroom` shows the stop: "{name} has been with this customer since {time}." (a visit with no salesperson: "This customer has an open visit since {time}."), and no save button
  - "Tell {name} the customer is waiting" → "{name} was told at {time}."; pressed again within a minute says the same and sends once
  - "Hand to the next person up" is absent for a non-manager until told + 2 minutes (injected clock), present at once when the salesperson is away, not in the queue, or the visit has none, and always for `lead.assign`
  - "Take this customer myself" only for someone who can take customers at the store
  - hand over success: toast "{customer}'s visit is now with {name}.", dialog closes, focus to the visit's row; 409 `no-salesperson-available` and `conflict` say so and re-read; unclear outcome says so and re-reads
  - a replayed 201 is treated as saved (no second toast wording, no error)
  - 201 with `endedEarlierVisitId`: the toast adds "Their visit of {date} was still open and has been ended."
  - the tick "This is not the same person" no longer exists for a chosen customer or a typed person with a phone or email; the name-only warning for a person typed as new remains
  - `CustomerVisitAction` shows the same stop
  - axe on each state
- [ ] **Step 3: run, see them fail.**
- [ ] **Step 4: implement;** delete `walkInTries.ts`, the tries plumbing and the rules the server replaced; keep `walkInRules.ts` to the name-only warning.
- [ ] **Step 5: web checks** (`check:api`, `typecheck`, `lint`, `npm test`, `build`; remove the build output). Expected: exit 0.
- [ ] **Step 6: mockups and website pictures** for: the stop (told / not told / hand over offered / salesperson view with "Take this customer myself"), the later-day toast. Update the "already here" board.
- [ ] **Step 7: commit** (`feat(web): a customer who is here stops a second walk-in; tell, hand over or take`), mockups in their own commit.

### Task 4: Web: hand over from the open visits, and being told

**Files:**
- Modify: `showroom/OpenVisits.tsx`, `VisitParts.tsx`, `showroomWords.ts`, `features/crm/useCrmLive.ts`, `src/api/realtime.ts`, `src/test/fixtures/crmShowroom.ts`
- Test: `OpenVisits.test.tsx`, `showroomLive.test.tsx`

**Interfaces:**
- Consumes: `useHandOver`, the realtime client method `handedOver { visitId, rooftopId, toUserId }`, `assigned` (unchanged).
- Produces: each open visit's actions gain "Hand to the next person up" (`lead.assign`) and "Take this customer myself" (someone who can take customers, not the visit's own salesperson); a toast for the earlier salesperson "{customer}'s visit was handed to {name}." (an ordinary toast, not one that stays); "You're up" for the new salesperson as today.

- [ ] **Step 1: failing tests:** the two actions follow permissions and are absent on the caller's own visit; success, 409 and unclear outcomes are said and re-read; `handedOver` raises the toast once, closes a "You're up" still showing for that visit, and re-reads the lists; nothing is raised for another store's visit when the person no longer has that store.
- [ ] **Step 2: run, fail; Step 3: implement; Step 4: web checks; Step 5: mockups and pictures** (open visits with the menu; the "handed to" toast); **Step 6: commit** (`feat(web): hand a visit over from the open visits`).

### Task 5: End to end, guide, as built

**Files:**
- Modify: `src/DealerPlatform.Web/e2e/crm-showroom.spec.ts`
- Modify: `docs/operations/crm-showroom.md`, `README.md` (if it lists the screens), `website/screens/crm-showroom.html`, the showroom design section 12.5 and 12.7 (strike what this work closed), this work's spec gains "As built"
- Test: the spec itself

- [ ] **Step 1: e2e steps** (serial, in the existing spec's style, no fixed sleeps): a second walk-in for a customer who is here is stopped; "Tell" raises "You're up" in the salesperson's page; "Hand to the next person up" as a manager moves the visit and tells both people; a salesperson takes a visit; a retried save (first answer dropped by route interception) makes one visit. The later-day return is covered by server tests only (the test stack cannot move a store's day): say so in "As built".
- [ ] **Step 2: run** `npm run e2e` (whole set) and `npm run e2e:build` on the committed, clean tree; stop the stack.
- [ ] **Step 3: guide and website wording** from the words modules (every quoted label must match); the go-live checklist line: the migration adds a column and a filtered unique index (online-safe: nullable column, index over no rows).
- [ ] **Step 4: As built** in the spec (what was built, checks of record, not verified, gaps); showroom design 12.5/12.7 updated.
- [ ] **Step 5: commit** (`test(e2e): return visits`, `docs: return visits guide and as built`).

## Decisions made while planning

- Routes follow the existing `/api/showroom/visits/{id}/...` shape, and the hand over names the salesperson the caller saw instead of a row version (the open-visits answer carries no row version); the spec was corrected to match.
- No new column for the call window: the call's own activity is the record.
- A manager may hand over without telling first; the tell-first wait binds everyone else and lives in the page, because the server cannot know whether a person looked.
