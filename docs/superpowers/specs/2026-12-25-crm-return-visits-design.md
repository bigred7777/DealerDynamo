# CRM showroom: return visits, one open visit per customer, and safe retries

Date: 25 Dec 2026. Status: for the owner's approval. Builds on `2026-12-23-crm-showroom-design.md` (pull request #56), section 12.5 and 12.7.

## 1. Why

The showroom page can log one customer twice at one store, and the rules that try to prevent it live only in the browser. The owner's
decisions of 25 Dec 2026:

1. A customer who comes back is always recorded, so that the customer has a history of visits. A return visit is never refused for good.
2. While a customer has an open visit from today at a store, nobody can log a second one there. The person who tries is stopped.
3. The salesperson who has that visit is contacted, so that they can carry on with the sale.
4. If that salesperson cannot be reached, the visit is handed to the next salesperson up. If the person who was stopped is a salesperson,
   they may take the visit themselves.

## 2. Goals, non-goals, anti-goals

**Goals**
- The server, not the browser, guarantees at most one open visit per customer per store.
- Every arrival is in the customer's history; nothing is lost and nothing is invented.
- A walk-in that is sent twice (a retry after an unclear answer) is one visit.
- The salesperson who has the customer is told; a handover is one press and is recorded.
- The browser's "is this the same person" rules that the server now makes unnecessary are deleted.

**Non-goals**
- Reaching a salesperson outside the CRM (text message, email, Chat). "You're up" stays a notice inside the CRM area (12.7 of the showroom
  design); this work does not change that.
- Merging duplicate customers. A person typed as new with no phone and no email by a second greeter is still a second customer.
- Changing "Left on {day}", the two "log a visit" buttons, or any other open question of the showroom work.

**Anti-goals** (a failure even if it works)
- A greeter with a customer in front of them and no way forward.
- A visit ended with an outcome nobody chose.
- A handover that takes somebody's turn in the up queue without saying so.

## 3. Approaches considered

**A. Refuse every second open visit** (the reviewer's first sketch). Simple, but a visit nobody ended yesterday would refuse today's
walk-in, against decision 1.

**B. Always end the open visit and start a new one.** Keeps greeters moving, but two greeters logging the same customer at once make two
visits and take two turns in the queue: the fault this work exists to remove.

**C. By the day of the open visit (chosen).** An open visit from an earlier store day is closed by the system and a new one is recorded.
An open visit from today stops the second walk-in and offers the ways on in section 5. The store's own day decides, by the store's time
zone, as on the showroom board.

## 4. Server rules

All inside the existing walk-in transaction, after the store's queue lock and the customer row lock, before any write. Lock order unchanged.

### 4.1 Retry key
- `POST /api/showroom/visits` accepts an optional `clientKey` (a GUID the browser makes once per try of the dialog).
- New column `crm.ShowroomVisit.ClientKey uniqueidentifier NULL` and a filtered unique index `(TenantId, ClientKey) WHERE ClientKey IS NOT NULL`.
- Looked up first. Found at the same store (and the same customer, when one was named): answer the first visit again, 201 with
  `replayed: true`, no write, no event. Found at another store or for another customer: 409 `conflict`.
- A race of two sends of one key is serialised by the queue lock; the index is the backstop (unique violation: read again).

### 4.2 An open visit from an earlier store day
- The older visit is ended in the same transaction: `DepartedAt` is the moment of the new arrival, `Outcome` is the fixed text
  "Ended when the customer came back." (nobody chose an outcome, and the text says so).
- Its salesperson's queue status is put right as an ordinary end of visit does.
- The new visit is then recorded as usual, with the up type the greeter chose, and takes the next turn in the queue as usual.
- The answer carries `endedEarlierVisitId` so that the page can say what happened.
- A store with no time zone cannot tell the day: treated as today (4.3), the safe side.

### 4.3 An open visit from today
- 409 with a new problem type `customer-already-in-showroom`, carrying the open visit's id, its arrival time and its salesperson's user id
  (ids only; the page already has the names of the store's people).
- Visits that are already double today are left as they are; each can still be ended.

### 4.4 Call the salesperson
- `POST /api/showroom/visits/{visitId}/call`, beside the existing `/visits/{id}/depart` (the visit's own store is judged; permission: the same as logging a walk-in). Raises the personal "You're up" notice
  for the visit's salesperson, with the visit's link. No change to the visit.
- At most one call per visit per minute; a second within the minute answers 200 without sending.
- Recorded as an activity on the customer ("{who} asked {salesperson} to come back to the customer.").

### 4.5 Hand over
- `POST /api/showroom/visits/{visitId}/handover` with `{ to: "next" | "me", expectedSalespersonId }`: the salesperson the caller saw on
  the visit (or null), as the queue's move names its neighbour.
- `"next"`: permission as for logging a walk-in. The visit goes to the next salesperson up who can take customers at the store, exactly as
  a walk-in would choose; that person takes the turn and is told "You're up". Nobody available: 409 `no-salesperson-available`, no change.
- `"me"`: only for a caller who is a salesperson able to take customers at this store (the queue's own eligibility rule). The visit becomes
  theirs; their queue status becomes with a customer; no turn is taken from anyone else.
- In both, the earlier salesperson's queue status is put right, they are told ("{customer}'s visit was handed to {name}."), and the handover
  is recorded as an activity on the customer. A manager (`lead.assign`) may hand over at any time from the open-visits list.
- The visit has another salesperson than the one expected, or has ended: 409 `conflict`, no change.

### 4.6 Schema and rollout
- One additive migration: the column and its index. No backfill. Azure SQL Database-compatible; applied migrations and frozen Sql files
  untouched.
- OpenAPI: two operations added (`callShowroomVisitSalesperson`, `handOverShowroomVisit`); `startShowroomVisit` gains `clientKey`,
  `replayed`, `endedEarlierVisitId` and the new 409.

## 5. Screens

### 5.1 "Log a walk-in" when the customer is here today
The dialog stops and says, for example: "Jordan Sample has been with this customer since 2:10 PM." There is no way to log a second visit.
It offers:
- **Tell Jordan the customer is waiting** (4.4). After it: "Jordan was told at 3:05 PM."
- **Hand to the next person up** (4.5 `next`). Offered at once when the salesperson is away or not in the queue, and otherwise once they have
  been told and two minutes have passed without the visit being opened by them (the page counts from the answer of the call; no new server
  state).
- **Take this customer myself** (4.5 `me`), shown only to a salesperson who can take customers at this store.
- **Show the visit**, as today.
- A visit with no salesperson: "Hand to the next person up" and "Take this customer myself" at once; nothing to tell.

The same stop appears for "Log a showroom visit" on the customer and lead pages.

### 5.2 A customer who came back on a later day
The walk-in saves as usual. The toast adds: "Their visit of 23 Dec 2026 was still open and has been ended."

### 5.3 Open visits
Each visit's menu gains "Hand to the next person up" for a manager, and "Take this customer myself" for a salesperson who may.

### 5.4 Retries
The dialog makes one key when it opens and sends it with every try for the same person; it makes a new key whenever the person changes
(another chosen customer, or any typed field of the person), so that a second person can never be answered with the first one's visit. An unclear answer followed by a second press can no longer make a
second visit, so the question "This is not the same person" and its tick are removed for chosen customers and for typed people who match
by phone or email. What is deleted: `walkInTries.ts`, most of `walkInRules.ts`, their plumbing in `LogWalkInDialog.tsx` and their tests.
What stays: the warning for a person typed as new whose name matches someone already here (the server cannot know they are the same).

### 5.5 Rules that bind as before
Controls follow permissions; one save at a time per store; the outcome of every write is said; focus never on the body; words in the words
modules; "store", not "rooftop"; no customer name in a URL or log; mockups on the design canvas and the website Screens page for every new
or changed state.

## 6. Tests
- Server: each rule of section 4, including two walk-ins at once for one customer, a replay, a replay at another store, the earlier-day
  close at the store's midnight in two time zones, a handover with nobody available, `"me"` by someone who may not, a salesperson other than the one expected.
- Web: each state of 5.1 to 5.4 with the fake server made to follow section 4; accessibility checks per state.
- End to end: a second walk-in for a customer who is here (stopped; told; handed over), a return on a later day, a retried save.

## 7. Left to the builder
The names of the words, the exact layout of the stop inside the dialog, and how the two-minute wait is counted in the page.

## 8. Open for the owner
- The two minutes before "Hand to the next person up" is offered when the salesperson was told and has not come. Shorter or longer?
- Whether a greeter (who is not a manager) may hand over without first telling the salesperson when that salesperson is available. This
  design says no: tell first, then wait.
