# CRM screens, project 2: the showroom floor

Date: 23 Dec 2026. Status: design, awaiting the owner's approval.

The owner asked to continue with the next CRM project in the agreed order and approved one Showroom page with the up queue beside the
board, manager controls, a "you're up" toast, starting points on the customer and lead pages, and a day picker. Every choice below that the
owner did not state himself is marked "my call".

## 1. Intent

A dealership's showroom has two shared facts that everyone on the floor needs at a glance: whose turn it is to take the next customer who
walks in (the up queue), and who is in the building right now and with whom (the showroom board). The server has kept both since an
earlier plan, with the rules a floor needs: a fair rotation, people who are away are skipped, a salesperson who takes a customer goes to
the bottom, and a visit moves the customer's opportunity forward to Showed. None of it has a screen.

This project gives the greeter, the salespeople and the sales manager one page for the floor, so a walk-in is logged in a few seconds, the
right salesperson is told at once, and nobody is forgotten in the building at closing time. It is the second of four CRM screen projects
(daily work is built; manager set-up and marketing follow).

## 2. Goals, non-goals, anti-goals

### Goals

1. Anyone who works leads at a store can open Showroom and see, live, the up queue in order and the customers in the showroom now.
2. A walk-in is logged from that page in one dialog: an existing customer found by search or a new one with a name and optionally a phone
   or email; fresh, be-back or appointment; the next person up by default, or a named salesperson.
3. The salesperson who gets the customer is told on whatever CRM page they have open ("You're up"), unless they logged it themselves.
4. A visit is ended with an outcome, by the salesperson or anyone who works leads at the store. A visit left open on an earlier day is
   still shown and can still be ended.
5. A salesperson manages their own place: join, leave, away, back. A manager can move people up and down and remove someone.
6. The customer page and the lead page can start a walk-in for that customer.
7. A manager can look at the visits of an earlier day.
8. The screens follow the web app's existing rules without exception (section 8), and every screen and important state has a mockup on
   the design canvas and an entry on the website's Screens pages in a new group "CRM: showroom".

### Non-goals (this project)

- A wall display for a showroom television, and any layout for phones or tablets.
- Showroom figures on the store dashboard (visits, time in store, closing ratio by up type).
- A greeter role. Roles and what they may do belong to project 3; until then logging a walk-in needs `lead.write`.
- Changing a visit after it is logged (another salesperson, another up type, another customer), deleting a visit, or reopening one.
- Changing the rotation rules (who goes to the bottom when, how away works). The server's rules are shown, not changed.
- Putting someone else into the queue, or marking someone else away. A person joins and steps away themselves; a manager can only reorder
  and remove.
- Marking an appointment as showed from the walk-in dialog in the same write (see section 10, call 4).

### Anti-goals (a failure even if it works)

- A walk-in logged twice because the outcome of the first try was unclear and the screen offered a blind retry.
- A customer's name, phone number or email in a URL, a log line, the browser console, an error report, a push message or browser storage.
- A control shown to someone who may not use it, answering 403 when pressed.
- One store's queue or visitors shown under another store after the store is switched.
- A queue order on screen that differs from the server's without saying so (a stale order acted on silently).
- Weakening any existing guarantee: store scoping (a store outside the person's stores is "not found"), the queue's fairness rules, the
  customer-matching rule for new customers.

## 3. Constraints (found in the code, 23 Dec 2026)

1. The showroom operations exist under `/api/showroom` and are tested, but none is in the OpenAPI document, and the web client is typed
   from that document.
2. `GET /api/showroom/{store}/board?date=` lists the visits that **arrived** on one store-local day (default today), newest first. A visit
   that arrived yesterday and was never ended is on no "today" board, so today nobody would see it or end it, and its salesperson would
   stay "with a customer" in the queue.
3. The board needs the store's time zone to know its day. A store with no time zone makes the board fail with a server error, as the
   dashboard API still does (project 1 only stopped the web from calling it). There is no problem type for "no time zone" yet.
4. `crm.showroom.visit_started` carries the visit, the store and the salesperson, but not who logged it. As with lead assignment in
   project 1, the screen cannot tell "someone gave you a customer" from "you logged your own".
5. Showroom and queue events are already delivered to browsers (ids only), to every signed-in user of the dealership, and the web client
   drops them today. There is no personal push for a visit (the personal push of project 1 exists only for lead assignment). (The missing
   per-store group is a known gap from project 1 and is not changed here.)
6. Queue changes answer with the whole queue. Reordering must list exactly the current members; a list whose membership no longer
   matches is refused with 400. But a list with the right members in an **old order** is accepted: a walk-in that sent its taker to the
   bottom a second earlier would be silently undone by a manager's reorder made from the old screen.
7. Logging a walk-in with no salesperson named and nobody available is refused: 409 `no-salesperson-available`. A named salesperson must
   be active and hold `lead.write` at the store, and need not be in the queue; if they are in it, they go to the bottom like anyone else.
   An unnamed walk-in goes to the first member who is Available **and** still active with `lead.write` at the store; members who are not
   are skipped, and the queue answer does not say which members those are.
8. A new customer typed in the dialog is matched first by the existing customer-matching rule: the same email, or the same phone together
   with the same last name, reuses the existing customer; a phone alone never matches; an ambiguous match creates a new customer flagged
   as a possible duplicate. The answer says which customer the visit was logged for, but not whether it was a new or an existing one.
   The server accepts a second open visit for a customer who already has one at the store.
9. Ending a visit takes an outcome of 1 to 200 characters of free text. A visit that has already ended answers 409
   `visit-already-ended`. Visits have no version for optimistic concurrency and no update operation.
10. Board rows carry the customer's and the salesperson's names (read once per board). The queue carries display names. A name that
    cannot be decrypted reads "Name unavailable"; a key outage answers 503.
11. Permissions as seeded: salespeople and BDC agents hold `lead.read` and `lead.write`; managers also hold `lead.assign`.
12. Logging a walk-in has no idempotency key, like the other CRM writes (known gap).

## 4. Approaches considered

**A. One Showroom page: the queue beside the board (chosen by the owner).** Greeter, salespeople and manager look at the same thing.
Logging a walk-in and ending a visit are dialogs on the page.

**B. Two pages, Up queue and Showroom board.** Each is simpler, but the greeter flips between them to see who is next and who is on the
floor. Rejected.

**C. Fold it into My day.** No new menu entry, but My day is personal and the showroom is a shared view of the store. Rejected.

Within A, two further choices (both my call):

- **Open visits come from their own query, not from the day's board.** "In the showroom now" lists every visit at the store that has not
  ended, whatever day it arrived. It needs no time zone, so it works at a store that has none, and it closes the overnight gap in
  constraint 2. The day's board then only supplies the visits that have left. The alternative, widening the board's answer, would change
  an existing contract and still fail without a time zone.
- **Reordering by buttons, not by dragging, through a new "move one person" operation.** Move up and Move down on each row each ask the
  server to move that person past the neighbour the screen showed; when the queue has changed so that they are no longer neighbours
  the server refuses and the screen reloads, so a press made from an out-of-date screen can never undo someone else's change
  (constraint 6). The existing whole-order operation stays as it is and is not used
  by the screens. Dragging needs a second, keyboard-accessible way anyway, and a queue of a dozen people does not need it.

## 5. What gets built

### 5.1 Where it lives

A new entry **Showroom** in the CRM menu, after Appointments, at `/crm/showroom`, shown to people with `lead.read` at the selected store.
It follows the store selector like Leads and the dashboard. The page is guarded the same way as the other CRM pages (direct visits
included).

### 5.2 The Showroom page

```
Showroom   Harbor Motors, Wed 23 Dec 2026                      [Log a walk-in]
┌ Up queue ────────────────────┐ ┌ In the showroom now (2) ───────────────────┐
│ 1  Morgan Example  Available │ │ Pat Sample    Fresh       Riley   2:10 PM  │
│ 2  Avery Fictional Away      │ │ 35 minutes                    [End visit]  │
│ 3  Riley Example   With a    │ │ Lee Sample    Appointment Morgan  Tue 22 Dec│
│                    customer  │ │ since yesterday               [End visit]  │
│ Next up: Morgan Example      │ ├ Left on  [ 23 Dec 2026 ]  (5) ─────────────┤
│ [Join the queue] [Step away] │ │ Sam Sample    Be-back  Morgan  1:05 PM to  │
│ Manager: [Up] [Down] [Remove]│ │ 1:50 PM   Left without buying              │
└──────────────────────────────┘ └────────────────────────────────────────────┘
```

**Up queue panel.**
- Members in server order with position, name and status in words: "Available", "With a customer", "Away". Status is never colour alone.
- "Next up: {name}" names the member the server says an unnamed walk-in would go to (section 6). With nobody: "Nobody is available. A
  walk-in needs a named salesperson." A member who can no longer take customers at the store (disabled, or no longer working leads here)
  reads "Cannot take customers here" and is skipped; a manager can remove them.
- For the signed-in person with `lead.write` at the store, exactly the actions that apply: not a member: **Join the queue**; a member:
  **Leave the queue**, and **Step away** or **I'm back**.
- For a manager (`lead.assign`): **Move up** and **Move down** on each row (not shown at the ends) and **Remove** with a confirmation
  that names the person. After a move, focus stays on the same person's button in the new place and the change is announced.
- Empty: "Nobody is in the up queue." with Join when the person may.
- A change that is refused because the queue moved meanwhile (409 already in or not in the queue or on a move, 404 on move or remove) shows "The queue
  changed. It has been reloaded." and the fresh queue; nothing is resent by itself.

**In the showroom now.** Every open visit at the store, oldest first (the person waiting longest on top): customer name (a link to the
customer page for people with `customer.read`, plain text otherwise), up type, salesperson, arrival time, and how long ago in words from
the injected clock. A visit that arrived on an earlier day shows its date and "since yesterday" or "since {date}", so it stands out.
**End visit** for people with `lead.write`. Empty: "Nobody is in the showroom."

**Left on {day}.** The visits that arrived on the chosen store day and have ended, newest first: customer, up type, salesperson, arrival
and departure times, time in store, outcome. The day field defaults to the store's today, refuses days after today, and is the only
filter; it is kept in the area's memory for the store and person, never in the address or storage. A store with no time zone shows, in
this section only, "This store has no time zone set, so the list of earlier visits cannot be worked out. DealerDynamo sets it: contact
DealerDynamo support." The queue and "In the showroom now" still work, and no board request is made.

**Loading, errors.** Each of the three parts loads and fails on its own with Try again. A key outage (503) says the names cannot be read
right now. Losing access re-reads `/api/me` and the guard takes over.

### 5.3 Log a walk-in (dialog)

Opened from the page, or from a customer or lead page with the customer already chosen.

1. **Customer.** "Find a customer" (the picker from project 1: exact email, exact phone, or start of a last name or company) or
   "New customer": first name, last name (one of the two required, 100 characters each), phone and email (optional, checked as the
   customer forms check them). A help line under New customer: "If this person is already a customer (same email, or same phone and last
   name), the visit is logged for them." A customer who already has an open visit at this store cannot be logged again from the screen:
   the dialog says "{Name} is already in the showroom with {person} since 2:10 PM." with a link to that row (section 10, call 8).
2. **Why they are here.** Fresh, Be-back, Appointment (radio buttons, Fresh preselected). When the chosen customer has a **Sales**
   appointment at this store today that is Scheduled or Confirmed (service and delivery appointments are not walk-ins for the sales
   floor and give no hint), the dialog says "{Name} has an appointment today at 2:00 PM with {person}." and
   preselects Appointment and that salesperson; the person can change both. People without `appointment` read access through `lead.read`
   do not exist here (the appointments list needs `lead.read`, which this page already requires).
3. **Salesperson.** "Next up: {name}" (default; disabled with the explanation above when nobody is available) or "Someone else" with the
   person picker limited to people who can work leads at the store.
4. **Opportunity.** Not asked. The server joins the customer's newest open opportunity at the store or opens one. (My call: asking a
   greeter to choose an opportunity is noise; the rare customer with two open opportunities gets the newest.)

On success: the dialog closes, the page shows the visit, and a toast says "Walk-in logged for {salesperson}." (see the end of 5.5 for
the matched-customer case).

Refusals in plain words: nobody available (offer "Someone else"); the named person can no longer take customers here; the customer no
longer exists; fields. One save at a time. An unclear outcome (the project 1 rule: any 5xx except a 503 of type service-unavailable, and
network failures) says "We could not tell whether the walk-in was logged." re-reads the open visits, and keeps the dialog and what was
typed so the person can look before trying again; it never resends by itself.

### 5.4 End visit (dialog)

Names the customer and salesperson. **Outcome**: quick choices that fill the text ("Sold", "Left a deposit", "Will come back",
"Left without buying", "Went to finance", my call on the list) and a free-text field (required, 200 characters, with a counter). Saving
ends the visit. `visit-already-ended` says "Someone already ended this visit." and reloads. Unclear outcomes as above. After saving, focus
goes to the "In the showroom now" heading.

### 5.5 Starting points elsewhere

- Customer page and lead page: **Log a showroom visit** among the page actions, for people with `lead.write` at the acting store (the
  lead's own store on a lead page, the selected store on a customer page). It opens the same dialog with the customer fixed. When the
  customer already has an open visit at that store the button reads "In the showroom now" and links to the Showroom page instead.
- The customer history already shows visits (the server writes a Visit activity when a walk-in is logged); nothing changes there.

The server answers whether the typed customer was new or an existing one (section 6), so the toast after a new-customer walk-in says
either "Walk-in logged for {salesperson}." or adds "An existing customer was used: {name}." It does not guess from names.

### 5.6 Live updates

- `crm.upqueue.changed` for the store on screen re-reads the queue. `crm.showroom.visit_started` and `visit_ended` re-read the open
  visits, the day's list when it shows today, and the queue. Events for other stores are ignored. A push never closes a dialog or discards
  what is being typed; a visit that ends under an open End visit dialog shows the "already ended" line when Save is pressed or at once
  (builder's choice), never a silent close.
- **"You're up" toast**, on any CRM page: when the server's personal push says a visit was started with the signed-in person as
  salesperson (a new personal push, section 6) and they did not log it themselves: "You're up: a customer is waiting in the showroom." with a link to the Showroom page for that store. No customer name in the
  push or the toast (the push carries ids only; the name is on the page). It follows the project 1 toast rules (queue, no duplicates, no
  toast for one's own action, cleared when the person changes).
- A reconnect re-reads the page's three queries.

## 6. Server work this project includes

All additive; no rule of the queue or the visit log changes.

1. **Document the showroom operations** in the OpenAPI document with operation ids, request, response and problem shapes (the ten
   existing routes plus the two below), under the same test that pins the documented CRM operations. Regenerate the web client types.
2. **Open visits query**: `GET /api/showroom/{store}/open-visits` (`lead.read`; a store outside the person's stores is 404): every visit
   at the store with no departure, with the same row shape as the board. Capped at the 200 **newest** (so today's customers are never the
   ones cut), answered oldest first, with a flag when more exist; the page then says "Only the 200 most recent open visits are shown."
   Needs no time zone.
3. **The board at a store with no time zone** answers 409 with a new problem type `no-time-zone`, not a server error. The web does not
   call it in that case, but a direct call must not be a 500. (The dashboard's same gap stays as recorded in project 1.)
4. **Who logged it, and telling the salesperson**: `ShowroomVisitStartedEvent` gains the acting user's id (null when no person acted),
   set from the signed-in person, exactly as `LeadAssignedEvent` did in project 1; old messages without the field still read. The
   realtime handler also sends the visit's salesperson a personal push (ids only: visit, store, actor), as it does for an assigned lead.
5. **Move one person**: `POST /api/showroom/{store}/up-queue/move {userId, direction: "up" | "down", passingUserId}` (`lead.assign`; 404
   for a non-member). `passingUserId` is the neighbour the screen showed in that direction: the move happens only when that person is
   still the member's neighbour there now; otherwise nothing changes and the answer is 409 `conflict` ("The queue changed."), so a press
   made from an out-of-date screen can neither undo a walk-in nor jump someone unseen (found in the Task 1 review, 24 Dec). Same
   locking, event and answer as the other queue changes.
6. **Who is next**: each queue entry gains `canTakeCustomers` (active and holding `lead.write` at the store, the rule the walk-in uses),
   so the screen names the same person the server would pick. Additive.
7. **New or existing customer**: the walk-in answer gains `customerCreated` (false when a typed customer matched an existing one).
   Additive.
8. **Tests** for each: scoping, permissions, the cap and order, the event field and personal push, the no-zone answer, a move against a
   queue that changed, the two new answer fields, names answering "Name unavailable".

Not included (recorded as known gaps if still true at the end): an idempotency key on logging a walk-in; a server rule against a second
open visit for one customer (the screen prevents it, a race between two greeters does not); versions on visits; a per-store push group.

## 7. Permissions on screen

| Capability | Needs (at the selected store) |
|---|---|
| See Showroom: the queue, who is in the showroom, earlier days | lead.read |
| Log a walk-in, end a visit | lead.write |
| Join, leave, step away, come back (oneself) | lead.write |
| Move people in the queue, remove someone | lead.assign |
| Customer names as links | customer.read |

Controls are shown from the permission codes in `/api/me`. The server stays the authority: a control shown and then refused gets the
standard "You no longer have access to this" answer. Customer names on the board reach people with `lead.read` who lack `customer.read`,
as on lead rows (design 6.3 of project 1); no built-in role is in that position.

## 8. Rules the screens follow (existing, binding)

Everything in section 8 of the daily work design applies unchanged: typed client, `readApi` and `useAppMutation`, realtime only through the
realtime module, strict content security policy, tokens-only colours, own `src/ui` components, WCAG 2.1 AA with an axe check per state, the
injected clock and store time, words modules, "store" not "rooftop", no em dashes, dates like 23 Dec 2026 and times like 8:00 AM, made-up
people and `example.com` and 555 numbers everywhere, nothing about a person in a URL, log or storage.

And the rules project 1 established while it was built:

- Every write: one save at a time; unclear outcomes say so and re-read; nothing is resent by itself.
- Never the native `disabled` attribute on a control that can hold focus; focus is never left on the page body after a write, a reload or a
  row disappearing.
- Dialogs are held at page level and survive their row leaving the list.
- Cache keys carry the store; a store or person change resets page state and memories.
- A record is judged by its own store, never the selected one (the lead page's button uses the lead's store).

## 9. Testing and evidence

- Server: the tests in section 6.8; the documented-operations test covers the showroom routes; generated types checked.
- Web: unit tests with typed fixtures for every state of the page and both dialogs (loading, empty, each refusal, unclear outcome, each
  permission level, no time zone, an overnight visit, the queue moving under a manager's reorder), each with an axe check; the fake server
  keeps the queue's real rules (taker to the bottom, away skipped, reorder must match) so tests cannot pass against a kinder fake.
- End to end on the local stack: a manager and two salespeople at a test store. Both salespeople join; the manager moves one up; the
  greeter (the manager) logs a walk-in for a new customer with nobody named: the first salesperson's open page shows "You're up" and the
  manager's does not; the queue shows that salesperson with a customer at the bottom; the visit is ended with an outcome and appears under
  Left today; the salesperson is available again; a walk-in started from a customer page; a salesperson without `lead.assign` sees no
  manager controls. Accessibility checks at each visited state.
- Mockups on the design canvas and entries on the website's Screens pages (group "CRM: showroom") for: the page with a full floor, the
  empty page, the manager's view, the no-time-zone state, an overnight visit, Log a walk-in (find, new customer, appointment hint, nobody
  available), End visit, the "You're up" toast, and the customer page with the new button.

## 10. My calls the owner may want to overrule

1. **Anyone who works leads at the store can end any visit there**, not only its salesperson or a manager. The server allows it, and a
   visit must not be stuck because its salesperson went home.
2. **Nobody but the person themselves can join or step away.** A manager who wants someone out removes them. Adding "put Riley in the
   queue" needs a server change and a rule about consent to being queued; it can come with project 3.
3. **An unnamed walk-in with nobody available is refused**, as the server does, with the way out on screen (name someone). The
   alternative, logging a visit with no salesperson, would need a server change and leaves a customer with nobody.
4. **The appointment is not marked as showed by the walk-in.** The dialog points at today's appointment and preselects it, and the visit
   moves the opportunity to Showed, but the appointment's own status stays for its salesperson to set on the Appointments page (two
   writes in one button was a source of trouble in project 1). The dashboard's show rate therefore still depends on that second step.
5. **Outcome is free text with quick choices**, as the server stores it. Fixed outcome codes for reporting are a server change for the
   project that adds showroom figures to the dashboard.
6. **Open visits from earlier days are shown until someone ends them.** No automatic closing at midnight: an automatic outcome would be a
   guess, and the row standing out is what gets it cleaned up.
7. **No opportunity question in the dialog** (section 5.3).
8. **One open visit per customer per store, enforced on the screen only.** Logging the same person twice is almost always a mistake (two
   greeters, or a retry). The cost: a customer whose earlier visit was never ended must have it ended first, which is the clean-up call 6
   wants anyway.
9. **The walk-in log is for the sales floor.** A customer arriving for a service or delivery appointment gets no hint, and logging them
   would open or advance a sales opportunity, as the server does for any visit. A service drive belongs with the DMS.
10. **A new server operation for moving one person in the queue**, because the existing whole-order operation can silently undo a change
    made a moment earlier (section 4).

## 11. Left to the builder

- Component and file names, how the page is split, and whether the walk-in is a dialog or a side panel inside the page.
- The exact shape of the open-visits answer and the no-zone problem type, within section 6.
- Refresh intervals behind the live updates (a slow poll as a safety net is allowed), and how "minutes ago" is kept current.
- How the plan is cut and the order of tasks, as long as the server work and the documented operations come first.
