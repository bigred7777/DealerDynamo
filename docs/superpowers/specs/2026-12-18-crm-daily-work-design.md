# CRM screens, project 1: a salesperson's daily work

Date: 18 Dec 2026. Status: built; see section 12.

The owner asked for the CRM's user interfaces and said to go with the proposed order and the designer's own picks. Every choice below that
the owner did not state himself is marked "my call".

## 1. Intent

The CRM exists on the server (customers, leads, opportunities, tasks, appointments, two-way email and text with consent rules, a manager
dashboard) but only as an API. Nobody at a dealership can use it. A dealership user who is not an administrator signs in and lands on chat,
because there is nothing else for them.

This project builds the screens a salesperson or BDC agent works in all day, so that a store can take a lead from arrival to a booked
appointment without leaving the application. It is the first of four CRM screen projects:

1. **Daily work** (this document): my day, leads, customers with their conversation and history, tasks, appointments, the store dashboard.
2. The showroom floor: showroom visits and the up queue.
3. Manager set-up: routing rules, sales processes, message templates, possible opt-out reviews.
4. Marketing: campaigns.

## 2. Goals, non-goals, anti-goals

### Goals

1. A salesperson who signs in sees what needs them now: new leads assigned to them, customers waiting for a reply, tasks due, today's
   appointments.
2. They can work a lead end to end: read it, call or message the customer, log what happened, book an appointment, add a follow-up task,
   move the lead and its opportunity forward, or close it with a reason.
3. They can find any customer of the dealership, read one history (calls, notes, visits, emails and texts in both directions), and write to
   the customer by text or email from the same page.
4. A refusal to send (no consent, quiet hours, bounced address, no sender address) is explained in plain words with what to do next. The
   screens never offer a way around a consent rule.
5. A sales manager additionally can assign and reassign leads and tasks, see everyone's tasks, and read the store dashboard.
6. The screens follow the web app's existing rules without exception (section 8), and every screen has a mockup on the design canvas and an
   entry on the website's Screens pages.

### Non-goals (this project)

- Showroom and up queue, routing rules, sales processes, templates management, campaigns, possible opt-out reviews (projects 2 to 4).
- A pipeline board for opportunities. The stage is shown and changed on the lead and customer pages only.
- Sensitive customer data (social security number, date of birth, driver's licence): not shown and not entered here. It belongs with
  finance and the DMS.
- Merging duplicate customers, setting a customer's owner, creating an opportunity by hand.
- Better customer search. Search stays as the server has it: an exact email, an exact phone number, or the start of a last name or company
  name. (Customer data encryption is a separate later project and decides what search can become.)
- A phone layout. Like the rest of the application these screens target laptop widths (1024 to 1280 px). My call; see section 10.
- The CRM under staff "view as a dealer". Staff see the administration area only, as today.
- A calendar grid. Appointments are a day-by-day agenda list.
- Reading or changing a lead's sales-process enrolment.

### Anti-goals (a failure even if it works)

- Any screen that lets a user send to a customer the consent rules would refuse, or that hides why a send was refused.
- A customer's name, address, phone number or message text in a URL, a log line, the browser console or an error report.
- A screen that shows a control the signed-in person may not use and answers 403 when they try. Controls follow the person's permissions.
- A list that makes one request per row to show names.
- Weakening any existing guarantee: at-most-once sending, quiet hours, store scoping (a record outside the person's stores is "not found"),
  optimistic concurrency (a stale change is refused, never silently overwritten).

## 3. Constraints (found in the code, 18 Dec 2026)

1. No CRM operation is in the OpenAPI document, and the web client is typed from that document. The web app cannot call the CRM until the
   operations it needs are documented with operation ids.
2. List answers carry ids only: a lead row has no customer name, source name or salesperson name.
3. `/api/me` returns role names per store, not permissions, and no store time zone.
4. A salesperson holds `customer.read`, `customer.write`, `lead.read`, `lead.write`, `appointment.write`. They cannot read the dashboard
   (`report.read`), the templates (`crm.configure`), other people's tasks or assign anything (`lead.assign`).
5. Customers belong to the whole dealership; leads, opportunities, appointments and messages are scoped by store. Tasks have no store of
   their own: a task belongs to a person and is linked to a customer, a lead or an opportunity.
6. There is no conversation list, no unread state, no "my day" query, no list of people a lead can be assigned to, no lead-source list for
   dealership users, and tasks and appointments cannot be filtered by customer or lead.
7. The server already pushes `notify` and `assigned` events (ids only) for new leads, assignments, missed response deadlines, inbound
   replies and appointments. The web client receives them and ignores them.
8. Texts obey quiet hours even when a salesperson sends them by hand (409 `quiet-hours` with the earliest allowed time); emails do not.
9. The administration area is closed to other features by design. A new area needs its own shell.

## 4. Approaches considered

**A. Screens on the API exactly as it is.** Document the existing operations and build the screens, filling in names by reading each
customer separately and hard-coding the role-to-permission table in the web app. No server logic changes. Rejected: every list makes a
request per row, the permission table goes stale the day roles become editable, and "my day" and "waiting for a reply" cannot be built at
all.

**B. Small server groundwork first, then screens on the typed client (chosen).** Add the read-side pieces the screens cannot do without
(names in rows, the person's permissions and store time zones, a my-day query, a waiting-for-reply query, people and source look-ups, a few
filters), document the CRM operations, then build the area screen by screen. The write side of the CRM is not changed. This costs a few
server tasks before the first screen appears, and gives screens that are fast, honest about permissions and typed end to end.

**C. A separate screen-shaped API layer** (one aggregate endpoint per page). Rejected: it duplicates the scoping and permission logic in a
second place and leaves two contracts to keep in step.

Within B, the pages are **customer-centred** (my call): the customer page is the workspace where history is read and messages are written,
and a lead page is the same workspace with the lead's own facts on top. A lead-centred design would split one customer's history across
their leads.

## 5. What gets built

### 5.1 The CRM area

- A new area at `/crm` with its own shell (side menu: My day, Leads, Customers, Tasks, Appointments, Dashboard), built on the shared frame
  the other shells use. Menu items the person has no permission for are absent.
- Who gets the area: anyone with `lead.read` or `customer.read` at any store. Landing: a dealership user who holds `lead.read` lands on
  `/crm`; everyone else lands on chat as today (people with only `customer.read`, such as office, parts and finance roles, get a CRM menu
  link and see Customers only). Administrators keep landing on the administration area. Each dealership shell's menu links to the other areas the person may use (CRM,
  Chat, Administration). (My call.)
- Store choice: a person with more than one store gets a store selector in the shell. The choice is kept for the session and applies to
  My day, Leads, Appointments and the Dashboard. The Customers list is dealership-wide and ignores it. Tasks are personal and ignore
  it: a person sees all their tasks whichever store is selected. On a customer page the selected store is the store the person acts for
  (5.3).
- Times are shown in the selected store's time zone, labelled when it differs from the viewer's own.

### 5.2 Screens

| # | Screen | Who | What it does |
|---|---|---|---|
| 1 | My day | lead.read | Four lists: new leads assigned to me at the selected store that nobody has answered (oldest first, with how long they have waited), customers waiting for a reply from me there, my open tasks due today or overdue (all stores), my appointments today at the selected store. A person with `lead.assign` also sees "Replies nobody owns" for the store. Each row opens its lead or customer. Refreshes when a push arrives. |
| 2 | Leads | lead.read | Paged list: customer, source, type, status, received, assigned to. Filters: status, "mine", "unassigned" (managers), received date range. "New lead" opens screen 4. |
| 3 | Lead page | lead.read | The lead's facts (source, type, vehicle of interest, trade-in, received, first response), status with the changes the server allows, assigned salesperson (managers can assign), the opportunity's stage with "move forward", then the customer workspace (5.3) for this customer, acting for the lead's store. Closing: marking the lead Lost or Bad asks for one reason and also marks its open opportunity Lost with that reason, so the dashboard's lost count is right; if the second change fails the page says so and offers it again. Converted is offered with the help text "Use when the customer has bought". |
| 4 | New lead | lead.write | Manual entry for a phone or walk-in lead: store, source, category, type, person (email or phone required), optional vehicle, trade-in and comments, optional consent capture. Shows whether it was created or matched an existing lead. |
| 5 | Customers | customer.read | Search box (with the three kinds of search explained under it) and a paged list: name or company, primary email and phone, a "possible duplicate" mark. "New customer" opens screen 7. |
| 6 | Customer page | customer.read | Header (name, stage, preferred contact, duplicate mark) and the customer workspace (5.3), plus Details: contact points with consent, profile editing, vehicles, deals and repair orders (read only), leads and opportunities at the person's stores. |
| 7 | New customer | customer.write | Type, names or company, emails and phones with labels, primary store. |
| 8 | Tasks | lead.read | My open tasks by due time, with completed and cancelled filters. Managers can pick another person. Create, complete with an outcome, cancel, reassign (managers). |
| 9 | Appointments | lead.read | Agenda for a chosen day at the selected store: time, customer, type, with whom, status. "Mine" or everyone. Book, reschedule, confirm, cancel, mark showed or no-show. An overlap is explained; managers may allow it. |
| 10 | Store dashboard | report.read | The existing manager dashboard for a store and date range: leads, duplicates, first-response time, appointment and close rates, by source and by salesperson. |

Dialogs opened from these pages: log a call, note or visit; add a task; book or change an appointment; record consent or "asked to stop";
add or remove an email or phone; change lead status; assign.

### 5.3 The customer workspace (shared by the lead page and the customer page)

- **Which store**: the lead page acts for the lead's store. The customer page acts for the selected store: messages are sent from it, and
  a message or logged activity is linked to the customer's newest open lead at that store when there is one (which stops that lead's
  response clock and counts on the dashboard), otherwise to the customer alone. Without `lead.write` at the selected store there is no
  composer, and the page says why.
- **History**: one list, newest first, of activities and messages in both directions, loaded in pages ("Show earlier"). A message shows its
  channel, direction and delivery state (queued, sent, delivered, failed). A failed message's reason comes from the note the server writes.
- **Write to the customer**: choose text or email and which of the customer's own numbers or addresses; type a message or pick a template
  for that store and channel; send. The composer shows the consent state of the chosen contact point before sending. On the lead page the
  message is linked to the lead, which stops the lead's response clock.
- **Refusals in plain words**, each with the next step: no opt-in for texts (record the customer's verbal consent, if they gave it);
  customer opted out (only the customer can opt back in); quiet hours (earliest time shown in store time; nothing is queued); bounced
  address (fix or clear the address); no sender address for this store (only DealerDynamo support can set one up: the page gives the
  support address).
- **Log what happened**: call (with outcome and length), note, visit. A person without `lead.write` but with `customer.write` can still
  log against the customer alone, as the server allows.
- **Tasks and appointments** for this customer, with add and complete. A task added on a lead page is linked to the lead; on a customer
  page, to the customer.

### 5.4 Live updates

The web client starts acting on the pushes it already receives. A push never carries content: it only tells the screens which lists to
read again. A new lead assigned to me and a reply from one of my customers also raise a toast with a link ("New lead assigned to you",
"A customer replied"), with no customer name in the toast.

## 6. Server work this project includes

Read-side additions and documentation, plus the two small behaviour changes named in items 7 and 11. Nothing else about how leads are
processed, messages are sent or consent is decided changes.

1. **CRM operations in the OpenAPI document** with operation ids and declared problem answers, for every operation these screens use.
2. **`/api/me`**: per store, the person's permission codes and the store's time zone.
3. **Names in list rows**: customer display name on lead, task and appointment rows; lead source name on lead rows; the assigned person's
   display name where a row names a person. Names of people come from the people directory in one read per page, never per row. If the
   key that protects names cannot be reached the list still answers, with "Name unavailable".
4. **People look-up for a store**: the active people who can be assigned a lead there (id and display name), readable with `lead.read`.
5. **Lead sources** for a store (id and name), readable with `lead.read`.
6. **My day query** for the signed-in person and a store: the four lists of screen 1, each capped, with totals.
7. **Waiting for a reply** (my call; see section 10). No read markers are stored.
   - A customer is waiting at a store while their newest message there, on either channel, is later than every contact from the store:
     any message a person sent them from that store on either channel, and any activity (call, note or visit, in either direction) anyone
     logged for that customer after it. Automated messages (sales process steps, campaigns, reminders) do not count as an answer, and
     neither does completing a task.
   - Whose it is: the assignee of the customer's newest open lead at that store; if there is none, the person who last sent the customer
     a message from that store; if there is none, nobody. (The customer "owner" field exists but nothing sets it, so it is not used.)
   - Replies nobody owns are listed for people with `lead.assign` at the store.
   - The inbound push is addressed by the same rule, from one shared piece of code, so the toast and the list always agree. This is the
     one change to inbound message handling: who is told, not what is stored.
8. **Filters**: tasks by customer or lead; appointments by customer; leads by "unassigned".
9. **Templates readable for sending**: a person with `lead.write` at a store can list the templates usable there for a channel. Changing
   templates stays with `crm.configure`.
10. **Customer page data**: confirm that vehicles, deals and repair orders send their enumerations as names like the rest of the API, and
    fix it if they do not.

11. **A hand-entered lead that routing assigns to nobody goes to the person who entered it** (owner's decision, 19 Dec 2026). When
    someone enters a lead by hand (screen 4) and the store's routing rules name no salesperson, the lead and its opportunity are assigned
    to that person, provided they are active and hold `lead.write` at the lead's store. Leads from every other source are untouched, and
    a lead that routing does assign is untouched. This is the one change to lead processing in this project.

## 7. Permissions on screen

Controls are shown from the permission codes in `/api/me`, per store. The server stays the authority: a control that is shown and then
refused (a permission changed a minute ago) gets the standard "You no longer have access to this" answer, not a broken page.

| Capability | Needs |
|---|---|
| See the CRM area | lead.read or customer.read |
| My day, Leads, Tasks, Appointments | lead.read |
| See Customers and a customer page | customer.read |
| Change a lead, send a message, add tasks, log activity on a lead | lead.write |
| Log activity on a customer alone | customer.write |
| Edit a customer, contact points, consent | customer.write |
| Book and change appointments | appointment.write |
| Assign leads and tasks, see other people's tasks, allow an overlap | lead.assign |
| Store dashboard | report.read |

People without `lead.read` (service advisors, finance, office, parts) get Customers only in this project; reading the appointments
list needs `lead.read` on the server today and that is not changed here.

## 8. Rules the screens follow (existing, binding)

- One React and TypeScript app; typed client generated from the OpenAPI document; reads with `readApi`, writes only through
  `useAppMutation`; realtime only through the existing realtime module and hooks.
- Strict content security policy: no inline styles, colours only from the tokens file, system fonts. Own `src/ui` components on Radix and
  CSS Modules. New shared components this project needs (pager, tabs, date and time fields, a picker for people) are added to `src/ui`.
- WCAG 2.1 AA: keyboard, labels, focus, contrast; an axe check for every page state in unit tests and in the end-to-end run.
- An injected clock for anything that depends on time; store time zone for "today".
- Optimistic concurrency wherever the server supports it (lead, opportunity, task, appointment and customer profile changes): a stale
  change shows "Someone else changed this record after you opened it" with
  Reload, and keeps what the person typed.
- Nothing about a person in a URL: pages are addressed by record id only. No customer data in logs, the console or error reports.
- Words: the dealer's voice, "store" not "rooftop", no em dashes, dates like 18 Dec 2026, times like 8:00 AM. Words live in words modules.
- Public repository: made-up people, `example.com` addresses and 555 numbers in tests, fixtures, mockups and pictures.
- No module names that differ only by letter case.

## 9. Testing and evidence

- Server: tests for every new query's scoping (a record outside the person's stores is never returned), permissions, paging, the
  "waiting for a reply" rule, and names answering "Name unavailable" when the key cannot be reached. The OpenAPI document and generated
  types are regenerated and checked.
- Web: unit tests with typed fixtures for every page state (loading, empty, error, each refusal, stale change, each permission level), each
  with an axe check.
- End to end, against the running stack: a test dealer with a salesperson and a manager; enter a lead; see it on My day; a text refused
  for no consent (this refusal comes before the quiet-hours check, so it does not depend on the time of day); an email queued and shown
  in the history ("queued" is enough: no provider is called); a call logged; an appointment booked and confirmed; a task completed; the
  manager reassigns the lead and reads the dashboard. The test set-up gives the test store what sending needs (contract, sender address)
  through the staff operations that exist for that.
- Every new screen and its important states get a mockup on the design canvas and an entry in a new "CRM: daily work" group on the
  website's Screens pages, as the screens are built.

## 10. My calls the owner may want to overrule

1. **No phone layout.** Salespeople do work on phones on the lot, but the whole application targets laptop widths today and a second
   layout roughly doubles the screen work. I would do it as its own project once the screens exist.
2. **"Waiting for a reply" without read markers.** A customer counts as waiting while their message is the latest one in the conversation.
   It needs no new stored state and cannot drift, but a reply that needs no answer stays on the list until someone answers or logs a
   call, note or visit. Replies from customers with no open lead go to whoever last wrote to them, otherwise to the store's managers.
3. **Search stays limited** to exact email, exact phone, or the start of a last name or company name.
4. **No sensitive data** on these screens.
5. **Salespeople do not get the store dashboard.** My day is their home; the dashboard stays with `report.read`.
6. **Administrators still land on the administration area**, with a menu link to the CRM.
7. **Staff "view as" does not show the CRM.**
8. **Closing a lead closes its opportunity** with the same reason, in one action on screen.
9. **Tasks ignore the store selector**; a person always sees all their own tasks.

## 11. Left to the builder

- Route names under `/crm`, component and file names, and how the shared workspace is split into components.
- The exact shape and names of the new queries and of the additions to `/api/me`, within section 6.
- Caps and page sizes on My day.
- Which shared components become `src/ui` components and which stay in the feature.
- The order screens are built in, as long as the server groundwork and the shell come first.
- How the plan is cut: one plan, or server groundwork and screens as two.

## 12. As built (20 Dec 2026)

Built by the plan `docs/superpowers/plans/2026-12-18-crm-daily-work.md` (Tasks 1 to 18 and 6A). The owner approved this design on 18 Dec
2026 and the plan on 19 Dec 2026, with 6.11 added on his decision; the status line at the top now points here, and earlier sections
are left as they were written. The dealer guide is `docs/operations/crm-daily-work.md`. Where the build differs from sections 5 to 9, or
decides what they leave open:

### 12.1 Server (section 6)

- **6.5, corrected.** Lead sources have no store in the data model, so `listLeadSources` is dealership-wide (with each source's
  category) and needs `lead.read` at any store, not "for a store". It answers at most 500 sources, ordered by name then id, and sending
  templates at most 200, with no flag saying a list was cut off.
- **6.4 and "with whom".** The people look-up lists the active people who can be given a lead at the store (`lead.write` holders, the same
  rule as assignment). Booking uses the same list, so Service Advisors (who hold `appointment.write` but not `lead.write`) are never
  offered as the person an appointment is with.
- **6.7 and 10.2, changed: a 90-day window.** "Waiting for a reply" covers only conversations whose last message, and the reply itself, are
  within the last 90 days; an older unanswered reply is stale, not waiting. One additive index supports it, in its own migration:
  `crm.Conversation (TenantId, RooftopId, LastMessageAt) INCLUDE (CustomerId, Channel)`. The plan said no schema change; this is the
  one exception, and the query is correct without the index (a production migrator may hold later migrations back). The index is built
  offline (a shared lock on `crm.Conversation` while it builds, so sends and inbound messages wait): apply this migration at a quiet hour
  on a large database. It does not include `IsDeleted` (see 12.5).
- **6.7 made exact.** What counts as an answer: a message a person sent (a failed one does not), or a call, email, text, note or visit a
  person logged at any store, or a lead status-change note; automated messages, task completions and system notes do not. Whose reply it
  is: an open lead decides (its assignee, or nobody while it is unassigned); the last person to send a message from the store only when
  the customer has no open lead there. An owner who is not active is nobody; a BDC agent is never the owner. The push addressee is read
  before the inbound message is written (reading after deadlocked on SQL Server without read-committed snapshot). Only texts and email
  count.
- **6.6 My day.** Each list is capped at 10 with its total; "today" is the selected store's day; tasks are the person's open tasks at
  every store where they hold `lead.read` plus their tasks linked only to a customer, due before the end of that day; cancelled
  appointments are left out. At a store with no time zone, or one the server cannot read, the tasks and appointments lists and `today`
  are null and the other lists still answer. Fourteen database statements per request, pinned by a test.
- **6.3 names.** Rows also carry names on timeline rows and the customer page's lead and opportunity rows. While the key that protects
  names cannot be reached, every person asked for reads "Name unavailable", including on the customer page and the lead, task and
  appointment detail reads, and for up to 10 seconds after the key is back. A message row names its sender only for a conversational
  message a person sent. Each list request during an outage logs one Warning.
- **6.11, built in Task 6A.** The rule applies when routing assigned nobody, the lead was entered by hand (payload format "manual") and the
  person who entered it is eligible at the lead's store (active, `lead.write`); the assignment is then identical to a routed one,
  including the opportunity, the sales-process tasks and the personal push. Service leads are included; duplicates are never assigned.
  Managers no longer get the "lead unassigned" notice for such a lead, because it is not unassigned.
- **The lead-assigned event names who assigned it** (`ActorUserId`, null for webhooks and workers), so a person gets no toast for an
  assignment they made themselves, including a lead they entered that came to them. This reverses the plan's ruling 11 (19 Dec 2026),
  which had accepted "New lead assigned to you" for one's own lead; the owner's rule that such a lead goes to the person who entered it is
  unchanged.
- **"Asked to stop"** records an `OptOut` consent through `recordConsent` (`customer.write`), not the staff opt-out route
  (`lead.write`); the OpenAPI document has 32 CRM operations.
- **The customer page answer** (`Customer360`) sends `Cache-Control: no-store`. It still carries the last four digits of the social
  security number and the sensitive row version; the web strips them on arrival and never renders, logs or keeps them.
- **Other server changes this project made:** a fix for a race in `PeopleFingerprints.TryCreateAsync` (two first writes on a dealership
  with no key yet); the people schema start-up check steps aside only for the build-time OpenAPI generator; the API documents CRM
  operations by a per-endpoint opt-in with declared problem answers (plan Decisions 1 to 5).
- **Local development host.** The AppHost generates a webhook signing key (`webhook-signing-key`, made as `unsubscribe-signing-key` is) and
  gives it to the API, so the end-to-end test can post a signed inbound text. No key value is in any committed file; the API is
  unchanged and still refuses every webhook without a key.

### 12.2 Screens (sections 5 and 7)

- **Landing and menus.** As 5.1; a person who loses administrator rights while in the administration area still goes to Chat with its
  notice. The CRM menu lists My day, Leads, Customers, Tasks, Appointments, Dashboard, then Chat and Administration; chat and
  administration menus gain "CRM".
- **The store choice** is kept in `sessionStorage` (`dd.crm.store.<userId>`, a store id only), checked against `/api/me`, and forgotten
  whenever a session ends or a new one starts. It is the first use of browser storage in the application.
- **The Dashboard needs `lead.read` and `report.read`** at the selected store, so Office (`report.read` without `lead.read`) gets
  Customers only.
- **Filters never in the address.** Search text, list filters and page numbers are kept in memory only (per store and per person, cleared
  at sign-out), stricter than plan Decision 19. The only exceptions are one-time presets from My day's links (`?status=New&assigned=me`,
  `?due=today`, `?with=me`), read once on arrival and then removed from the address.
- **Unclear outcomes on every write.** A network error or any 5xx answer except a 503 `service-unavailable` says "We could not tell
  whether ..." and reads the record again, because the change may have been saved; 4xx and 429 stay "not saved". The server has no
  idempotency keys.
- **Optimistic concurrency.** "Someone else changed this record after you opened it" with Reload everywhere the server has a version;
  Reload rebuilds the baseline from the fresh row and sends only what the person changed. An appointment's start is one field: if a
  colleague moved it, the dialog resets the day and time and asks again.
- **One silent resend of a lead write (a departure from "never sent again by itself").** The sending job stamps a lead's first response
  a few seconds after the first message is sent, which changes the lead's version with no push, so the next lead change would be
  refused as if a colleague had changed it. After a send the composer reads the acting lead again at 2 and 5 seconds (as well as with
  the history at 10 and 60). And when a lead status change, close, "Mark as converted" or assignment is refused 412, the page reads the
  lead once: if nothing but the first-response stamp and the version changed since the copy the change was made from (status, closed
  state, salesperson, BDC agent, store and every other field the same), it sends the same change once more with the new version and
  says nothing; otherwise, or if that resend is refused too, the usual "Someone else changed this record" banner shows. Never more than
  one resend; an unclear answer to it is said as unclear. The resend still carries If-Match, so nothing anyone saved is overwritten.
- **Time gates on screen only.** "Showed" is offered from the start of the appointment's store day and "No-show" from its start, and both
  are checked again inside an open dialog after every Reload or newer copy. The server has no time rule on either.
- **Not offered though the server allows it:** booking an appointment whose start has passed; assigning a Converted, Bad or Lost lead;
  editing a task (the server has no task update: cancel and add).
- **Closing a lead** is two server writes, the lead's status and then its opportunity (design 5.2 screen 3 and 10.8 say one action). If
  the second fails or the page is left, a banner worked out from the data offers "Close the opportunity".
- **Tasks have no store**, so Complete, Cancel and Reassign are judged by the task's own store as the web works it out (from its lead or
  opportunity, read when the person's permissions differ between candidate stores); customer-only tasks by any store. A manager's "Whose
  tasks" lists the assignable people at every store where they hold `lead.assign` and `lead.read`.
- **Customer pickers** in Book and Add task on the Tasks and Appointments pages use their own `useCustomerPick` (the first 10 matches),
  not the Customers list's `useCustomerSearch`.
- **Consent on screen.** A phone's "Asked not to be called" is shown read only (no control). "Record agreement" is offered only where
  there is no consent row, so it cannot replace an earlier agreement. On New lead, the help line says a spoken agreement recorded there
  replaces an earlier written one (see 12.6). Send stays on for a point with no answer yet (the server decides) and off at once for an
  opted-out or bounced one; another opted-out point of the same channel is named, not blocked, as consent is per number or address.
- **Typed email is escaped by the web** (line breaks become `<br>`) because the server sends email as HTML and encodes only merge
  values; History shows outbound email as plain text. Removing the escaping must go with a server fix.
- **New lead** has no customer picker (`createLead` takes no customer id); a duplicate outcome opens the new duplicate's page; make and
  model are capped at 100 characters on screen.
- **Lead page.** A Details tab, its dates on the lead's store's clock like the rest of the page; with `lead.read` but no `customer.read`
  it shows the lead's facts and controls but no workspace and no Close. The assign dialog always sends both the salesperson and the BDC
  agent. Assigning a lead reads its opportunity again (the server moves it with the lead).
- **Appointments.** Mine or Everyone for every `lead.read` holder (Everyone first for `lead.assign`); cancelled appointments listed,
  muted; past appointments in the workspace on request, the newest 100.
- **Dashboard.** No time zone is decided from `/api/me` before any read; rates with nothing to divide are said in words; no totals row;
  not live (Refresh, a re-read on return after five minutes); the status line keeps its height while figures are shown.
- **Toasts** show only inside the CRM area, 6 seconds, held while hovered or focused; one toast per record and type per 60 seconds; a
  push for a store the person cannot see is dropped.

### 12.3 End-to-end test (section 9)

`e2e/crm-daily-work.spec.ts` (16 tests, serial, one test dealer) runs against the local stack: staff create the dealer and give its store
an email and a text sender; its administrator invites a salesperson, a sales manager and an office person. The manager enters a lead,
which comes to them (6.11) with no toast for them (checked once the personal "lead assigned" push, the one the toast acts on, has reached
them), and assigns it to the salesperson, whose open page gets the toast; the salesperson's
text is refused for consent, then sent after recording agreement (or refused for quiet hours, by the store's clock), an email is queued,
a signed inbound text raises "A customer replied", a call is logged, tasks are added and one completed, an appointment is booked,
confirmed and marked showed; the manager reassigns, closes the lead and reads the dashboard; the office person sees Customers only.
Axe runs at 1280 and 1024 px on the main page states the journey visits, including the dialogs it fills, My day with each kind of row,
the salesperson's two toasts and the pages they open, the customer page and History with messages not sent, the consent
refusal, the manager's Leads, Tasks, closed lead and dashboard, and "Page not found". Not on every state: for example not on the
dashboard after "Last 7 days", nor on the quiet-hours refusal, which has never run. The production-build spec checks the CRM under the
API's Content Security Policy. What it leaves out:

- No message reaches a provider, not even a stand-in: a test dealer's channels are never live, so the worker holds every send as "Not
  sent" with the store's line, and that is what the test asserts.
- The store selector (one store per test dealer; it is unit-tested).
- The quiet-hours branch of the text step and the "book tomorrow" branch of the appointment step have never run: every run was inside
  the store's texting hours and before the last 30 minutes of its day.
- Reschedule, cancel and no-show, the duplicate lead, the "Nobody" filter and an opted-out number on New lead are covered by unit tests
  only.
- Chromium only.

Answered by reading the code: an email the sending gate holds as "Not sent" does not record a lead's first response; only a message
settled as Sent does.

### 12.4 Not verified

Real Twilio and SendGrid; Azure SQL Database (including whether read-committed snapshot is on); a live Key Vault and whether the
production key provider turns every outage into the "Name unavailable" path; more than one API instance; a real screen reader (including
native date and time inputs and the dashboard's progress bars); colour contrast in a real browser beyond the axe runs; the store selector
end to end; a send reaching a provider; the quiet-hours and last-30-minutes branches of the end-to-end test; phones; browsers other than
Chromium (Firefox, Safari and Edge not tried); Windows and macOS; ICU on the deployed runtime; My day on a daylight-saving change day end
to end, and runs at a month's end; the cost of My day's waiting query at a busy store; a row removed by a push while a dialog is open on
it; focus after dialogs close in a real browser (tested in jsdom); the audit row naming the person for a self-entered lead; how often
the production-build test that moves through the customer page's tabs by keyboard fails by chance (it failed once on focus timing and
was fixed; its rate over many runs is not known); the first-response stamp of a real send and how soon it lands (the one silent resend
of 12.2 is tested against the fake server only).

Checked since an earlier list: the personal "lead assigned" push for a lead a manager entered reaches them on the real stack (the
end-to-end test waits for that frame before checking that no toast showed).

### 12.5 Known gaps left on the server

Stated on screen where a dealer meets them; none is promised.

- **Sending:** no idempotency key on send, `createLead`, logging, adding a task or booking (a retry after an unclear outcome can do it
  twice; a repeated lead within 72 hours is usually marked Duplicate); a free-text email body is treated as HTML; History cannot say which
  store or number a message used; no push for delivery states, lead status changes, outbound messages, logged activities or task changes.
- **Consent:** a refused consent on a new lead is not reported (only a note in the server's English); what the customer was told is kept
  only in the lead's raw payload.
- **Leads:** `createLead` takes no customer id (a typo makes a new customer, flagged as a possible duplicate); make or model over 100
  characters answers 500, and there is no year range; no source, type or person filter on `listLeads`; a typed source name creates a
  dealership-wide source; the postal code is accepted and dropped; no unassign, reopen or "take this lead"; closing a lead and its
  opportunity is not one operation; the BDC agent's name is not sent; status-change notes are in the server's English; assigning a
  closed lead is allowed.
- **Tasks:** no store on a task; no task update; one person's tasks at a time (no store-wide list); no type or due-from filter; completed
  tasks ordered by due date; a person who left cannot be picked, nor their tasks listed or reassigned; reassigning to the current person
  only changes the version.
- **Appointments:** no status or type filter; no time rule on Showed and No-show; Service Advisors cannot be an appointment's person, nor
  book from the customer page (no `lead.read`); nothing tells the customer when an appointment is cancelled or moved.
- **Dashboard:** a store with no time zone answers a bare 500; close rate can exceed 100%; show rate counts cancelled and future
  appointments; "within the response time" uses today's target; Lost misses a lead closed without its opportunity; By source leaves out
  sales from other sources' earlier leads; a person's leads follow the current holder; By person names "" for a person not in the
  directory.
- **Names and people:** the same first-key race as above remains in `PeopleDirectory.FindByAddressAsync` (cannot happen while tenant
  creation makes the key first); a Workers stop in the middle of a transaction logs an Error-level EF entry, and work committed on the
  stopping token is redelivered; showroom board and campaign preview build customer names by their own rules; BDC, owner and timeline
  activity person ids carry no name; a custom role with `lead.read` but no `customer.read` would see customer names on lead, task and
  appointment rows and in every My day list (dealers cannot edit roles today); permissions are cached for 60 seconds, so a person whose `lead.write` was just removed can still enter a lead,
  which then stays unassigned.
- **Reply ownership:** an active person who lost `lead.write` at the store still owns replies; a BDC agent never owns one and gets no
  toast; a lead where a person is only the BDC agent is not on their My day; without read-committed snapshot, inbound messages at one
  store may wait on each other; My day reads every waiting reply at the store (90 days) and filters by owner in memory, and sorts the
  store's whole set of New leads; the waiting query repeats a per-customer maximum.
- **Privacy:** the customer page answer carries the last four digits of the social security number to every `customer.read` holder's
  browser; every dealership user's browser receives the ids (no names or text) of CRM events at stores they cannot see, and the client
  drops them; `/api` answers other than the customer page carry no `Cache-Control: no-store`.
- **Customers:** duplicates can be created (the server flags a possible duplicate afterwards); businesses sort under their contact's last
  name; the search text travels in the API query string (the API logs route templates only).
- **Data and server housekeeping:** the `crm.Conversation` index added for "waiting for a reply" does not include `IsDeleted`, so each
  conversation in the 90-day window costs a lookup (the answer is right; a follow-up migration with the next server work can add it);
  the new endpoints' problem texts say "rooftop" ("The rooftop was not found."), as every older CRM endpoint does (no screen shows the
  server's own wording); some server tests take "now" from the real clock (offsets of hours or days, no assertion near a boundary).
- **Contract:** list status filters are typed as plain strings in the OpenAPI document; lead sources past 500 and templates past 200 are
  cut off silently; names may read "Name unavailable" for up to 10 seconds after the key returns.

### 12.6 Waiting for the owner

- **A spoken agreement recorded on New lead replaces a written one.** It is saved as a new verbal opt-in that becomes the number's latest
  consent, and automated and marketing texts need the latest to be written, so they stop until the customer agrees in writing again. The
  screen says so. Asked 20 Dec 2026; not answered yet.
- Told to the owner during the build or in the final report, with no decision recorded (each is stated where the section named says):
  - duplicates can be created (12.5 Customers), and a check before saving for an exact email or phone match is about half a day's work
    if he wants it;
  - no idempotency keys (12.5 Sending);
  - typed email treated as HTML, escaped by the web (12.2, 12.5 Sending);
  - no per-store push group: every user's browser gets the ids of CRM events at stores they cannot see (12.5 Privacy);
  - the last four digits of the social security number in the customer page answer (12.1, 12.5 Privacy);
  - no store-wide `no-store` on `/api` answers other than the customer page, recommended before dealers use the screens on shared
    computers (12.5 Privacy);
  - whether the plain-words list of known gaps in 12.5, privacy gaps included, belongs in this public repository;
  - Service leads are included in 6.11, and managers are no longer told about a self-entered lead that routing gave to nobody (12.1);
  - the 90-day window for "waiting for a reply", which changes 10.2 (12.1);
  - the store choice in `sessionStorage`, the application's first use of browser storage (12.2);
  - another opted-out number or address of the same channel is named, not blocked (12.2 Consent on screen);
  - an appointment whose start has passed cannot be booked on screen, though the server allows it (12.2);
  - closing a lead is two server writes, and assigning a Converted, Bad or Lost lead is not offered though the server allows it (12.2);
  - a typo on New lead makes a second customer, flagged as a possible duplicate (12.5 Leads);
  - no list of everyone's tasks, no task type or due-from filter, no appointment status filter (12.5 Tasks, Appointments);
  - what each dashboard figure really counts, including a close rate that can exceed 100% (12.5 Dashboard);
  - a BDC agent's My day is empty of leads where they are only the BDC agent (12.5 Reply ownership);
  - one silent resend of a lead write when only the first-response stamp changed (12.2);
  - read-committed snapshot to be confirmed on the production database before the first deployment, and the new index applied at a
    quiet hour (12.1, 12.4).

### 12.7 Known gaps left in the web app and its tests

None of these sends or creates anything twice, shows one store's data in another, or gets round a consent rule.

- **Access:** a person who loses CRM access during a visit is taken out of the area with no notice.
- **Pickers:** a person picker whose default value differs from the listed id only in letter case selects nothing; while the people
  list loads or fails, a person already on a task or appointment reads "(no longer available)" in Add task and Reschedule (Assign and
  Reassign wait with a spinner instead).
- **Workspace:** appointments at stores the person cannot read are left out of the customer's list with no word; the Log dialog is held
  by the Log buttons, which would vanish with it if the acting lead closed while it was open and the person had no `customer.write` (no
  built-in role is like that); with no recipient chosen by hand, the composer's recipient follows the customer's primary number or address
  when a re-read changes it; text typed while a send is in flight is cleared when it succeeds; a send, a new lead or a new customer that
  fails after the person left the page is said nowhere; an unclear-outcome line in a dialog (Log, Add task, Book) points at a list
  behind the dialog.
- **Area:** after a reconnect every CRM query on screen is read again, the dashboard included, so after a hub restart every open browser
  reads its heaviest query within seconds; a failed re-check of `/api/me` replaces the whole area with the "unavailable" page (from a
  dialog, what was typed is lost); there is no error boundary (none on main either), so a page that fails to render blanks the app.
- **Build and look:** the main JavaScript chunk is over 500 kB; a stray border around the Type choice in the profile dialog.
- **Tests:** the exact chat menu of a non-administrator is no longer asserted end to end (unit tests cover it); three `crmProblems`
  cases only check that a message passes through unchanged; the fake server is more lenient than the server in places no test relies
  on: no 403 for a person without `customer.read` or `customer.write` on the customer and timeline reads, no merge-field or template
  store check on a send's subject, a booking or Showed does not move the opportunity, any 10 or 11 digit number is accepted, and paging
  details (a page below 1, the template cap, the task sort's tie-break).
