# CRM Daily Work Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A salesperson or BDC agent works a lead from arrival to a booked appointment in a new `/crm` area of the dealership app (My day, leads, customers with their conversation and history, tasks, appointments, the store dashboard), on a small read-side server groundwork.

**Architecture:** Server first: the CRM operations the screens use enter the OpenAPI document by an explicit per-endpoint opt-in; `/api/me` gains each store's permission codes and time zone; list rows gain names (one people-directory read per answer, degrading to "Name unavailable"); new read queries (assignable people, lead sources, sending templates, My day) and filters; one shared "waiting for a reply" rule used by My day and by the inbound push addressee. Two behaviour changes only (design 6, items 7 and 11): the inbound push goes to the person that shared rule names, and a hand-entered lead that routing assigns to nobody goes to the person who entered it (Task 6A); no schema change. Then the web: a new feature folder `src/features/crm` with its own shell on `ConsoleFrame`, a store selector, five new `src/ui` components, CRM pushes in the realtime module, the ten screens and the shared customer workspace, an end-to-end spec, mockups, website pages and a dealer guide.

**Tech Stack:** ASP.NET Core (.NET 10), EF Core on SQL Server with row-level security, Microsoft.AspNetCore.OpenApi, SignalR, React 19 + TypeScript, TanStack Query 5, openapi-fetch, React Hook Form + Zod 4, Radix + CSS Modules, MSW, Vitest + vitest-axe, Playwright against the Aspire stack.

**Spec:** `docs/superpowers/specs/2026-12-18-crm-daily-work-design.md` (sections 5, 6, 7, 9; sections 2 and 8 bind every task). Inventory of the existing API and web patterns: `.superpowers/crm-ui/inventory.md`. The spec is the authority; this plan argues from it. Where the code made the plan decide something the spec does not say, see "Decisions made while planning" at the end.

## Global Constraints

Binding rules of design section 8 (verbatim):
- One React and TypeScript app; typed client generated from the OpenAPI document; reads with `readApi`, writes only through `useAppMutation`; realtime only through the existing realtime module and hooks.
- Strict content security policy: no inline styles, colours only from the tokens file, system fonts. Own `src/ui` components on Radix and CSS Modules. New shared components this project needs (pager, tabs, date and time fields, a picker for people) are added to `src/ui`.
- WCAG 2.1 AA: keyboard, labels, focus, contrast; an axe check for every page state in unit tests and in the end-to-end run.
- An injected clock for anything that depends on time; store time zone for "today".
- Optimistic concurrency wherever the server supports it (lead, opportunity, task, appointment and customer profile changes): a stale change shows "Someone else changed this record after you opened it" with Reload, and keeps what the person typed.
- Nothing about a person in a URL: pages are addressed by record id only. No customer data in logs, the console or error reports.
- Words: the dealer's voice, "store" not "rooftop", no em dashes, dates like 18 Dec 2026, times like 8:00 AM. Words live in words modules.
- Public repository: made-up people, `example.com` addresses and 555 numbers in tests, fixtures, mockups and pictures.
- No module names that differ only by letter case.

Anti-goals of design section 2 (a failure even if it works, verbatim):
- Any screen that lets a user send to a customer the consent rules would refuse, or that hides why a send was refused.
- A customer's name, address, phone number or message text in a URL, a log line, the browser console or an error report.
- A screen that shows a control the signed-in person may not use and answers 403 when they try. Controls follow the person's permissions.
- A list that makes one request per row to show names.
- Weakening any existing guarantee: at-most-once sending, quiet hours, store scoping (a record outside the person's stores is "not found"), optimistic concurrency (a stale change is refused, never silently overwritten).

Repository rules:
- Public repository: made-up people (for example Jordan Sample, Casey Placeholder, Harbor Motors), `example.com` addresses, 555 numbers (`+15550100xx`), no secrets, obviously fake credentials.
- No name, address, phone number, mail domain or message text in logs, URLs, the browser console or error reports. A customer search text is never put in the address bar. Document titles never carry a customer's name.
- Staff never see a dealership person's address; a staff identity is never shown to a dealership user. New answers carry people's names only, never their addresses.
- No `AllowImpersonatedWrite` on any new endpoint. The web impersonation allow-list (`src/api/impersonation.ts`) is not changed; `config/impersonationHeaders.test.ts` stays green unchanged (no CRM operation documents the impersonation headers).
- Store scoping: a record or store outside the person's stores for the route's permission answers 404 (problem type `not-found`), never 403. Store ids in new queries are query values, never a route value named `rooftopId` (the permission filter would answer 403).
- Frozen `Sql/*.sql` files and applied migrations are never edited. This project needs no schema change (every new query reads existing columns and indexes); if a builder finds one is truly needed, stop and make it its own task with the reason. Any SQL is Azure SQL Database compatible.
- .NET build: 0 warnings. Web: `npm run lint`, `npm run typecheck`, `npm run test` and `npm run check:api` clean.
- After any API change: regenerate `src/DealerPlatform.Web/openapi/v1.json` (the `GenerateOpenApiDocument` msbuild target, as `src/DealerPlatform.Web/README.md` "Regenerating API types" says; create an empty `src/DealerPlatform.Api/wwwroot` first if missing, delete it afterwards and rebuild the API with `--no-incremental`) and `src/api/schema.d.ts` (`npm run gen:api`). Never edit either by hand.
- No em dashes anywhere (code, comments, copy, docs). Dates like 18 Dec 2026, times like 8:00 AM. "Store", never "rooftop", in anything a dealer reads (server field names stay `rooftopId`).
- No module names that differ only by letter case (`config/moduleNames.test.ts`).
- Injected clock: `src/features/crm/**` is added to the real-clock lint block in `eslint.config.js`; the CRM area's default clock (`systemNow`) is the one marked exception.
- The CRM feature folder imports only itself, `src/features/shared/`, `src/app`, `src/api` and `src/ui`; the administration area and chat import nothing from it (menu links between areas are slots the route table fills, as `chatEntry` is today).
- Commits end with:
  ```
  Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
  Claude-Session: https://claude.ai/code/session_01EXwUJSfHAVhcEZtD4x7jAz
  ```
- Test machine: two cores and 7 GB. The full `DealerPlatform.Platform.Tests` and `DealerPlatform.Crm.Tests` suites each need about 5 GB and 40 to 50 minutes: while working run only the task's test classes (`--filter`), then the full affected suites once at the task's end, one test process at a time. Web: `npx vitest run <paths>` while working, `npm run test` once at the end.
- End to end needs the Aspire stack (`aspire run`); each sign-in uses one of 10 operator sign-ins per 15 minutes, so the spec signs in as few times as it can.
- Unit tests never use real waits.

Every web task that adds or changes a screen ends with two steps:
- **Mockups:** add the screen and its important states as `.dc.html` artboards under `docs/design/crm/mockups/` (structure as `docs/design/admin-console/mockups/*.dc.html`: `<x-dc>`, `<helmet>` with the styles, one artboard per file, made-up data, real built wording), list each file in `docs/design/crm/README.md` and place it in `docs/design/crm/mockups/canvas.json` (boards 1280 px wide, laid out left to right in task order).
- **Website:** add each artboard as an `<article class="screen">` (unique `id` prefixed `crm-`) to `website/screens/crm-daily-work.html`, group "CRM: daily work"; picture `website/images/mockups/<name>.jpg` captured at 1280 px from the artboard (quality 30, 4:4:4, progressive, optimised: Pillow `quality=30, subsampling=0, progressive=True, optimize=True`) and thumbnail `website/images/mockups/thumbs/<name>.jpg` 640 px wide (Lanczos, same settings at quality 75); update the counts on the group page, its card in `website/screens.html`, the total in `screens.html`'s introduction and the table in `website/README.md`; demo data only, checked before commit.

## Review Focus

1. **A person with two stores and different permissions at each** (Salesperson at Store A, BDC read only at Store B): acting for Store B on a customer page shows no composer and says why, a Store B lead shows no status or stage controls, and nothing offered answers 403. Tests in Task 11 (composer) and Task 13 (lead page).
2. **A record changed by someone else while a dialog is open:** the Lost reason or task outcome the person typed is kept, the dialog says "Someone else changed this record after you opened it." and offers Reload; nothing is overwritten. Tests in Task 13 (status dialog) and Task 12 (complete task dialog).
3. **The key that protects names cannot be reached while a list loads:** the list still answers 200 and shows "Name unavailable" for people, customer names unaffected; the page is not an error. Server test in Task 3, web test in Task 14 (Leads list).
4. **Quiet hours and "today" across a time-zone boundary:** a viewer in Pacific time working an Eastern store is told the earliest send time in store time ("19 Dec 2026, 8:00 AM (Eastern Time)"); at 03:30 UTC on 19 Dec an Eastern store's My day still counts a task due 11:30 PM Eastern on 18 Dec and an appointment at 8:00 PM Eastern on 18 Dec as today. Tests in Task 11 (composer) and Task 6 (My day query).
5. **A push for a record at a store the person cannot see** (every user of the dealership receives `notify`): no toast, no re-read beyond the person's own scoped lists, and a malformed or unknown push is dropped. Test in Task 9.

---

### Task 1: CRM operations in the OpenAPI document (design 6.1, 6.10)

**Files:**
- Modify: `src/DealerPlatform.Api/Hosting/OpenApiSetup.cs`
- Modify: `src/DealerPlatform.Api/Endpoints/Crm/{LeadEndpoints,OpportunityEndpoints,CustomerEndpoints,ActivityEndpoints,TaskEndpoints,AppointmentEndpoints,MessageEndpoints,DashboardEndpoints}.cs` (maps only: `.Documented().WithName().WithTags("Crm").Produces…/WithIfMatch/WithETag/WithProblem`; no handler change). `RevocationEndpoints.cs` is not touched: its staff opt-out is not documented (the screens use `recordConsent` with `OptOut`, Task 10).
- Modify: `src/DealerPlatform.Crm/Reporting/CrmReadQueries.cs` (enum members to names: the queries select the enum and map `.ToString()` in memory after `ToListAsync`)
- Modify: `src/DealerPlatform.Web/openapi/v1.json`, `src/DealerPlatform.Web/src/api/schema.d.ts` (generated)
- Test: `tests/DealerPlatform.Platform.Tests/Api/OpenApiTests.cs`, `tests/DealerPlatform.Platform.Tests/Api/SpaHostingTests.cs`, `tests/DealerPlatform.Crm.Tests/Api/CustomerApiTests.cs`

**Interfaces:**
- Produces, in `OpenApiSetup`:
  - `public sealed record DocumentedOperationMetadata;` and `public static TBuilder Documented<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder`. `ShouldInclude = d => IsDocumented(d.RelativePath) || d.ActionDescriptor.EndpointMetadata.OfType<DocumentedOperationMetadata>().Any()`. `DocumentedPrefixes` is unchanged (a prefix would document every route under it, sensitive data and configuration included).
  - `public sealed record ProblemMetadata(int Status, string Description);` and `WithProblem<TBuilder>(this TBuilder builder, int status, string description)`; `TransformOperation` adds each as a `Problem` response (after the convention statuses). One `WithProblem` per status: a second for the same status, or one matching a convention status, replaces the description.
  - `TransformOperation` also renders the `JsonElement` request body of `updateCustomer` as `{ type: object, additionalProperties: {} }` (TS `{ [key: string]: unknown }`).
  - `AreaPrefix`: a non-generic type nested in a class of namespace `DealerPlatform.Api.Endpoints.Crm` named `<Stem>Endpoints` is prefixed `<Stem>` (unless its id already starts with it); closed generic types are never prefixed. So `LeadStatusRequest`, `AppointmentStatusRequest`, `CustomerConsentRequest`, `LeadConsentRequest`, `CustomerCreatedResponse`, `ActivityCreatedResponse`, `CustomerEmailView`, `CustomerPhoneView`, `CustomerConsentView`, `CustomerLeadView`, `CustomerOpportunityView`, `ActivityTimelineResponse`; `LeadListItem`, `LeadDetail`, `TaskItem`, `AppointmentItem`, `Customer360`, `CustomerListItem`, `OpportunityDetail` keep their names.
  - `Problem` schema gains `notBefore` (string, date-time: "quiet-hours: the earliest time the text may be sent, UTC") and `reason` (string: "consent refusals: the consent rule's reason code").
  - Document title "DealerDynamo console, admin and CRM API" and a description that names chat and the CRM; tag `Crm` (`WithTags("Crm")`) on every documented CRM operation.
- Produces the 32 operation ids below (method, route: id; success; `WithIfMatch`/`WithETag`; extra `WithProblem`). Every one is `.Documented().WithName(id).WithTags("Crm").Produces<T>(status)`; every 201 declares its body type (the `{id}` the handler returns: `CustomerEndpoints.CreatedResponse` is `CustomerCreatedResponse`, `ActivityEndpoints.CreatedResponse` is `ActivityCreatedResponse`). "404 out of scope" is `WithProblem(404, "... not found, or outside your stores")` on the operations without a route parameter that refuse a store or linked record outside the person's scope:

| Route | Id | Success | Concurrency | Extra problems |
|---|---|---|---|---|
| GET `/api/leads` | `listLeads` | 200 page of `LeadListItem` | | 404 out of scope |
| GET `/api/leads/{id}` | `getLead` | 200 `LeadDetail` | ETag 200 | |
| POST `/api/leads` | `createLead` | 201 `LeadManualLeadResponse` | | 404 out of scope |
| POST `/api/leads/{id}/assign` | `assignLead` | 200 `LeadAssignResponse` | If-Match required, ETag 200 | |
| POST `/api/leads/{id}/status` | `changeLeadStatus` | 204 | If-Match required, ETag 204 | 409 invalid-transition |
| GET `/api/opportunities/{id}` | `getOpportunity` | 200 `OpportunityDetail` | ETag 200 | |
| POST `/api/opportunities/{id}/stage` | `changeOpportunityStage` | 204 | If-Match required, ETag 204 | 409 invalid-transition, sold-via-deal-booking |
| GET `/api/customers` | `searchCustomers` | 200 page of `CustomerListItem` | | |
| POST `/api/customers` | `createCustomer` | 201 `CustomerCreatedResponse` | | 409 conflict, 404 out of scope |
| GET `/api/customers/{id}` | `getCustomer` | 200 `Customer360` | ETag 200 | |
| PATCH `/api/customers/{id}` | `updateCustomer` | 204 | If-Match required, ETag 204 | |
| POST `/api/customers/{id}/emails` | `addCustomerEmail` | 201 `CustomerCreatedResponse` | | 409 |
| POST `/api/customers/{id}/phones` | `addCustomerPhone` | 201 `CustomerCreatedResponse` | | 409 |
| DELETE `/api/customers/{id}/emails/{pointId}` | `removeCustomerEmail` | 204 | | 409 |
| DELETE `/api/customers/{id}/phones/{pointId}` | `removeCustomerPhone` | 204 | | 409 |
| DELETE `/api/customers/{id}/emails/{pointId}/undeliverable` | `clearEmailUndeliverable` | 204 | | 409 |
| POST `/api/customers/{id}/consents` | `recordConsent` | 201 `CustomerCreatedResponse` | | 409 opted-out |
| POST `/api/activities` | `logActivity` | 201 `ActivityCreatedResponse` | | 404 out of scope |
| GET `/api/customers/{id}/timeline` | `getCustomerTimeline` | 200 `ActivityTimelineResponse` | | |
| GET `/api/tasks` | `listTasks` | 200 page of `TaskItem` | | |
| GET `/api/tasks/{id}` | `getTask` | 200 `TaskItem` | ETag 200 | |
| POST `/api/tasks` | `createTask` | 201 `ActivityCreatedResponse` | ETag 201 | 404 out of scope |
| POST `/api/tasks/{id}/complete` | `completeTask` | 204 | If-Match required, ETag 204 | 409 invalid-transition |
| POST `/api/tasks/{id}/cancel` | `cancelTask` | 204 | If-Match required, ETag 204 | 409 invalid-transition |
| POST `/api/tasks/{id}/assign` | `assignTask` | 204 | If-Match required, ETag 204 | 409 invalid-transition (task not Open) |
| POST `/api/appointments` | `createAppointment` | 201 `AppointmentCreateResponse` | ETag 201 | 409 overlap, 404 out of scope |
| GET `/api/appointments` | `listAppointments` | 200 page of `AppointmentItem` | | 404 out of scope |
| GET `/api/appointments/{id}` | `getAppointment` | 200 `AppointmentItem` | ETag 200 | |
| PATCH `/api/appointments/{id}` | `updateAppointment` | 204 | If-Match required, ETag 204 | 409 overlap, invalid-status |
| POST `/api/appointments/{id}/status` | `changeAppointmentStatus` | 204 | If-Match required, ETag 204 | 409 invalid-transition |
| POST `/api/customers/{id}/messages` | `sendCustomerMessage` | 202 `MessageQueuedResponse` (a 202 with a body) | | 409 no-sender-address, quiet-hours (`notBefore`), consent refusals (`reason`) |
| GET `/api/crm/dashboard` | `getCrmDashboard` | 200 `CrmDashboard` | | 503 service-unavailable, 404 out of scope |

  `RequiredQueryParameters["getCrmDashboard"] = ["rooftopId", "from", "to"]`. Not documented (the screens do not use them): lead reprocess, enrolment, opportunity list and assign, sensitive data, staff opt-out (`POST /api/customers/{id}/opt-out`, which needs `lead.write`; "Asked to stop" sends `recordConsent` with `OptOut` under `customer.write`), revocation review, templates management, routing, processes, showroom, campaigns, public ingress.
- `EnumMembers` entries (camelCase member: values) for every documented string member that carries a fixed set; a response member lists the whole enum, a request member lists only the values its handler accepts: `LeadListItem`/`LeadDetail`/`CustomerLeadView` `type` (`LeadType`), `status` (`LeadStatus`); `LeadManualLeadRequest` `category` (`LeadSourceCategory`), `type`; `LeadManualLeadResponse` `outcome` (all of `LeadProcessingOutcome`); `LeadConsentRequest`/`CustomerConsentRequest`/`CustomerConsentView` `channel` (`ContactChannel`); `CustomerConsentRequest`/`CustomerConsentView` `status` (`ConsentStatus`), `CustomerConsentView` `basis` (`ConsentBasis`); `LeadStatusRequest` `status`; `OpportunityDetail`/`OpportunityStageRequest`/`CustomerOpportunityView` `stage` (`OpportunityStage`); `CustomerListItem`/`Customer360`/`CustomerCreateCustomerRequest` `type` (`CustomerType`); `Customer360` `preferredContactMethod`, `lifecycleStage`; `CustomerEmailView`/`CustomerPhoneView`/`CustomerEmailRequest`/`CustomerPhoneRequest` `label` (`ContactLabel`); `CustomerActivityView`/`TimelineItem` `kind` (`ActivityKind`), `ActivityRequest` `kind` (Call, Email, Sms, Note, Visit: no `TaskCompleted`, which the handler refuses), `CustomerActivityView`/`ActivityRequest`/`TimelineItem` `direction` (`Direction`); `TimelineItem` `type` (`Activity`, `Message`), `channel` (all of `ContactChannel`), `deliveryStatus` (`DeliveryStatus`); `TaskItem`/`TaskRequest` `type` (`TaskType`), `priority` (`TaskPriority`), `TaskItem` `status`; `AppointmentItem`/`AppointmentCreateRequest` `type` (`AppointmentType`), `AppointmentItem`/`AppointmentStatusRequest` `status` (`AppointmentStatus`); `MessageSendRequest` `channel` (`Sms`, `Email`); `CustomerVehicleView` `relationship`, `CustomerDealView` `type`, `status`, `role`, `CustomerRepairOrderView` `status`.
- Design 6.10: `CustomerVehicleView.Relationship`, `CustomerDealView.Type`/`Status`/`Role` and `CustomerRepairOrderView.Status` become `string` (the enum's name), as every other CRM answer. `PATCH /api/customers/{id}` keeps its `JsonElement` body (documented as an unconstrained object); the web types it locally (Task 10).
- `Customer360` is documented as it is, `ssnLast4`, `sensitiveRowVersion` and `ownerUserId` included (sent today to any `customer.read` holder; no change at run time). No screen shows the first two (Task 10).
- Existing tests this task changes (they fail as written once CRM routes are documented): `Every_documented_success_response_has_a_schema` (a 202 may carry a body and then gets the 200/201 checks, a 204 never; the request body of `updateCustomer` alone may be the open object above instead of a `$ref`); `Only_allow_listed_prefixes_are_documented` (its first loop, which asserts every documented path is under `DocumentedPrefixes`, and its `expected` both also accept routes carrying `DocumentedOperationMetadata`); `SpaHostingTests.Fallback_is_not_in_the_openapi_document` (every documented path is allow-listed or carries `DocumentedOperationMetadata`; its no-fallback checks stay).

- [ ] **Step 1: Write the failing tests** in `OpenApiTests`: `Crm_operations_the_screens_use_are_documented_and_nothing_else` (the set of documented `/api/leads`, `/api/opportunities`, `/api/customers`, `/api/activities`, `/api/tasks`, `/api/appointments`, `/api/crm` operation ids equals the table's 32 ids, kept as a static list that Tasks 4 and 6 extend; `/api/customers/{id}/sensitive`, `/api/customers/{id}/opt-out`, `/api/leads/raw/{rawId}/reprocess`, `/api/crm/templates` and `/api/crm/possible-revocations` are absent; every one is tagged `Crm`); `Crm_schema_ids_are_prefixed_by_their_endpoint_class` (`LeadStatusRequest` and `AppointmentStatusRequest` both exist, `CustomerCreatedResponse` and `ActivityCreatedResponse` both exist; `LeadListItem`, `TaskItem`, `Customer360`, `PagedResultOfLeadListItem` keep their names; no bare `StatusRequest` or `CreatedResponse`); `Send_message_documents_its_refusals` (`sendCustomerMessage` has a 409 problem response, its 202 is `MessageQueuedResponse`, and `Problem` has `notBefore` with format `date-time` and `reason`); `No_crm_operation_documents_the_impersonation_headers`; `Crm_writes_declare_if_match_etag_and_their_conflicts` (table-driven from the table above: If-Match required, ETag statuses, each extra problem status); `Crm_status_like_members_list_their_values` (spot checks: `LeadListItem.status`, `TaskItem.priority`, `ActivityRequest.kind` without `TaskCompleted`, `CustomerVehicleView.relationship`, `MessageSendRequest.channel` is Sms, Email, `Customer360.preferredContactMethod` includes null); `Crm_dashboard_requires_rooftop_and_dates`; `Update_customer_takes_an_open_object`. Update `Only_allow_listed_prefixes_are_documented`: its first loop and `expected` accept routes carrying `DocumentedOperationMetadata`; replace its final `DoesNotContain /api/leads` with `DoesNotContain` for `/api/leads/raw/{rawId}/reprocess` and `/api/customers/{id}/sensitive`. Update `Every_documented_success_response_has_a_schema` (202 with a body, `updateCustomer`'s open body) and `SpaHostingTests.Fallback_is_not_in_the_openapi_document` as stated above. In `CustomerApiTests`: `Customer360_sends_vehicle_deal_and_repair_order_enums_as_names` (seeded as `Customer_360_hides_other_rooftops_leads` does, made-up VIN: vehicle `relationship == "Owner"`, deal `type == "Retail"`, `status == "Quote"`, `role == "Buyer"`, repair order `status == "Open"`; each `ValueKind == String`).
- [ ] **Step 2: Run them to verify they fail.** `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~OpenApiTests|FullyQualifiedName~SpaHostingTests"` then `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~CustomerApiTests"`. Expected: FAIL (operations not documented; enums are numbers).
- [ ] **Step 3: Implement** the metadata, `AreaPrefix` rule, `Problem` members, the names, `Produces`, `WithIfMatch`, `WithETag`, `WithProblem` and `EnumMembers` above; change the three Crm records to strings.
- [ ] **Step 4: Run the tests to verify they pass**, and the existing `OpenApiTests`, `SpaHostingTests`, `OpenApiSnapshotTests` (after regenerating), `CustomerApiTests`. Expected: PASS.
- [ ] **Step 5: Regenerate** `openapi/v1.json` and `schema.d.ts`; `npm run check:api`, `npm run typecheck`, `npm run test -- config` pass (the impersonation allow-list test unchanged).
- [ ] **Step 6: Full affected suites once:** `dotnet build DealerPlatform.sln` (0 warnings), `dotnet test tests/DealerPlatform.Platform.Tests`, then `dotnet test tests/DealerPlatform.Crm.Tests`.
- [ ] **Step 7: Commit** `feat(api): document the CRM operations the screens use`.

### Task 2: `/api/me`: permissions and time zone per store (design 6.2)

**Files:**
- Modify: `src/DealerPlatform.Api/Endpoints/MeEndpoints.cs`
- Modify: `src/DealerPlatform.Web/src/test/fakeAccount.ts` (fakeMe), generated API files
- Test: `tests/DealerPlatform.Platform.Tests/Api/AuthTests.cs` (or a new `MeEndpointTests.cs` beside it)

**Interfaces:**
- Produces:
  ```csharp
  public sealed record MeRooftop(Guid RooftopId, string Name, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, string TimeZone);
  ```
  `Permissions`: the permission codes the user holds at that store, distinct, ordinal order, read uncached in the same query style as the `adminRooftops` read (assignment, grant, permission). `TimeZone`: the IANA id (`TimeZoneInfo.TryConvertWindowsIdToIanaId`) of the store's `TimeZone` setting (store row, else the dealership row, read from `ITenantSettingsCache` snapshot `Setting(SettingKeys.TimeZone, rooftopId)`), `""` when unset or unknown; `/api/me` never fails for it.
- Web: `fakeMe.rooftops[0]` gains `permissions: []` and `timeZone: "America/New_York"` (no CRM permission, so the existing chat and administration unit tests, for example the menu links in `ChatArea.test.tsx`, keep their meaning; CRM tests give Salesperson stores through `renderCrmArea`, Task 7, or `stores`); `FakeAccountOptions` gains `stores?: MeResponse["rooftops"]`.

- [ ] **Step 1: Write the failing tests:** `Me_lists_each_store_permissions_and_time_zone` (Salesperson role at A, Sales Manager at B: A's `permissions` equals the Salesperson set and lacks `lead.assign`, B's contains `lead.assign` and `report.read`; tenant zone "Eastern Standard Time" gives `"America/New_York"`; a store row "Pacific Standard Time" gives `"America/Los_Angeles"`); `Me_answers_an_empty_time_zone_when_the_setting_is_missing`.
- [ ] **Step 2: Run** `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~Me_"`. Expected: FAIL.
- [ ] **Step 3: Implement** `MeRooftop` as above in `MeEndpoints.GetAsync`.
- [ ] **Step 4: Run the tests.** Expected: PASS.
- [ ] **Step 5: Regenerate** the API files; update `fakeMe`; `npm run typecheck` and `npm run test` pass.
- [ ] **Step 6: Full suite once:** `dotnet test tests/DealerPlatform.Platform.Tests`.
- [ ] **Step 7: Commit** `feat(api): /api/me carries permissions and time zone per store`.

### Task 3: Names in list rows, never one read per row (design 6.3)

**Files:**
- Create: `src/DealerPlatform.Crm/Contacts/CustomerNames.cs`, `src/DealerPlatform.Crm/Reporting/CrmPeopleNames.cs`
- Modify: `src/DealerPlatform.Crm/CrmServiceCollectionExtensions.cs`, `src/DealerPlatform.Crm/Pipeline/ActivityService.cs` (`TimelineItem`)
- Modify: `src/DealerPlatform.Api/Endpoints/Crm/{LeadEndpoints,TaskEndpoints,AppointmentEndpoints,CustomerEndpoints,ActivityEndpoints}.cs`
- Test: `tests/DealerPlatform.Crm.Tests/Api/CrmListNamesTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  // Customer display name: Business: company, else "First Last"; Individual: "First Last" (trimmed, single space), else company; null when none.
  public static class CustomerNames { public static string? Display(CustomerType type, string? firstName, string? lastName, string? companyName); }

  public interface ICrmPeopleNames
  {
      // One PeopleDirectory.NamesOfAsync per call. KeyEncryptionUnavailableException: every id maps to PeopleDirectory.UnavailableName and one
      // Warning is logged (count and exception type only). Ids that are not people of the dealership are absent.
      Task<IReadOnlyDictionary<Guid, string>> NamesAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct);
  }
  ```
  `CrmPeopleNames : ICrmPeopleNames` registered as a singleton in `AddCrm`.
- Record additions (appended, existing members unchanged):
  - `LeadListItem` and `LeadDetail`: `string? CustomerDisplayName, string LeadSourceName, string? AssignedUserDisplayName`
  - `TaskItem`: `string? CustomerDisplayName, string? AssignedUserDisplayName` (customer from `CustomerId`; `TaskService` already fills it from the lead or opportunity)
  - `AppointmentItem`: `string? CustomerDisplayName, string? UserDisplayName`
  - `TimelineItem`: `string? UserDisplayName`
  - `CustomerEndpoints.LeadView`: `string? AssignedUserDisplayName`; `CustomerEndpoints.OpportunityView`: `string? SalespersonDisplayName`
- Row builders reused by Task 6. They take names already read, so an answer that combines rows of several kinds still reads the directory once; each makes only its customer query:
  ```csharp
  internal static IEnumerable<Guid> TaskEndpoints.PersonIds(IReadOnlyList<CrmTask> tasks);          // assignees
  internal static Task<IReadOnlyList<TaskItem>> TaskEndpoints.ItemsAsync(PlatformDbContext db, IReadOnlyDictionary<Guid, string> names,
      IReadOnlyList<CrmTask> tasks, CancellationToken ct);
  internal static IEnumerable<Guid> AppointmentEndpoints.PersonIds(IReadOnlyList<Appointment> rows);  // appointment users
  internal static Task<IReadOnlyList<AppointmentItem>> AppointmentEndpoints.ItemsAsync(PlatformDbContext db, IReadOnlyDictionary<Guid, string> names,
      IReadOnlyList<Appointment> rows, CancellationToken ct);
  ```
  The caller collects every person id of its answer, calls `ICrmPeopleNames.NamesAsync` once and passes the dictionary.
- Rule for every list and detail answer: one customer query by id set, one lead source query by id set (leads), one `ICrmPeopleNames.NamesAsync` with every person id of the answer; never a read per row.

- [ ] **Step 1: Write the failing tests** (`[Collection("platform")]`, `CrmTestData.TenantAsync`, `TestSignIn`, `CrmTestData.GrantAsync`): `Lead_rows_name_the_customer_the_source_and_the_assignee` (an Individual "Jordan Sample", a Business "Harbor Fleet LLC", a customer with no names gives `null`); `Task_and_appointment_rows_name_the_customer_and_the_person`; `Timeline_rows_name_who_logged_or_sent`; `Customer360_lead_and_opportunity_rows_name_the_salesperson`; `A_page_reads_the_people_directory_once` (a counting `ICrmPeopleNames` registered through `ApiFactory.ConfigureServices`: a page of 25 leads with 3 assignees makes exactly 1 call); `Lists_answer_Name_unavailable_when_the_key_cannot_be_reached` (the `SwitchableKek` pattern of `UpQueueKeyOutageTests` with a fresh data key: `GET /api/leads`, `/api/tasks`, `/api/appointments` and the timeline answer 200, every person name is `"Name unavailable"`, customer names unchanged); `CustomerNames_Display` theory (Business with company and names gives the company; Individual " Jordan " "Sample" gives "Jordan Sample"; nothing gives null).
- [ ] **Step 2: Run** `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~CrmListNamesTests"`. Expected: FAIL.
- [ ] **Step 3: Implement** `CustomerNames`, `CrmPeopleNames`, and the record additions in the handlers (and in `ActivityService` for the timeline).
- [ ] **Step 4: Run the tests**, plus `PipelineTests`, `ActivityTaskTests`, `AppointmentTests`, `CustomerApiTests`. Expected: PASS.
- [ ] **Step 5: Regenerate** the API files; `npm run check:api`.
- [ ] **Step 6: Full suites once:** `dotnet test tests/DealerPlatform.Crm.Tests`, then `dotnet test tests/DealerPlatform.Platform.Tests` (snapshot).
- [ ] **Step 7: Commit** `feat(crm): names in list rows from one directory read`.

### Task 4: Look-ups and filters (design 6.4, 6.5, 6.8, 6.9)

**Files:**
- Create: `src/DealerPlatform.Api/Endpoints/Crm/CrmLookupEndpoints.cs`
- Modify: `CrmEndpoints.cs`, `TaskEndpoints.cs`, `AppointmentEndpoints.cs`, `LeadEndpoints.cs`, `src/DealerPlatform.Crm/Pipeline/TaskService.cs`, `src/DealerPlatform.Api/Hosting/OpenApiSetup.cs` (`EnumMembers`, `RequiredQueryParameters`), generated API files
- Test: `tests/DealerPlatform.Crm.Tests/Api/CrmLookupTests.cs`, `tests/DealerPlatform.Platform.Tests/Api/OpenApiTests.cs` (the three new ids)

**Interfaces:**
- Consumes: `ICrmPeopleNames` (Task 3), `LeadRouter.IsEligibleAsync` predicate (active, holds `lead.write` at the store).
- Produces (records declared at namespace level, so their schema ids are their names):
  ```csharp
  public sealed record AssignablePerson(Guid UserId, string DisplayName);
  public sealed record LeadSourceOption(Guid Id, string Name, string Category);
  public sealed record SendingTemplate(Guid Id, string Name, string Channel, string? Subject, string Body);
  ```
  - GET `/api/crm/assignable-people?rooftopId=` [`listAssignablePeople`]: `lead.read` at the store (else 404; missing or malformed `rooftopId` 400). Active people eligible for a lead there (the routing predicate, read from the tables), in `PeopleDirectory.NamesOrder`. No paging (one store's people). Key unreachable: 200 with "Name unavailable".
  - GET `/api/crm/lead-sources` [`listLeadSources`]: `lead.read` at any store. Every live lead source of the dealership (sources have no store), by name, ordinal ignore case then id.
  - GET `/api/crm/sending-templates?rooftopId=&channel=` [`listSendingTemplates`]: `lead.write` at the store (else 404); `channel` `Sms` or `Email` required (400). Live templates of that channel, dealership-wide or that store's, by name, at most 200. Changing templates stays with `crm.configure`.
  - `GET /api/tasks`: new `customerId?`, `leadId?`. When either is given and `assignedTo` is absent, the answer is every task for that record the caller may see (`TaskService.Visible`); `assignedTo` given keeps today's rule (another person needs `lead.assign`). `TaskService.ListAsync(TaskActor actor, TaskListFilter filter, int page, int pageSize, CancellationToken ct)` with `public sealed record TaskListFilter(Guid? Assignee, TaskStatus? Status, DateTime? DueBefore, Guid? CustomerId, Guid? LeadId);` (`Assignee` null = anyone visible).
  - `GET /api/appointments`: new `customerId?`.
  - `GET /api/leads`: `assignedTo=unassigned` keeps leads with no assignee (error text "Must be me, unassigned or a user id.").
  - All three new operations `.Documented()`, tag `Crm`; `LeadSourceOption.category` and `SendingTemplate.channel` in `EnumMembers`; `RequiredQueryParameters["listAssignablePeople"] = ["rooftopId"]` and `RequiredQueryParameters["listSendingTemplates"] = ["rooftopId", "channel"]` (so the typed client requires them).

- [ ] **Step 1: Write the failing tests** (and add the three new ids to `OpenApiTests.Crm_operations_the_screens_use_are_documented_and_nothing_else`): `Assignable_people_are_the_store_s_active_lead_writers_by_name` (a deactivated person and a person with only `customer.read` there are absent); `Assignable_people_at_a_store_outside_scope_is_404` (another dealership's store and a store where the caller lacks `lead.read`, both 404, never 403); `Assignable_people_answer_Name_unavailable_when_the_key_is_unreachable`; `Lead_sources_are_listed_by_name_for_lead_readers` (a `customer.read`-only person gets 403 from the filter: they hold no `lead.read` anywhere); `Sending_templates_are_the_channel_s_dealership_and_store_templates` (another store's template absent; a salesperson without `crm.configure` gets 200; without `lead.write` at the store 404; `channel=Call` 400); `Tasks_filter_by_customer_and_lead` (a salesperson sees only their own tasks for the customer; a manager with `lead.assign` sees everyone's; `assignedTo=me&customerId=` narrows to own); `Appointments_filter_by_customer`; `Leads_filter_unassigned`.
- [ ] **Step 2: Run** `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~CrmLookupTests"`. Expected: FAIL.
- [ ] **Step 3: Implement** the endpoints, `TaskListFilter`, and the filters.
- [ ] **Step 4: Run the tests** and `ActivityTaskTests`, `AppointmentTests`, `PipelineTests`, then `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~OpenApiTests"`. Expected: PASS.
- [ ] **Step 5: Regenerate** the API files; `npm run check:api`.
- [ ] **Step 6: Full suites once:** Crm.Tests, then Platform.Tests.
- [ ] **Step 7: Commit** `feat(crm): assignable people, lead sources, sending templates, list filters`.

### Task 5: Waiting for a reply: one rule for the list and the push (design 6.7)

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/ReplyWaiting.cs`
- Modify: `src/DealerPlatform.Crm/Messaging/InboundMessageService.cs` (`EnqueueReceivedAsync`)
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/ReplyWaitingTests.cs`, `tests/DealerPlatform.Crm.Tests/InboundMessagingTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public sealed record WaitingReply(Guid CustomerId, ContactChannel Channel, DateTime WaitingSince, Guid? OwnerUserId, Guid? OpenLeadId);

  public static class ReplyWaiting
  {
      // Whose reply it is at the store: when the customer has an open (New or Working) lead there, the assignee of the newest one, and
      // null when it has no assignee (nobody owns it, so managers see it); only when there is no open lead there, the person who last
      // sent the customer a counted answer from that store; else null. Customer.OwnerUserId is not used.
      public static Task<Guid?> OwnerAsync(PlatformDbContext db, Guid customerId, Guid rooftopId, CancellationToken ct);
      // Every customer waiting at the store, oldest WaitingSince first. Set-based (a fixed number of queries, none per customer).
      public static Task<IReadOnlyList<WaitingReply>> AtRooftopAsync(PlatformDbContext db, Guid rooftopId, CancellationToken ct);
  }
  ```
- The rule (design 6.7, made exact): `WaitingSince` = `SentAt` of the customer's newest inbound message (`Direction.Inbound`) in a conversation at the store, either channel; `Channel` = that message's conversation channel. The customer is waiting while `WaitingSince` is later than every answer: (a) an outbound message in a conversation at that store with `Purpose == Conversational`, `CountsAsResponse`, `CreatedBy != null` and `DeliveryStatus != Failed` (the dashboard's staff-message predicate, `CrmDashboardQueries`); (b) an `Activity` for that customer, any store, with `UserId != null` and `Kind` in Call, Email, Sms, Note, Visit. `TaskCompleted` and notes written by the system (no user: send failures, opt-out notes, intake notes) are not answers. `OpenLeadId` = the newest open lead at the store, for the row's link.
- `InboundMessageService.EnqueueReceivedAsync` sets `MessageReceivedEvent.AssignedUserId = await ReplyWaiting.OwnerAsync(db, customerId, rooftopId, ct)`; nothing else about inbound handling changes.

- [ ] **Step 1: Write the failing tests** in `ReplyWaitingTests` (clock fixed, made-up customers): `A_reply_with_no_answer_is_waiting_since_the_reply`; `A_person_s_text_or_email_from_the_store_answers` (either channel answers the other); `A_logged_call_note_visit_or_hand_logged_text_answers_at_any_store`; `Automated_reminder_campaign_and_failed_messages_do_not_answer` (Purpose Automated, Marketing, Transactional with `CountsAsResponse=false`, Conversational with `DeliveryStatus=Failed`); `Completing_a_task_and_system_notes_do_not_answer`; `A_newer_reply_after_an_answer_waits_again`; `Owner_is_the_newest_open_lead_s_assignee_else_the_last_sender_else_nobody` (a Lost lead is ignored; a lead at another store is ignored; `OwnerUserId` set on the customer is ignored); `An_open_lead_with_no_assignee_means_nobody_owns_the_reply` (the newest open lead is unassigned and a person sent the last answer: owner null); `Replies_at_another_store_are_not_listed`; `Listing_uses_a_fixed_number_of_queries` (50 waiting customers, a command counter interceptor, at most 5 commands). In `InboundMessagingTests`: `Inbound_push_goes_to_the_last_sender_when_there_is_no_open_lead` and `Inbound_push_goes_to_nobody_when_nobody_wrote` and `Inbound_push_goes_to_nobody_when_the_open_lead_is_unassigned` (today's code falls through to the customer owner; the existing assignee test still passes).
- [ ] **Step 2: Run** `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~ReplyWaitingTests|FullyQualifiedName~InboundMessagingTests"`. Expected: the new tests FAIL.
- [ ] **Step 3: Implement** `ReplyWaiting` and the one-line change in `EnqueueReceivedAsync`.
- [ ] **Step 4: Run the tests.** Expected: PASS.
- [ ] **Step 5: Full suite once:** `dotnet test tests/DealerPlatform.Crm.Tests`.
- [ ] **Step 6: Commit** `feat(crm): one waiting-for-a-reply rule for lists and the inbound push`.

### Task 6: My day query (design 6.6)

**Files:**
- Create: `src/DealerPlatform.Api/Endpoints/Crm/MyDayEndpoints.cs`
- Modify: `CrmEndpoints.cs`, `src/DealerPlatform.Api/Hosting/OpenApiSetup.cs` (`EnumMembers`, `RequiredQueryParameters`), generated API files
- Test: `tests/DealerPlatform.Crm.Tests/Api/MyDayTests.cs`, `tests/DealerPlatform.Platform.Tests/Api/OpenApiTests.cs` (`getMyDay`)

**Interfaces:**
- Consumes: `ReplyWaiting.AtRooftopAsync` (Task 5), `CustomerNames`, `ICrmPeopleNames` and the row builders `TaskEndpoints.PersonIds`/`ItemsAsync` and `AppointmentEndpoints.PersonIds`/`ItemsAsync` (Task 3, taking names already read), `RooftopClock.ZoneForAsync` and `RooftopClock.DayRange`, `TimeProvider`.
- Produces GET `/api/crm/my-day?rooftopId=` [`getMyDay`], `lead.read` at the store (else 404; missing 400), `.Documented()`:
  ```csharp
  public sealed record MyDayList<T>(IReadOnlyList<T> Items, int Total);
  public sealed record MyDayLead(Guid LeadId, Guid CustomerId, string? CustomerDisplayName, string LeadSourceName, string Type, DateTime WaitingSince);
  public sealed record MyDayReply(Guid CustomerId, string? CustomerDisplayName, string Channel, DateTime WaitingSince, Guid? LeadId);
  public sealed record MyDay(string Today, MyDayList<MyDayLead> NewLeads, MyDayList<MyDayReply> Waiting, MyDayList<TaskEndpoints.TaskItem> Tasks,
      MyDayList<AppointmentEndpoints.AppointmentItem> Appointments, MyDayList<MyDayReply>? Unowned);
  ```
  `MyDayEndpoints.Cap = 10` items per list; `Total` is the full count. `Today` = the store's local date `yyyy-MM-dd`.
  - `NewLeads`: leads at the store, `Status == New`, assigned to me, `FirstResponseAt == null`; `WaitingSince = ReleasedAt ?? ReceivedAt`; oldest first.
  - `Waiting`: `AtRooftopAsync` rows whose owner is me; oldest first.
  - `Tasks`: my Open tasks visible to me (all stores), `DueAt` before the end of the store's today; soonest due first.
  - `Appointments`: mine at the store, `ScheduledStart` within the store's today, not Cancelled; by start.
  - `Unowned`: rows with no owner, only when I hold `lead.assign` at the store; otherwise `null`.
  - `MyDayReply.channel` and `MyDayLead.type` in `EnumMembers`; `RequiredQueryParameters["getMyDay"] = ["rooftopId"]`.
  - Names: the answer collects every person id of its task and appointment rows (`PersonIds` of both), calls `ICrmPeopleNames.NamesAsync` once and passes the dictionary to both `ItemsAsync`.

- [ ] **Step 1: Write the failing tests** (and add `getMyDay` to `OpenApiTests.Crm_operations_the_screens_use_are_documented_and_nothing_else`): `My_day_lists_my_unanswered_new_leads_oldest_first` (a lead with a first response, a Working lead and someone else's lead are absent; `Total` counts past the cap of 10 with 12 leads); `My_day_lists_customers_waiting_for_me_and_not_for_others`; `Replies_nobody_owns_are_for_lead_assign_holders_only` (salesperson: `unowned == null`; manager at the store: the row); `My_day_tasks_are_mine_due_today_or_overdue_at_every_store`; `My_day_appointments_are_mine_today_at_the_store_without_cancelled`; `Today_is_the_store_s_day_across_midnight_UTC` (clock 2026-12-19T03:30Z, Eastern store: `today == "2026-12-18"`, a task due 2026-12-19T04:30Z and an appointment at 2026-12-19T01:00Z are included, an appointment at 2026-12-19T05:30Z is not); `My_day_for_a_store_outside_scope_is_404`; `My_day_reads_names_once` (counting `ICrmPeopleNames`: one call for an answer with both tasks and appointments).
- [ ] **Step 2: Run** `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~MyDayTests"`. Expected: FAIL.
- [ ] **Step 3: Implement** `MyDayEndpoints`.
- [ ] **Step 4: Run the tests**, then `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~OpenApiTests"`. Expected: PASS.
- [ ] **Step 5: Regenerate** the API files; `npm run check:api`.
- [ ] **Step 6: Full suites once:** Crm.Tests, then Platform.Tests.
- [ ] **Step 7: Commit** `feat(crm): My day query`.

### Task 6A: A hand-entered lead that routing assigns to nobody goes to the person who entered it (design 6.11)

Added 19 Dec 2026 after the owner's decision. It replaces "Decisions made while planning" item 24: the end-to-end test (Task 17) may have
the salesperson enter their own lead and find it on My day.

**Files:**
- Modify: `src/DealerPlatform.Crm/Pipeline/LeadService.cs` (`CreateManualAsync`), `src/DealerPlatform.Crm/Intake/LeadProcessor.cs` (the routing step) and whatever carries the entering person between them (for example `IntakeOptions`); `src/DealerPlatform.Api/Endpoints/Crm/LeadEndpoints.cs` only if the entering user's id is not already passed down.
- Test: `tests/DealerPlatform.Crm.Tests` beside the existing manual-lead tests (find them by `CreateManualAsync`).

**Interfaces:**
- Consumes: the manual-entry path as it is (`LeadService.CreateManualAsync`, `LeadProcessor.ProcessAsync`, `router.RouteAsync` giving `AssignedUserId` and `BdcUserId`), and the existing eligibility rule used by `POST /api/leads/{id}/assign` ("active and holds lead.write at the lead's rooftop").
- Produces: no new route, record or operation id. Behaviour only: for a lead entered by hand by a signed-in person, when routing returns no `AssignedUserId`, the lead's `AssignedUserId` and its new opportunity's `SalespersonId` are that person, if they pass the eligibility rule; the `crm.lead.assigned` event is emitted as for any assignment made at creation (follow what a routed lead does today: no second event, no missing event). `BdcUserId` is never set by this rule. A linked Duplicate lead is not affected.

- [ ] **Step 1: Write the failing tests:** `A_hand_entered_lead_nobody_is_routed_to_goes_to_the_person_who_entered_it` (lead and opportunity carry the person; the same events as a routed lead); `A_hand_entered_lead_that_routing_assigns_keeps_the_routed_person`; `A_hand_entered_lead_stays_unassigned_when_the_person_cannot_hold_leads_at_that_store` (no `lead.write` there, or inactive); `A_lead_from_another_source_that_routing_assigns_to_nobody_stays_unassigned` (ADF or web form intake); `A_hand_entered_duplicate_is_not_assigned_by_this_rule`.
- [ ] **Step 2: Run** the new tests. Expected: FAIL.
- [ ] **Step 3: Implement** the rule in the routing step, reading eligibility from the same code the assign operation uses.
- [ ] **Step 4: Run the tests.** Expected: PASS. Kill check: remove the rule, the first test fails.
- [ ] **Step 5: Full suite once:** Crm.Tests.
- [ ] **Step 6: Commit** `feat(crm): a hand-entered lead nobody is routed to goes to the person who entered it`.

### Task 7: Web: CRM area shell, landing, store selector, My day (design 5.1, screen 1)

**Files:**
- Create: `src/features/crm/area/{CrmShell.tsx,CrmShell.module.css,CrmShell.test.tsx,CrmAreaProvider.tsx,crmAreaContext.ts,useCrmArea.ts,StoreSelector.tsx,CrmHome.tsx,CrmEntry.tsx}`, `src/app/crmAccess.ts`, `src/app/crmAccess.test.ts` (in `src/app` because `authContext.ts` and the chat menu need it)
- Create: `src/features/crm/{crmWords.ts,crmTypes.ts,crmKeys.ts,crmTime.ts,crmTime.test.ts,crmProblems.ts,crmProblems.test.ts}`
- Create: `src/features/crm/myday/{MyDayPage.tsx,MyDayPage.module.css,MyDayPage.test.tsx,useMyDay.ts}`
- Create: `src/test/crmArea.tsx`, `src/test/fixtures/crm.ts`, `src/test/fixtures/crm.test.ts`
- Modify: `src/app/{paths.ts,routes.tsx,returnPath.ts,authContext.ts,RequireStaff.tsx}`, `src/features/admin/area/AdminShell.tsx` (`crmEntry` slot), `src/features/chat/dealer/ChatShell.tsx` (CRM link), `src/test/fakeAccount.ts`, `eslint.config.js`, `config/featureImports.test.ts`
- Modify (landing and menu changes; a Salesperson now lands on `/crm` "My day", not `/chat` "Colleagues", and chat menus of CRM users gain "CRM"): `e2e/people.spec.ts` (246 landing; 251-256 comment, URL `/chat`, menu `["Colleagues"]`), `e2e/people-encryption.spec.ts` (154 landing; 158 URL `/chat`), `e2e/account-recovery.spec.ts` (266 landing; 272 URL `/chat`, 274 menu `["Colleagues"]`, 295-296 heading "Colleagues" and menu `["Colleagues", "Administration"]` after the reload), `e2e/chat.spec.ts` (142: the administrator's chat menu gains "CRM"). Line numbers as at 3bf7f04.
- Create: `docs/design/crm/README.md`, `docs/design/crm/mockups/{canvas.json,MyDay.dc.html,MyDayEmpty.dc.html,MyDayManager.dc.html}`, `website/screens/crm-daily-work.html`
- Modify: `website/screens.html`, `website/screens/chat.html` (next link), `website/sitemap.xml`, `website/README.md`

**Interfaces:**
- Consumes: `getMe` (Task 2), `getMyDay` (Task 6).
- Produces:
  - `paths.crm`: `{ home: "/crm", leads: "/crm/leads", newLead: "/crm/leads/new", lead: (id) => "/crm/leads/{id}", customers: "/crm/customers", newCustomer: "/crm/customers/new", customer: (id) => "/crm/customers/{id}", tasks: "/crm/tasks", appointments: "/crm/appointments", dashboard: "/crm/dashboard" }` (ids `encodeURIComponent`ed); `routePatterns.crm = "/crm"` and relative children. `isRecordId(value): value is string` (UUID check, as `isUserId`).
  - `returnPath.ts`: `SignedInAccount.crm?: CrmAccess | undefined`; `homeFor(account)`: staff `/dealers`; administrator `/admin`; `crm === "full"` `/crm`; else `/chat`. `RequireRole` sends a wrong area to `homeFor(account)`; the lost-administrator redirect still goes to `paths.chat.home` with `adminAccessLostState`.
  - `src/app/crmAccess.ts`: `export type CrmAccess = "none" | "customers" | "full"` (`full` = `lead.read` at some store; `customers` = `customer.read` only); `crmAccessOf(me: MeResponse): CrmAccess`; `can(me: MeResponse, code: string, rooftopId: string): boolean`; `storesWith(me: MeResponse, code: string): MeRooftop[]`; `defaultStore(me): MeRooftop | undefined` (first by name with `lead.read`, else with `customer.read`).
  - `RequireCrmUser` (in `RequireStaff.tsx`): admits a dealership user whose `crm !== "none"`; others to `homeFor`.
  - `useCrmArea(): { me: MeResponse; store: MeRooftop; stores: MeRooftop[]; setStore(id: string): void; can(code: string, rooftopId?: string): boolean; canAnywhere(code: string): boolean; now: () => Date; storeZone: string; viewerZone: string }` (`rooftopId` defaults to the selected store). The selection is kept in `sessionStorage` under `dd.crm.store.<userId>` (a store id only), checked against `/api/me`, removed on sign-out through `beforeSignOut`.
  - `CrmAreaProvider` props: `{ now?: () => Date; viewerZone?: string; children }` (defaults `systemNow`, `Intl.DateTimeFormat().resolvedOptions().timeZone`).
  - `crmTime.ts`: `storeToday(now: Date, zone: string): string` (`yyyy-MM-dd`); `storeDayRange(day: string, zone: string): { from: string; to: string }` (UTC instants, `[from, to)`); `formatStoreDateTime(instant: string, zone: string): string` ("18 Dec 2026, 8:00 AM"); `formatStoreTime(instant, zone)` ("8:00 AM"); `zoneName(zone: string): string` ("Eastern Time", `Intl` `longGeneric`); `waitedFor(since: string, now: Date): string` ("Waiting 5 minutes", "Waiting 2 hours", "Waiting 3 days"). Zone `""` means the viewer's zone.
  - `crmProblems.ts`: `crmErrorMessage(error: unknown): string`: 403 "You no longer have access to this."; 404 "This record is not available. It may belong to a store you cannot see."; 412 the `problem.ts` wording "Someone else changed this record after you opened it."; 503 `service-unavailable` "DealerDynamo is busy. Try again in a minute."; otherwise `ApiError.message`.
  - `crmKeys`: `all: ["crm"]`, `myDay(storeId)`, `leads(storeId, filters)`, `lead(id)`, `customers(search, page)`, `customer(id)`, `timeline(customerId)`, `tasks(filters)`, `appointments(filters)`, `people(storeId)`, `sources()`, `templates(storeId, channel)`, `opportunity(id)`, `dashboard(storeId, from, to)`.
  - `crmTypes.ts`: aliases of `components["schemas"]` (`MeRooftop`, `MyDay`, `MyDayLead`, `MyDayReply`, `LeadListItem`, `LeadDetail`, `Customer360`, `CustomerListItem`, `TimelineItem`, `TaskItem`, `AppointmentItem`, `AssignablePerson`, `LeadSourceOption`, `SendingTemplate`, `OpportunityDetail`, `CrmDashboard`) and page types read from `paths[...]["get"]["responses"]["200"]`.
  - `AdminShellProps.crmEntry?: ReactNode` (rendered in its own `<li>` before `chatEntry`); `CrmShell` props `{ chatEntry?: ReactNode }`; the route table fills `crmEntry` with `<CrmEntry />` (a `MenuLink` "CRM" to `paths.crm.home`, rendered only when `crmAccessOf(user) !== "none"`) and `chatEntry` with `<AdminChatEntry />`. `ChatShell` shows the same "CRM" link using `crmAccessOf` from `src/app`.
  - Test support: `renderCrmArea(route: string, options?: CrmAreaOptions): CrmAreaResult` with `CrmAreaOptions { stores?: MeRooftop[]; crm?: FakeCrmOptions; now?: () => Date; viewerZone?: string; admin?: boolean }` (`stores` defaults to one Salesperson store, "Example Motors", `America/New_York`, permissions `customer.read`, `customer.write`, `lead.read`, `lead.write`, `appointment.write`; `fakeMe` itself holds no permission, Task 2), `crmNow = () => new Date("2026-12-18T15:00:00Z")` (10:00 AM Eastern); `fakeCrmServer(options: FakeCrmOptions): FakeCrmServer` (`handlers`, `requests`, mutable `state`), typed from `components["schemas"]`, extended by later tasks; this task: `getMyDay`.
- Menu (labels exact): "My day", "Leads", "Customers", "Tasks", "Appointments", "Dashboard", then "Chat" (slot), "Administration" (administrators). My day, Leads, Appointments need `lead.read` at the selected store; Tasks `lead.read` at any store; Customers `customer.read` at any store; Dashboard `lead.read` and `report.read` at the selected store (an Office person holds `report.read` without `lead.read` and gets Customers only). Product line "{dealership} CRM". The store selector (native `Select` labelled "Store") shows only with more than one CRM store. Under the page header, when the store's zone differs from the viewer's: "Times are in Eastern Time, the store's time zone."
- `/crm` index: My day when the person holds `lead.read` at the selected store, else a redirect to Customers. Unknown `/crm/...` addresses: the area's not-found page.
- My day words (exact): h1 "My day"; sections "New leads waiting for you", "Customers waiting for your reply", "Your tasks due today or overdue", "Your appointments today", "Replies nobody owns"; counts "3 of 12" with "See all" (new leads: `/crm/leads?status=New&assigned=me`, the query names Task 14's `leadListParams` reads; tasks: `paths.crm.tasks`); empty lines "No new leads waiting.", "Nobody is waiting for a reply from you.", "No tasks due today.", "No appointments today.", "Every reply has an owner.". A customer with no name reads "Customer with no name". Rows link to `paths.crm.lead` (lead rows and replies with a `leadId`) or `paths.crm.customer`.

- [ ] **Step 1: Write the failing tests:** `crmAccess.test.ts` (full, customers, none; `can` per store); `crmTime.test.ts` (`storeToday(new Date("2026-12-19T03:30:00Z"), "America/New_York") === "2026-12-18"`; `formatStoreDateTime("2026-12-18T13:00:00Z", "America/New_York") === "18 Dec 2026, 8:00 AM"`; `storeDayRange("2026-12-18", "America/New_York")` is `2026-12-18T05:00:00.000Z` to `2026-12-19T05:00:00.000Z`; `waitedFor`); `crmProblems.test.ts`; `returnPath.test.ts` (`homeFor` for each case; a remembered `/crm/...` path is offered to a CRM user); `CrmShell.test.tsx` (menu per permission level: Salesperson sees no Dashboard, a customers-only person sees Customers and Chat only, an Office person with `report.read` and `customer.read` but no `lead.read` sees Customers and Chat only, a manager sees Dashboard; the selector appears with two stores and changes the store; a single store shows no selector; the zone line shows for a Pacific viewer and not for an Eastern one; administrator sees Administration; axe on each); `MyDayPage.test.tsx` (loading, empty, error with "Try again", full with counts "3 of 12", Replies nobody owns only for a manager, a nameless customer, rows link by id only, "See all" for new leads goes to `/crm/leads?status=New&assigned=me`; axe on each); routing tests (`/` sends a Salesperson to `/crm`, an office person to `/chat` whose menu has "CRM", an administrator to `/admin`; staff to `/dealers`; a customers-only person opening `/crm` is redirected to the address `/crm/customers`: assert the address only, since the Customers page is built in Task 10, which adds the heading assertion); `featureImports.test.ts` adds `The_crm_area_imports_only_itself_shared_app_api_and_ui` and `Admin_and_chat_import_nothing_from_crm`.
- [ ] **Step 2: Run** `npx vitest run src/features/crm src/app config/featureImports.test.ts`. Expected: FAIL.
- [ ] **Step 3: Implement** the shell, provider, guard, paths, landing, selector, My day, fixtures; add `src/features/crm/**/*.{ts,tsx}` to the real-clock block of `eslint.config.js`; change the three e2e landings to `getByRole("heading", { level: 1, name: "My day" })` and the other e2e lines listed under Files to what the person now sees: URL `/crm`, heading "My day", the CRM menu (`["My day", "Leads", "Customers", "Tasks", "Appointments", "Chat"]` for a Salesperson; after the role change in account-recovery.spec.ts, the menu the shell shows an administrator, which includes "Administration"), and "CRM" in the administrator's chat menu, in the order `ChatShell` renders it; comments that say a Salesperson lands on chat are updated.
- [ ] **Step 4: Run the tests**, then `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** create `docs/design/crm/README.md` (as the admin-console README: design link, a table of files and screens, "made up" and "reference, not code" lines) and `canvas.json`; artboards `MyDay.dc.html` (salesperson, one store), `MyDayEmpty.dc.html`, `MyDayManager.dc.html` (two stores with the selector, Replies nobody owns, the zone line).
- [ ] **Step 6: Website:** create the group page `website/screens/crm-daily-work.html` (copy `screens/staff-limits-settings.html`; title "CRM: daily work", introduction "The screens a salesperson, BDC agent or sales manager works in all day: My day, leads, customers with their conversation and history, tasks, appointments and the store dashboard."), card in `screens.html`, previous link to `chat.html` and Chat's next link here, `sitemap.xml` entry, `README.md` table row; three screens `crm-my-day`, `crm-my-day-empty`, `crm-my-day-manager`.
- [ ] **Step 7: Commit** `feat(web): CRM area shell, landing, store selector and My day`.

### Task 8: Web: `src/ui` Pager, Tabs, DateInput, TimeInput, PersonPicker

**Files:**
- Create: `src/ui/Pager/{Pager.tsx,Pager.module.css,Pager.test.tsx}`, `src/ui/Tabs/{Tabs.tsx,Tabs.module.css,Tabs.test.tsx}`, `src/ui/DateInput/{DateInput.tsx,DateInput.test.tsx}`, `src/ui/TimeInput/{TimeInput.tsx,TimeInput.test.tsx}`, `src/ui/PersonPicker/{PersonPicker.tsx,PersonPicker.test.tsx}`
- Modify: `src/ui/index.ts`, `src/ui/index.test.ts`

**Interfaces:**
- Produces (exported from `src/ui/index.ts`):
  - `Pager({ page, pageSize, total, onPage, label }: { page: number; pageSize: number; total: number; onPage: (page: number) => void; label: string })`: a `<nav aria-label={label}>` with "Showing 26 to 50 of 112" (polite status) and "Previous" / "Next" buttons, disabled at the ends; renders nothing when `total <= pageSize`.
  - `Tabs({ label, tabs, value, onValueChange }: { label: string; tabs: { id: string; title: string; content: ReactNode }[]; value?: string; onValueChange?: (id: string) => void })` on Radix Tabs (manual activation, arrow keys).
  - `DateInput` (native `type="date"`, value `yyyy-MM-dd`, spreads `register()`, wiring from `Field`) with an optional `echo?: string` shown beside it ("Friday, 18 Dec 2026"), since the browser renders the native value in its own format; `TimeInput` (native `type="time"`, value `HH:mm`, `step` 300).
  - `PersonPicker({ people, youId, noneLabel, ...selectProps }: { people: { id: string; name: string }[]; youId?: string; noneLabel?: string } & SelectProps)`: a native select (one store's people), "(you)" after the signed-in person's name, an optional first "nobody" option.
  - Decided: these five; a combobox is not needed (search stays the server's exact search, and people lists are one store's).

- [ ] **Step 1: Write the failing tests:** each component renders, is keyboard operable (Tabs: Arrow Right moves and activates on Enter; Pager: Next calls `onPage(page + 1)`, both disabled at the ends, hidden for one page), wires label and error through `Field` (DateInput, TimeInput, PersonPicker), "(you)" marking, and passes axe; `index.test.ts` lists the five new names.
- [ ] **Step 2: Run** `npx vitest run src/ui`. Expected: FAIL.
- [ ] **Step 3: Implement** with CSS Modules and tokens only (no colour literals, `uiPolicy.test.ts`).
- [ ] **Step 4: Run** `npx vitest run src/ui config/uiPolicy.test.ts config/moduleNames.test.ts`, then `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Commit** `feat(ui): pager, tabs, date and time inputs, person picker`.

### Task 9: Web: live updates (design 5.4)

**Files:**
- Modify: `src/api/realtime.ts`, `src/api/realtime.test.ts`, `src/app/useRealtime.ts`, `src/test/fakeRealtime.ts`, `src/ui/Toast/{Toast.tsx,toastContext.ts,Toast.test.tsx}`
- Modify: `src/main.tsx`, `src/app/App.tsx`, `src/app/App.test.tsx` (`ToastProvider` moves inside the router)
- Create: `src/features/crm/area/{useCrmLive.ts,useCrmLive.test.tsx}`
- Modify: `src/features/crm/area/CrmShell.tsx` (mounts `useCrmLive`), `src/features/crm/crmWords.ts`

**Interfaces:**
- Consumes: `crmKeys` (Task 7), `useCrmArea().me` stores.
- Produces in `src/api/realtime.ts`:
  ```ts
  export const crmNudgeTypes = ["crm.lead.created", "crm.lead.assigned", "crm.lead.unassigned", "crm.lead.sla_breached",
    "crm.opportunity.status_changed", "crm.message.received", "crm.appointment.scheduled", "crm.appointment.changed"] as const;
  export type CrmNudgeType = (typeof crmNudgeTypes)[number];
  export interface CrmNudge { type: CrmNudgeType; personal: boolean; rooftopId: string; leadId?: string; customerId?: string;
    opportunityId?: string; appointmentId?: string; messageId?: string }
  // Realtime gains:
  onCrm(handler: (nudge: CrmNudge) => void): () => void;
  ```
  `notify(type, payload)` and `assigned(type, payload)` from the dealer hub are dispatched (`personal` = came through `assigned`); a known type with a GUID `rooftopId` passes, every other id is copied only when it is a GUID, nothing else is copied; anything else is dropped silently (no log, no throw).
  - `useCrmNudge(handler: (nudge: CrmNudge) => void): void` in `src/app/useRealtime.ts`.
  - `FakeRealtime.emitCrm(method: "notify" | "assigned", type: string, payload: unknown): void`.
  - `ToastOptions.link?: { label: string; to: string }`: a router `Link` inside the toast after the message. Today `main.tsx` wraps `App` (which holds `BrowserRouter`) in `ToastProvider`, so a `Link` in a toast has no router in production (`src/test/render.tsx` hides this by nesting the other way). `ToastProvider` moves inside `BrowserRouter` in `App.tsx`; `main.tsx` renders `<App />` alone; the comment on `App` is updated.
  - `useCrmLive()`: a nudge whose `rooftopId` is not one of the person's stores with any CRM permission is ignored. Otherwise: lead events invalidate `myDay`, `leads` and `lead(leadId)`; `crm.message.received` invalidates `myDay` and `timeline(customerId)`; appointment events invalidate `appointments` and `myDay`; `crm.opportunity.status_changed` invalidates `customer(customerId)` and `lead` queries. Toasts only for `personal` nudges: `crm.lead.assigned` "New lead assigned to you" with link "Open the lead" to `paths.crm.lead(leadId)`; `crm.message.received` "A customer replied" with link "Open the customer" to `paths.crm.customer(customerId)`. No customer name in a toast. On a reconnect (state back to `connected`) every `crmKeys.all` query is invalidated.

- [ ] **Step 1: Write the failing tests:** `realtime.test.ts`: `dispatches notify and assigned CRM nudges with ids only` (extra fields such as `customerName` are not copied), `drops unknown types, missing or malformed rooftopId and non-GUID ids`, chat nudges unchanged; `Toast.test.tsx`: the link renders, is reachable by keyboard and is outside the live region text; `App.test.tsx`: `a toast with a link renders and navigates when rendered through App` (through `App` itself, not `src/test/render.tsx`); `useCrmLive.test.tsx`: `a personal lead assignment shows the toast with a link to the lead and re-reads My day`, `a reply to my customer shows "A customer replied"`, `a push for a store I cannot see shows nothing and re-reads nothing`, `a tenant-wide notify re-reads the lists without a toast`, `reconnecting re-reads every CRM list`; the My day page re-reads on a nudge (extend `MyDayPage.test.tsx`).
- [ ] **Step 2: Run** `npx vitest run src/api/realtime.test.ts src/ui/Toast src/app/App.test.tsx src/features/crm`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the tests, `config/realtimeImports.test.ts`, then `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `MyDayToast.dc.html` (My day with the "New lead assigned to you" toast).
- [ ] **Step 6: Website:** screen `crm-my-day-toast`; counts.
- [ ] **Step 7: Commit** `feat(web): CRM pushes refresh lists and raise toasts`.

### Task 10: Web: Customers list, New customer, customer page header and Details (screens 5, 6, 7)

**Files:**
- Create: `src/features/crm/customers/{CustomersPage.tsx,CustomersPage.test.tsx,NewCustomerPage.tsx,NewCustomerPage.test.tsx,CustomerPage.tsx,CustomerPage.test.tsx,CustomerHeader.tsx,CustomerDetails.tsx,CustomerDetails.test.tsx,ContactPointDialogs.tsx,ConsentDialog.tsx,ProfileDialog.tsx,customerWords.ts,customerWords.test.ts,customerQueries.ts,customerWrites.ts,customerProfilePatch.ts}` with `.module.css` where styled
- Create: `src/features/shared/phone.ts` (move `formatPhone` from `src/features/onboarding/texting/forms.ts`, which re-imports it)
- Modify: `src/app/routes.tsx`, `src/test/fixtures/crm.ts`
- Mockups and website files as listed in Steps 5 and 6

**Interfaces:**
- Consumes: `searchCustomers`, `createCustomer`, `getCustomer`, `updateCustomer`, `addCustomerEmail`, `addCustomerPhone`, `removeCustomerEmail`, `removeCustomerPhone`, `clearEmailUndeliverable`, `recordConsent` (also with `status: "OptOut"` for "Asked to stop"); `Pager`, `Tabs` (Task 8); `useCrmArea`, `crmErrorMessage`. Not `recordOptOut`: that route needs `lead.write` and is not documented (Task 1).
- Produces:
  - `customerDisplayName(c: { type: string; firstName?: string | null; lastName?: string | null; companyName?: string | null }): string` (the server rule of Task 3, `CustomerNames.Display`, with "Customer with no name" for none), in `customerWords.ts`. The rule lives in both places on purpose (the customer list and `Customer360` carry raw names); `customerWords.test.ts` uses the same cases as Task 3's `CustomerNames_Display` theory.
  - `type CustomerProfilePatch = Partial<{ type: "Individual" | "Business"; firstName: string | null; lastName: string | null; companyName: string | null; preferredLanguage: string | null; preferredContactMethod: "Call" | "Sms" | "Email" | null; lifecycleStage: "Prospect" | "Customer" | "Lost"; possibleDuplicate: boolean; primaryRooftopId: string | null }>` in `customerProfilePatch.ts` (the server's allowed keys; the document leaves the body open).
  - `useCustomer(id: string)` (query + its ETag), `useCustomerSearch(q: string, page: number)`.
  - `CustomerPage` renders `CustomerHeader` and `Tabs` with ids `history`, `work` ("Tasks and appointments") and `details`. In this task the page has the Details tab only; Task 11 adds History (first, the default) and Task 12 adds Tasks and appointments.
- Customers list (dealership-wide: the store selector does not apply): search field labelled "Find a customer" with the help text (exact) "Search by a full email address, a full phone number, or the first letters of a last name or company name (at least 2)."; the search text is component state only, never in the address (page number may be); columns "Name", "Email", "Phone", and a "Possible duplicate" pill; `Pager` at 25. "New customer" only with `customer.write` somewhere.
- New customer: type (Individual or Business), first and last name or company, emails and phones with labels (Home, Work, Mobile, Other) and one primary each, primary store (stores with `customer.write`); 400 field errors on the fields; 409 "A customer with this email address or phone number already exists." with the server's link if present, else the search hint.
- Customer page header: name, stage ("Prospect", "Customer", "Lost"), preferred contact ("Prefers texts", "Prefers email", "Prefers calls"), "Possible duplicate" pill with "Not a duplicate" (PATCH `possibleDuplicate: false`, `customer.write`). Details: contact points with their consent per channel ("Agreed to texts on 12 Dec 2026", "Asked not to get texts on 12 Dec 2026", "No answer about texts yet"; email the same, plus "Email bounced on 10 Dec 2026" with "Clear the bounce"); add and remove email and phone; "Record consent" (OptIn, verbal) and "Asked to stop" (`recordConsent` with `status: "OptOut"`, which runs the same staff opt-out on the server under `customer.write`); 409 `opted-out`: "Only the customer can start messages again: by texting START, or by agreeing in writing."; profile editing dialog (If-Match; 412 keeps input and offers Reload); vehicles, deals and repair orders read only; leads and opportunities at the person's stores with their salesperson names. Every write control follows `customer.write` ("Asked to stop" included); the record ids only in the address; document title "Customer".
- `Customer360` carries `ssnLast4` and `sensitiveRowVersion` (documented as the server sends them, Task 1): neither is rendered, logged or kept by these screens (no copy outside the query cache's answer).

- [ ] **Step 1: Write the failing tests** (fake server, `renderCrmArea`, axe on each state): list loading, empty ("No customers match. Check the spelling, or search by a full email address or phone number."), error, results with a duplicate pill, paging, `the search text never appears in the address` (probe `location()` after typing "Sample"); new customer success navigates to `paths.crm.customer(id)`, field errors, 409; customer page loading, 404 ("This record is not available. It may belong to a store you cannot see."), header, Details with each consent state, clear bounce, add and remove a phone, record consent, asked to stop (sends `recordConsent` with `OptOut`; a `customer.write` person without `lead.write` sees and uses it), `opted-out` refusal, profile 412 keeps typed text and Reload re-reads, a `customer.read`-only person sees no write control; `the page never shows the last four of the SSN` (fixture `ssnLast4: "1234"`: the text is nowhere on the page); a 100-character name wraps (the header has `overflow-wrap: anywhere`); `customerWords.test.ts` (Task 3's cases: Business with company and names gives the company; Individual " Jordan " "Sample" gives "Jordan Sample"; nothing gives "Customer with no name"); routing: a customers-only person opening `/crm` lands on the Customers page (its h1), completing Task 7's address-only test.
- [ ] **Step 2: Run** `npx vitest run src/features/crm/customers`. Expected: FAIL.
- [ ] **Step 3: Implement**; extend `fakeCrmServer` for these operations.
- [ ] **Step 4: Run** the tests, `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `Customers.dc.html`, `CustomersNoMatch.dc.html`, `NewCustomer.dc.html` (with a field error), `CustomerDetails.dc.html` (consent states, bounce), `CustomerConsentDialog.dc.html`.
- [ ] **Step 6: Website:** screens `crm-customers`, `crm-customers-no-match`, `crm-new-customer`, `crm-customer-details`, `crm-customer-consent`; counts.
- [ ] **Step 7: Commit** `feat(web): customers list, new customer, customer details`.

### Task 11: Web: customer workspace, history and writing to the customer (design 5.3)

**Files:**
- Create: `src/features/crm/workspace/{Workspace.tsx,workspaceContext.ts,History.tsx,History.module.css,History.test.tsx,historyItems.ts,historyItems.test.ts,Composer.tsx,Composer.module.css,Composer.test.tsx,sendRefusals.ts,sendRefusals.test.ts,workspaceWords.ts,workspaceQueries.ts}`
- Modify: `src/features/crm/customers/CustomerPage.tsx` (History tab), `src/test/fixtures/crm.ts`

**Interfaces:**
- Consumes: `getCustomerTimeline`, `sendCustomerMessage`, `listSendingTemplates` (Task 4), `useCustomer` (Task 10), `useCrmArea`.
- Produces:
  - `Workspace({ customer, actingStoreId, leadId }: { customer: Customer360; actingStoreId: string; leadId?: string })`: the workspace both record pages render. `actingLeadId` = `leadId` on a lead page, else the newest open (New or Working) lead of the customer at `actingStoreId` from `customer.leads`, else none. Exposed to children by `useWorkspace(): { customer: Customer360; actingStoreId: string; actingLeadId?: string; pageLeadId?: string; canWrite: boolean; canLogForCustomer: boolean }` (`pageLeadId` = the `leadId` prop, so set on a lead page only; `canWrite` = `lead.write` at the acting store; `canLogForCustomer` = `customer.write` anywhere). Messages and logged activities link `actingLeadId`; tasks link `pageLeadId` (Task 12), so a task added on a customer page links to the customer, never to the newest open lead.
  - `historyItems(items: TimelineItem[]): HistoryEntry[]`: newest first; a `message_failed` note whose body names a message id is folded into that message as its failure reason and not listed alone.
  - `refusalFor(error: ApiError, ctx: { channel: "Sms" | "Email"; storeName: string; zone: string; now: Date; pointConsent?: "OptIn" | "OptOut" | "None" }): { title: string; next: string; action?: "recordConsent" | "details" }`.
- History: "Show earlier" reads the next page with `nextBefore`; a message shows "Text" or "Email", "To the customer" or "From the customer", and its state "Queued" (Queued, Sending), "Sent", "Delivered", "Not sent" (Failed, with the reason in words, else "It could not be sent."); who logged or sent (`userDisplayName`; none: nothing shown); bodies keep line breaks and wrap (`white-space: pre-wrap; overflow-wrap: anywhere`).
- Composer: channel "Text" or "Email"; "To" select of the customer's own numbers or addresses ("Mobile (555) 010-0001"); the chosen point's consent line before sending; template select ("Write my own" first) from `listSendingTemplates` for the acting store and channel; subject for email (200); body with `CharacterCount` (1600 for texts, 100000 for email). Send links `leadId` = the acting lead. Success: toast "Message queued to send." and the history re-reads. A point that is opted out, or an email address that bounced, disables Send with the reason shown; nothing offers a way round a consent rule. No `lead.write` at the acting store: no composer, the line "You cannot write to customers for {store}. Ask a manager if you need to.". No phone: "This customer has no phone number. Add one under Details." (no email the same with "email address").
- Refusals (exact copy; `title` then `next`):
  - `sms-no-optin`, point has no consent: "This customer has not agreed to get texts at this number." / "If they agreed when you spoke, record their consent, then send again." (`action: "recordConsent"` with `customer.write`)
  - `sms-no-optin`, point opted out: "This customer asked not to get texts at this number." / "Only the customer can start texts again, by texting START to the store."
  - `email-opted-out`: "This customer asked not to get email at this address." / "Only the customer can start email again."
  - `email-undeliverable`: "Email to this address bounced, so it was not sent." / "Check the address with the customer, then fix it or clear the bounce under Details." (`action: "details"`)
  - `quiet-hours`: "Texts cannot be sent to this customer right now." / "You can send it from {formatStoreDateTime(notBefore, zone)} ({zoneName(zone)}). Nothing was queued, so send it again then."
  - `quiet-hours-no-common-window`: "There is no time today when the store may text this customer." / "Try again tomorrow, or send an email."
  - `no-sender-address`: "{store} cannot send texts yet." or "{store} cannot send email yet." / "Only DealerDynamo support can set this up: email support@dealerdynamo.com."
  - any other consent slug: "This message cannot be sent because of the customer's consent settings." / "Check the customer's consent under Details."
  - 403, 404, 503: `crmErrorMessage`.

- [ ] **Step 1: Write the failing tests** (axe on each state): `historyItems.test.ts` (failure note folded, newest first); History loading, empty ("Nothing has happened with this customer yet."), error, mixed list, Show earlier, a 1600-character body wraps; Composer: each refusal above renders its exact title and next step, `quiet-hours` for a viewer in `America/Los_Angeles` at an `America/New_York` store with `notBefore` `2026-12-19T13:00:00Z` reads "You can send it from 19 Dec 2026, 8:00 AM (Eastern Time). Nothing was queued, so send it again then."; an opted-out number disables Send; no phone number; template choice sends `templateId` and no `body`; the body over 1600 for a text cannot be sent; success toast and history re-read; `two stores: lead.write at Store A only, acting for Store B shows no composer and the reason, and no request is sent`; the request body never reaches `console` (spy on `console.*`: no calls).
- [ ] **Step 2: Run** `npx vitest run src/features/crm/workspace`. Expected: FAIL.
- [ ] **Step 3: Implement**; extend the fake (`refuseSend` option: status, slug, extensions).
- [ ] **Step 4: Run** the tests, `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `CustomerHistory.dc.html`, `ComposerText.dc.html`, `ComposerQuietHours.dc.html`, `ComposerNoConsent.dc.html`, `ComposerOptedOut.dc.html`, `ComposerNoSender.dc.html`, `ComposerNoAccess.dc.html`.
- [ ] **Step 6: Website:** the seven screens (`crm-customer-history`, `crm-composer-text`, `crm-composer-quiet-hours`, `crm-composer-no-consent`, `crm-composer-opted-out`, `crm-composer-no-sender`, `crm-composer-no-access`); counts.
- [ ] **Step 7: Commit** `feat(web): customer history and composer with refusals in plain words`.

### Task 12: Web: customer workspace, logging, tasks and appointments for the customer

**Files:**
- Create: `src/features/crm/workspace/{LogActivityDialog.tsx,LogActivityDialog.test.tsx,WorkPanel.tsx,WorkPanel.test.tsx,TaskDialogs.tsx,TaskDialogs.test.tsx,AppointmentDialogs.tsx,AppointmentDialogs.test.tsx,taskWrites.ts,appointmentWrites.ts}`
- Modify: `src/features/crm/crmTime.ts`, `src/features/crm/crmTime.test.ts` (`localToInstant`)
- Modify: `src/features/crm/customers/CustomerPage.tsx` (Tasks and appointments tab), `src/features/crm/workspace/workspaceWords.ts`, `src/test/fixtures/crm.ts`

**Interfaces:**
- Consumes: `logActivity`, `listTasks` (`customerId`/`leadId`), `createTask`, `completeTask`, `cancelTask`, `listAppointments` (`customerId`), `createAppointment`, `updateAppointment`, `changeAppointmentStatus`, `listAssignablePeople`; `useWorkspace` (Task 11: `actingLeadId` for logs, `pageLeadId` for tasks); `DateInput`, `TimeInput`, `PersonPicker` (Task 8); `storeDayRange`, `formatStoreDateTime` (Task 7).
- Produces (reused by Task 15):
  - `TaskDialogs`: `AddTaskDialog({ link, open, onClose }: { link: { customerId?: string; leadId?: string }; ... })`, `CompleteTaskDialog({ task })`, `CancelTaskDialog({ task })`.
  - `AppointmentDialogs`: `BookAppointmentDialog({ storeId, customerId, appointment?, open, onClose })` (book or reschedule), `AppointmentStatusActions({ appointment })` (renders nothing without `appointment.write` at `appointment.rooftopId`).
  - The callers decide whether to offer the task dialogs and booking; the permissions are stated below and in Task 15.
  - `localToInstant(day: string, time: string, zone: string): string` in `crmTime.ts` (store-local date and time to a UTC instant).
- Log what happened: "Log a call" (outcome up to 200, length in minutes to `durationSeconds`, notes), "Add a note", "Log a visit"; linked to the acting lead with `lead.write` at the acting store, else to the customer alone with `customer.write`; neither: no log buttons.
- Tasks for this customer (or this lead on a lead page): title (200), type, priority, due date and time in store time; complete with an optional outcome; cancel. A task added on a lead page links to the lead (`pageLeadId`), on a customer page to the customer alone (`customerId`; never `actingLeadId`); the panel lists by `leadId=pageLeadId` on a lead page, else by `customerId`.
- Task permissions (the server's): the tasks panel needs `lead.read` at the acting store (without it: no tasks panel); "Add task", Complete and Cancel need `lead.write` at the acting store, and on someone else's task also `lead.assign` there.
- Appointments for this customer (`lead.read` at the acting store needed to list; without it: no appointments panel): type, date, start, length (15 to 480 minutes), with whom (assignable people at the acting store), notes (500); "Book appointment" needs `appointment.write` at the acting store; Reschedule and the status actions need `appointment.write` at the appointment's store. Confirm, Cancel, "Showed", "No-show", Reschedule follow the server's transitions (Scheduled: Confirmed, Cancelled, Showed, NoShow; Confirmed: Cancelled, Showed, NoShow). 409 `overlap`: "This overlaps another appointment for {person}." and, with `lead.assign` at the store, a checkbox "Book it anyway" (sends `allowOverlap: true`).
- Every change sends If-Match from the row's `rowVersion`; 412 keeps the dialog's input and offers Reload.

- [ ] **Step 1: Write the failing tests** (axe on each state): log a call links the acting lead; a `customer.write`-only person logs against the customer alone; nothing to log with neither permission; add a task with a store-time due date (`localToInstant("2026-12-18", "17:00", "America/New_York") === "2026-12-18T22:00:00.000Z"`); `complete task: a stale task keeps the typed outcome, says "Someone else changed this record after you opened it." and Reload re-reads`; cancel; book an appointment; overlap explained, "Book it anyway" only for `lead.assign`; reschedule and each status action; `a task added on a customer page links to the customer, not to its open lead` (request has `customerId` and no `leadId` while the customer has an open lead); `a lead.read-only person sees tasks and appointments but no Add task, Complete, Cancel, Book appointment, Reschedule or status action`; `a customers-only person (customer.read and customer.write, no lead.read) sees no tasks or appointments panel` and makes no `listTasks` or `listAppointments` request; empty lines "No open tasks for this customer." and "No appointments for this customer.".
- [ ] **Step 2: Run** `npx vitest run src/features/crm/workspace`. Expected: FAIL.
- [ ] **Step 3: Implement**; extend the fake (`staleOn: string[]` of operation ids answering 412, `overlapOn`).
- [ ] **Step 4: Run** the tests, `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `LogCallDialog.dc.html`, `CustomerWork.dc.html` (tasks and appointments tab), `BookAppointmentOverlap.dc.html`, `CompleteTaskStale.dc.html`.
- [ ] **Step 6: Website:** `crm-log-call`, `crm-customer-work`, `crm-book-appointment-overlap`, `crm-complete-task-stale`; counts.
- [ ] **Step 7: Commit** `feat(web): log activity, tasks and appointments in the workspace`.

### Task 13: Web: Lead page (screen 3)

**Files:**
- Create: `src/features/crm/leads/{LeadPage.tsx,LeadPage.module.css,LeadPage.test.tsx,LeadFacts.tsx,LeadStatusControl.tsx,CloseLeadDialog.tsx,AssignLeadDialog.tsx,StageControl.tsx,leadWords.ts,leadQueries.ts,leadWrites.ts,leadTransitions.ts,leadTransitions.test.ts}`
- Modify: `src/app/routes.tsx`, `src/test/fixtures/crm.ts`

**Interfaces:**
- Consumes: `getLead`, `changeLeadStatus`, `assignLead`, `getOpportunity`, `changeOpportunityStage`, `listAssignablePeople`, `getCustomer`; `Workspace` (Task 11), work panel (Task 12).
- Produces:
  - `leadTransitions(status: LeadStatus): LeadStatus[]`: New: Working, Bad, Lost; Working: Converted, Bad, Lost; Duplicate: Working; others none.
  - `forwardStages(stage: OpportunityStage): OpportunityStage[]`: the later of New, Contacted, AppointmentSet, Showed, Demo, WriteUp (never Sold or Lost).
  - `useCloseLead()`: changes the lead's status to Lost or Bad with the reason, then the lead's open opportunity (found in `customer.opportunities` by `leadId`, read with `getOpportunity` for its ETag) to Lost with the same reason.
- Page: h1 the customer's name (document title "Lead"); facts: source, type, vehicle of interest (year, make, model), trade-in, received (store time), first response ("No response yet" or the time and "after 12 minutes"); status with the moves `leadTransitions` allows (`lead.write` at the lead's store), "Converted" with the help text "Use when the customer has bought"; assigned salesperson, "Assign" for `lead.assign` (PersonPicker of assignable people at the lead's store); opportunity stage ("New", "Contacted", "Appointment set", "Showed", "Demo", "Write-up", "Sold", "Lost") with "Move forward to" (`lead.write`); then the workspace acting for the lead's store with the lead.
- Close (exact copy): dialog "Close this lead" with "Mark as lost" or "Mark as bad", reason (required, at most 200 characters, `CharacterCount`), "Its open opportunity is marked lost with the same reason." When the second change fails: banner "The lead is closed, but its opportunity is still open." with "Close the opportunity" (retries the second change only).

- [ ] **Step 1: Write the failing tests** (axe on each state): `leadTransitions.test.ts`; loading, 404, facts with "Name unavailable" assignee; status move to Working; `close as lost changes the lead then its opportunity with the same reason`; `when the opportunity change fails the page says so and Close the opportunity retries only it`; `a stale lead keeps the typed Lost reason, shows the stale message and Reload`; assign (manager only; a salesperson sees no Assign); move forward; Converted help text; `two stores: a lead at a store where the person has lead.read only shows no status, stage or assign control and no composer`; a lead on a store outside scope reads as not available.
- [ ] **Step 2: Run** `npx vitest run src/features/crm/leads`. Expected: FAIL.
- [ ] **Step 3: Implement**; extend the fake (`failOn: string[]` of operation ids answering 500 once).
- [ ] **Step 4: Run** the tests, `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `Lead.dc.html`, `LeadClose.dc.html`, `LeadCloseHalf.dc.html` (opportunity still open), `LeadAssign.dc.html`, `LeadReadOnly.dc.html`.
- [ ] **Step 6: Website:** `crm-lead`, `crm-lead-close`, `crm-lead-close-half`, `crm-lead-assign`, `crm-lead-read-only`; counts.
- [ ] **Step 7: Commit** `feat(web): lead page`.

### Task 14: Web: Leads list and New lead (screens 2, 4)

**Files:**
- Create: `src/features/crm/leads/{LeadsPage.tsx,LeadsPage.module.css,LeadsPage.test.tsx,leadListParams.ts,leadListParams.test.ts,NewLeadPage.tsx,NewLeadPage.test.tsx,newLeadForm.ts}`
- Modify: `src/app/routes.tsx`, `src/features/crm/leads/leadWords.ts`, `src/test/fixtures/crm.ts`

**Interfaces:**
- Consumes: `listLeads` (with `assignedTo=me|unassigned`), `createLead`, `listLeadSources`; `Pager`, `DateInput`; `storeDayRange`.
- Produces: `leadListParams`: `{ status?: LeadStatus; assigned?: "me" | "unassigned"; from?: string; to?: string; page: number }` read from and written to the query string under exactly those names (no personal data in it); My day's "See all" (Task 7) links to `/crm/leads?status=New&assigned=me`, which must open the list filtered to New and Me; `from`/`to` are store-local days sent as `storeDayRange(from).from` and `storeDayRange(to).to`.
- Leads list (store selector applies): columns "Customer", "Source", "Type", "Status", "Received" (store time), "Assigned to" ("Nobody" when none); filters Status (All and each status), "Assigned to" (Anyone, Me, and Nobody only with `lead.assign` at the store), "Received from" and "to"; `Pager` 25; "New lead" with `lead.write` at the store. Rows link to `paths.crm.lead(id)`.
- New lead: store (stores with `lead.write`; the selected one first), source (text 1 to 100 with the dealership's source names offered through a `<datalist>`), category (Phone first, then Walk-in, Internet, Referral, Event, Service, Marketing), type (Sales first), first and last name (100), email, phone (one of them: "Enter an email address or a phone number."), optional vehicle (year, make, model, trim, VIN, stock number, new or used), trade-in (500), comments (4000), and "The customer agreed to be contacted" with channel (Text, Email, Call) and "What you told the customer" (required when checked; `capturedAt` from the injected clock). Answers: `Created`: go to the lead page with toast "Lead created."; `Duplicate`: go to it with toast "This customer already had an open lead, so this one is marked as a duplicate.".

- [ ] **Step 1: Write the failing tests** (axe on each state): `leadListParams.test.ts` (including `status=New&assigned=me` read as New and Me); list loading, empty ("No leads match these filters."), error, rows; `with the names key unreachable the rows show Name unavailable and the page is not an error`; filters update the query string and the request; "Nobody" filter only for a manager; paging; new lead validation, consent fields required when checked, created, duplicate, field errors from 400 (`person.email`).
- [ ] **Step 2: Run** `npx vitest run src/features/crm/leads`. Expected: FAIL.
- [ ] **Step 3: Implement**; extend the fake (`namesUnavailable` option).
- [ ] **Step 4: Run** the tests, `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `Leads.dc.html`, `LeadsManagerUnassigned.dc.html`, `NewLead.dc.html`, `NewLeadErrors.dc.html`.
- [ ] **Step 6: Website:** `crm-leads`, `crm-leads-unassigned`, `crm-new-lead`, `crm-new-lead-errors`; counts.
- [ ] **Step 7: Commit** `feat(web): leads list and new lead`.

### Task 15: Web: Tasks and Appointments pages (screens 8, 9)

**Files:**
- Create: `src/features/crm/tasks/{TasksPage.tsx,TasksPage.test.tsx,taskWords.ts}`, `src/features/crm/appointments/{AppointmentsPage.tsx,AppointmentsPage.test.tsx,appointmentWords.ts}`, `src/features/crm/customers/CustomerSearchField.tsx` (+ test)
- Modify: `src/app/routes.tsx`, `src/test/fixtures/crm.ts`

**Interfaces:**
- Consumes: `listTasks`, `assignTask`, `listAppointments`, `searchCustomers`, `listAssignablePeople`; `AddTaskDialog`, `CompleteTaskDialog`, `CancelTaskDialog`, `BookAppointmentDialog`, `AppointmentStatusActions` (Task 12); `PersonPicker`, `DateInput`, `Pager`.
- Produces: `CustomerSearchField({ onPick }: { onPick: (customer: { id: string; name: string }) => void })`: the server's exact search inside a dialog, results as buttons, search text in state only.
- Tasks (ignores the store selector): "Open", "Completed", "Cancelled" filter; my tasks by due time with overdue marked "Overdue"; managers (`lead.assign` anywhere) pick another person ("Whose tasks", assignable people at the selected store); actions complete, cancel, reassign (managers, `assignTask`); "Add task" opens `AddTaskDialog` after picking a customer with `CustomerSearchField`.
- Task permissions (the server's; a `TaskItem` carries no store, so they are checked at any store): the page needs `lead.read` (the menu entry already does); "Add task", Complete and Cancel need `lead.write` (`canAnywhere`), and on someone else's task also `lead.assign` (`canAnywhere`); reassign needs `lead.assign`.
- Appointments (store selector applies): a day (`DateInput`, default the store's today, "Previous day", "Next day"), "Mine" or "Everyone"; rows: time (store time), customer, type, with whom, status; actions from `AppointmentStatusActions` (`appointment.write` at the row's store); "Book appointment" after picking a customer, shown only with `appointment.write` at the selected store.

- [ ] **Step 1: Write the failing tests** (axe on each state): tasks loading, empty ("You have no open tasks."), overdue mark, status filter, manager picks another person (a salesperson sees no picker), reassign, add via customer search, `a lead.read-only person sees their tasks with no Add task, Complete, Cancel or reassign`; appointments loading, empty ("No appointments on 18 Dec 2026."), day moves, mine or everyone, actions, booking after search, times in store time with the zone line for a Pacific viewer, `a lead.read-only person sees the appointments with no Book appointment and no status action`.
- [ ] **Step 2: Run** `npx vitest run src/features/crm/tasks src/features/crm/appointments src/features/crm/customers`. Expected: FAIL.
- [ ] **Step 3: Implement**.
- [ ] **Step 4: Run** the tests, `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `Tasks.dc.html`, `TasksManager.dc.html`, `Appointments.dc.html`, `AppointmentsEmpty.dc.html`.
- [ ] **Step 6: Website:** `crm-tasks`, `crm-tasks-manager`, `crm-appointments`, `crm-appointments-empty`; counts.
- [ ] **Step 7: Commit** `feat(web): tasks and appointments pages`.

### Task 16: Web: Store dashboard (screen 10)

**Files:**
- Create: `src/features/crm/dashboard/{DashboardPage.tsx,DashboardPage.module.css,DashboardPage.test.tsx,dashboardWords.ts}`
- Modify: `src/app/routes.tsx`, `src/test/fixtures/crm.ts`

**Interfaces:**
- Consumes: `getCrmDashboard`; `DateInput`; `storeToday`.
- Dashboard (`lead.read` and `report.read` at the selected store; customers-only access, such as Office with `report.read` and no `lead.read`, never sees it): "From" and "To" (store-local days; default the first of the store's month to the store's today; at most 366 days: "Choose at most 366 days."); figures "Leads", "Duplicates", "First response" (median and average minutes, "Within the response time" percent, "No response"), "Appointments set", "Showed", "Show rate", "Sold", "Lost", "Close rate"; tables "By source" and "By salesperson" (`Table`). 503: "The dashboard cannot be shown right now. Try again in a few minutes." with "Try again". Without both `lead.read` and `report.read` at the store the route shows the area's not-found page and the menu has no entry (Task 7).

- [ ] **Step 1: Write the failing tests** (axe on each state): loading, figures and both tables, zero leads (percent "0%"), range over 366 days refused before a request, 503 message, a salesperson opening the address gets not found and no request; an Office person (`report.read` and `customer.read`, no `lead.read`) opening the address gets not found and no request.
- [ ] **Step 2: Run** `npx vitest run src/features/crm/dashboard`. Expected: FAIL.
- [ ] **Step 3: Implement**.
- [ ] **Step 4: Run** the tests, `npm run lint`, `npm run typecheck`, `npm run test`. Expected: PASS.
- [ ] **Step 5: Mockups:** `Dashboard.dc.html`, `DashboardBusy.dc.html`.
- [ ] **Step 6: Website:** `crm-dashboard`, `crm-dashboard-busy`; counts.
- [ ] **Step 7: Commit** `feat(web): store dashboard`.

### Task 17: End to end (design section 9)

**Files:**
- Create: `src/DealerPlatform.Web/e2e/crm-daily-work.spec.ts`, `src/DealerPlatform.Web/e2e/support/crm.ts`

**Interfaces:**
- Consumes: `createTestDealer`, `changeTestDealerStatus` (`e2e/support/dealers.ts`), `acceptInvitation`, `acceptInvitationAs`, `signInAsDealerAdmin`, `dealerAdminSession` (`dealerAdmin.ts`), `invitationToken` (`mail.ts`), `expectNoAxeViolations`, `scrollsSideways` (`axe.ts`), `expectAccessibleAtBothWidths` (`chat.ts`).
- Produces in `e2e/support/crm.ts`:
  - `inviteColleague(adminPage: Page, person: { name: string; email: string; role: "Salesperson" | "Sales Manager" }): Promise<void>` (the People page, as `people.spec.ts` does).
  - `storeIdOf(operatorPage: Page, dealer: TestDealer): Promise<string>` (`GET /ops/tenants/{id}`, the first store's id).
  - `giveStoreSenders(operatorPage: Page, dealer: TestDealer, rooftopId: string): Promise<void>`: the existing staff operation `assignInboundAddress` (`POST /ops/tenants/{tenantId}/inbound-addresses`), called twice with the antiforgery header the app's client sends: `{ rooftopId, kind: "Email", address: "crm-<runId>@e2e.example.com", purpose: "crm" }` and `{ rooftopId, kind: "Sms", address: "+1555010" plus four digits, purpose: "crm" }`. The text sender is needed because sending checks the sender address before consent: without it a text is refused as `no-sender-address` ("{store} cannot send texts yet."), not for consent. If the procedure refuses that domain or number, use one it accepts and say so in the file's comment; never a real one.
- Spec (serial, one dealer; sign-ins: administrator, salesperson, manager, three in all; trace off; no customer value in a step title; the dealer closed in `afterAll`):
  1. Staff create the dealer and give its store an email and a text sender address (`giveStoreSenders`). The administrator signs in, invites "Riley Sample" (Salesperson) and "Morgan Example" (Sales Manager); both accept.
  2. The manager signs in, lands on My day, enters a phone lead for "Jordan Sample" (`jordan.sample.<runId>@example.com`, `+1555010` plus four digits, no consent); the lead page first shows the manager as assigned (Task 6A: routing assigns nobody, so the lead goes to the person who entered it); the manager then assigns it to Riley on the lead page.
  3. Riley signs in, lands on My day and sees the lead under "New leads waiting for you"; opens it.
  4. Riley sends a text: refused with "This customer has not agreed to get texts at this number." (the store has a text sender, and consent is checked before quiet hours, so the time of day does not matter); nothing queued.
  5. Riley sends an email: "Message queued to send."; the history shows the email (any delivery state: no provider is called).
  6. Riley logs a call with an outcome; it is in the history.
  7. Riley books an appointment for tomorrow at 10:00 AM store time and confirms it; adds a task and completes it.
  8. The manager reassigns the lead to themself, opens the dashboard for this month and sees 1 lead.
  9. axe on every page state visited (My day, lead page, composer refusal, dialogs, dashboard) at 1280 and 1024 px, and no page scrolls sideways.

- [ ] **Step 1: Write the spec and helpers.**
- [ ] **Step 2: Run** with the Aspire stack up: `npm run e2e -- crm-daily-work.spec.ts`. Expected: PASS. Then `npm run e2e` (whole suite, including the four specs whose landing or menus changed in Task 7) and `npm run e2e:build`; save both logs in the plan workspace.
- [ ] **Step 3: Commit** `test(e2e): CRM daily work end to end`.

### Task 18: Dealer guide, README, As built

**Files:**
- Create: `docs/operations/crm-daily-work.md`
- Modify: `docs/operations/dealer-admin.md` (one line pointing to the CRM guide), `README.md` (Status paragraph and the Documentation list), `docs/superpowers/specs/2026-12-18-crm-daily-work-design.md` (new section "12. As built")

- [ ] **Step 1: Write the guide** "Your CRM: a guide for salespeople and managers", in the dealer's voice like `dealer-admin.md`: who gets the CRM and where each person lands; choosing a store and store time; My day and each of its lists (and what "waiting for a reply" means: until someone writes back or logs a call, note or visit); leads (filters, new lead, and that a lead you enter by hand that nobody is routed to is assigned to you, working a lead, closing it and its opportunity); customers (search rules, details, consent, asked to stop, bounced email); writing to a customer and every refusal with what to do (same words as the screens); logging; tasks; appointments and overlaps; the dashboard; live updates and toasts (after you enter a lead that comes to you, you see "Lead created." and also "New lead assigned to you"); what each role can do (design section 7's table in plain words); what is not here yet (projects 2 to 4, phone layout, search). Made-up examples only.
- [ ] **Step 2: README:** a Status paragraph in the house form ("CRM daily work (December 2026 plan) is built: ...", what is tested, what has not been tried with real providers) and the guide in the Documentation list.
- [ ] **Step 3: As built:** section 12 of the design lists what differs from sections 5 to 9 as built, and the decisions of this plan that the owner has not seen, including: design 6.11 built in Task 6A (a hand-entered lead nobody is routed to goes to its enterer); the Dashboard needs `lead.read` and `report.read` at the store, so Office (`report.read` without `lead.read`) gets Customers only; "with whom" on an appointment lists the store's assignable people (`lead.write` holders), so Service Advisors are not offered; "Asked to stop" records an `OptOut` consent (`customer.write`) rather than calling the staff opt-out route (`lead.write`).
- [ ] **Step 4: Check** no em dash in any changed file (`grep -rn $'\u2014'` over the changed paths finds nothing) and every link resolves.
- [ ] **Step 5: Commit** `docs: CRM daily work guide, README and as built`.

---

## Decisions made while planning

1. **OpenAPI opt-in per endpoint, not by prefix.** `DocumentedPrefixes` documents every route under a prefix, so adding `/api/customers` or `/api/leads` would document sensitive data, reprocessing and enrolment, which the screens do not use. A `Documented()` mark keeps "only the operations these screens use" (design 6.1) and the exclude-by-default rule.
2. **CRM schema ids are prefixed by their endpoint class** (`LeadStatusRequest`, `AppointmentStatusRequest`, ...): the CRM classes reuse `StatusRequest`, `AssignRequest`, `ConsentRequest`, `CreatedResponse` and three `PagedResult<T>`, and the document fails on a clash. Generic page types are not prefixed (their item type names them); the web reads page types through `paths`.
3. **409 and 503 answers are declared per operation** with a new `WithProblem` metadata, and the shared `Problem` schema gains `notBefore` and `reason`, which the composer needs.
4. **The customer PATCH body stays open in the document** (the handler reads raw JSON to tell absent from null); the web carries the allowed keys in `CustomerProfilePatch`.
5. **Design 6.10 confirmed by the code:** `CrmReadQueries` records hold C# enums and the API has no string-enum converter, and `OpenApiTests.Enums_are_described_as_strings` forbids numbers; the records become names in Task 1.
6. **`/api/me` time zone is an IANA id** (the browser formats with IANA ids; the setting holds Windows ids), `""` when unset, so `/api/me` never fails; permissions are read uncached, as its roles are.
7. **Names degrade only in lists and look-ups.** `PeopleDirectory` lets the key outage propagate (503); a new `ICrmPeopleNames` maps it to "Name unavailable". The store dashboard keeps its existing 503 (design 6.3 names list rows) and the page says it is busy.
8. **Names are also added to timeline rows and the customer page's lead and opportunity rows**, which name a person (design 6.3 "where a row names a person"), so the history and Details make no extra reads.
9. **Lead sources have no store in the data model**, so `listLeadSources` is dealership-wide and needs `lead.read` at any store.
10. **What counts as an answer** (design 6.7 made exact): a failed message does not count (the customer never got it); a call, email, text, note or visit logged by a person counts at any store (activities belong to the customer); a lead status-change note counts (a person wrote it); task completions and notes written by the system (no user) do not.
11. **The push addressee no longer falls back to the customer owner**, as design 6.7 says; this is the only change to inbound handling.
12. **Task list filters:** with `customerId` or `leadId` and no `assignedTo`, the answer is every task for that record the caller may already see, so the workspace shows the whole picture to a manager and a salesperson's own tasks to a salesperson, under the existing visibility rule.
13. **My day:** at most 10 rows per list with totals; "today" is the selected store's day; tasks due before the end of that day (all stores); cancelled appointments left out; the answer carries `today` for the page.
14. **The selected store is kept in `sessionStorage`** per user id (a store id only), so a reload keeps it; it is cleared on sign-out.
15. **Landing:** wrong-area redirects use `homeFor`, but a person who lost administrator rights still goes to `/chat`, where the existing notice is shown. Four existing end-to-end specs expected a Salesperson to land on "Colleagues" at `/chat`, or chat menus without "CRM", and change in Task 7.
16. **Toasts appear only inside the CRM area:** chat and administration may not import the CRM feature; their menus link to it.
17. **The close reason is limited to 200 characters**, the opportunity's limit, so one reason fits both the lead (500) and its opportunity.
18. **Document titles never carry a customer's name** ("Lead", "Customer"); the h1 does. Browser history and synced tabs are outside the screen.
19. **The customer search text never enters the address** (it is a name, email or phone number); list filters and page numbers may.
20. **The lead page finds its opportunity in the customer's record** (`Customer360.opportunities` by `leadId`) and reads it for its ETag, so no opportunity filter is added.
21. **Adding a task or booking from the Tasks and Appointments pages** first picks a customer with the existing exact search, since a task needs a link.
22. **The people picker is a native select** and the date and time fields are native inputs with a formatted echo; a combobox is not needed for one store's people.
23. **The end-to-end test gives the store an email and a text sender address** through the existing staff operation (`assignInboundAddress`; amended 19 Dec 2026): sending checks the sender address before consent, so without a text sender the text would be refused as `no-sender-address` and never reach the consent refusal the test expects. Queuing checks no contract entitlement, and "queued" is all the test asserts.
24. ~~**Manual leads at a store without routing rules arrive unassigned.**~~ Superseded by design 6.11, Task 6A (19 Dec 2026).
25. **`formatPhone` moves to `src/features/shared/phone.ts`** so the CRM does not import the onboarding feature.

### Rulings after the pre-flight scan, 19 Dec 2026

The scan of this plan against the design and the code found 18 points; the owner's rulings are carried in the tasks named.

1. Task 17 step 4 needs a text sender: the store also gets an `Sms` `crm` address (555 number); Decision 23 amended (Task 17).
2. Task 1 updates `Every_documented_success_response_has_a_schema`, `Only_allow_listed_prefixes_are_documented` (first loop too) and `SpaHostingTests`, and types every 201 body (Task 1).
3. Row builders take names already read; My day reads names once for tasks and appointments together (Tasks 3, 6).
4. `ToastProvider` moves inside `BrowserRouter`, so a toast link works in production; tested through `App` (Task 9).
5. "Asked to stop" sends `recordConsent` with `OptOut` (`customer.write`); `recordOptOut` is not documented, so Task 1 has 32 operation ids (Tasks 1, 10).
6. `useWorkspace()` gains `pageLeadId`: tasks link it, messages and logs link `actingLeadId` (Tasks 11, 12).
7. Task and appointment controls state their permissions, with tests for a `lead.read`-only person and, in the workspace, a customers-only person (Tasks 12, 15).
8. The Dashboard needs `lead.read` and `report.read` at the selected store, so Office gets Customers only; in As built (Tasks 7, 16, 18).
9. Task 7 changes every e2e line the new landing and menus break (four specs); `fakeMe` holds no permission and CRM tests pass stores through `renderCrmArea` (Tasks 2, 7).
10. Decision 24 struck, the Architecture line names the two behaviour changes, Task 18 covers 6.11, and Task 17 asserts the entered lead is first the manager's (Tasks 17, 18).
11. The person who enters a lead that comes to them also gets "New lead assigned to you": accepted, explained in the guide (Task 18).
12. An open lead decides who owns a reply (its assignee, or nobody when unassigned); the last sender only when there is no open lead (Task 5).
13. My day's "See all" links to `/crm/leads?status=New&assigned=me`, the names `leadListParams` reads (Tasks 7, 14).
14. Task 7 asserts only the `/crm/customers` address for a customers-only person; Task 10 adds the heading (Tasks 7, 10).
15. `OpenApiSetup.cs` and `OpenApiTests.cs` added to Tasks 4 and 6, with `RequiredQueryParameters` for `listAssignablePeople`, `listSendingTemplates` and `getMyDay` (Tasks 4, 6).
16. "With whom" stays the assignable people (`lead.write` holders), leaving Service Advisors out: accepted, in As built (Tasks 12, 18).
17. The customer display-name rule stays in two places; the web test uses the server theory's cases (Task 10).
18. `Customer360.ssnLast4` and `sensitiveRowVersion` stay in the answer; the customer page never renders, logs or keeps them, with a test (Task 10).

Task 1's own pre-build questions were ruled the same day and are in Task 1's text: a 202 may carry a body, the open PATCH body shape, `SpaHostingTests`, `assignTask` 409, 404 on the eight out-of-scope operations without a route parameter, typed 201 bodies, request enums list only accepted values.
