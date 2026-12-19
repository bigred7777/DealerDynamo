# CRM screens, project 1: a salesperson's daily work

Date: 18 Dec 2026. Status: design, awaiting the owner's approval.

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
