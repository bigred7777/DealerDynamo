# CRM showroom: return visits, one open visit per customer, and safe retries

Date: 25 Dec 2026. Status: approved by the owner on 25 Dec 2026 and built; see section 9. Builds on `2026-12-23-crm-showroom-design.md` (pull request #56), section 12.5 and 12.7.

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
Each visit gains "Hand to the next person up" for a manager, and "Take this customer myself" for a salesperson who may. Each opens a dialog that
names the customer, their salesperson and, for the first, who is next up; only the dialog's own button does it (changed on 25 Dec 2026, see 9.2).
Since 30 Dec 2026 the list offers only the first: "Take this customer myself" is in the walk-in dialog alone (see 9).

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

## 9. As built (25 Dec 2026)

Built by the plan `docs/superpowers/plans/2026-12-25-crm-return-visits.md` (Tasks 1 to 5) on `feat/crm-return-visits`. Tasks 1 to 4 were
reviewed one by one, and the findings that needed code were fixed in a later task. Earlier sections are left as they were written, except
4.2, 4.5 and 5.4, which were corrected before or during the build, and 5.3, after the final review. The dealer guide is
`docs/operations/crm-showroom.md`.

**The final review** was on 25 Dec 2026: the server and data in one part, the web application, its tests and what the public repository may hold in
another, and the last task's own review. It found nothing Critical and two things Important, both in the web application. One wave of fixes
followed, without any change of the server's behaviour:

- **Handing over or taking a visit in the list asks first.** This reverses the choice of one press made during the build. A second press, a held key
  or a row that moved up could hand over the wrong visit, or the same one several times, and nothing can undo it.
- **In the walk-in dialog "Hand to the next person up" has its place from the start** and waits, so no button moves when it opens.
- **A write of the Showroom that is not answered within 30 seconds** counts as unclear. Before, one that was never answered held up every other
  save at the store until the page was loaded again.
- Smaller: a changed walk-in after an unclear try says at once to check who is here; a retry whose visit has ended since says so; the note to the
  earlier salesperson names the store for a person with more than one; lead and reply notes do not repeat when the clock was set back; two
  unreliable unit tests (9.3), one missing test and one missing end-to-end case; and the documents, this section included.

**These fixes were themselves reviewed once more** on 25 Dec 2026. Nothing Critical or Important was found, and one small follow-up came of it: the
button that confirms ignores a click that is part of a double click, whose first click opened the dialog; and a press on another row, which no
person can make behind the dialog, opens a dialog of its own. The rest of what it found is recorded in 9.4 and 9.5.

**Decided by the owner on 30 Dec 2026:**

- **"Take this customer myself" is offered only in the walk-in dialog**, when somebody tries to log a customer who is in the showroom already,
  also from "Log a showroom visit" on the customer and lead pages. It was removed from the open visits, for everybody. There a manager still has
  "Hand to the next person up", which asks first. The server is unchanged.
- **BDC agents may take a visit.** Anyone with `lead.write` at the store who can take customers there may, as it was built.

### 9.1 Server (section 4)

- **The order in a walk-in's transaction:** the store's queue lock; the retry key; the checks of the ids named; the customer; the opportunity; the open
  visits (refuse or end); the salesperson; the writes. The opportunity is locked before the visits, as everywhere else. That the customer is
  here is therefore said before "nobody is available".
- **4.1.** A typed person is not compared on a replay: the page makes a new key when anything changes. A deleted visit's key is still used
  (409 `conflict`), and a key of zeros only is a 400. A replay names the visit's salesperson as it is now.
- **4.2.** The new visit keeps the reason the greeter chose; the server does not turn it into a be-back.
- **4.3.** Any open visit from today refuses, and then nothing is ended, also when there are older ones. The newest one's id is reported.
- **4.4.** The one-minute window counts only calls to the visit's present salesperson, so after a handover the new one can be told at once. A
  call by the visit's own salesperson, or for a visit with none, sends nothing and answers `called: false`. An ended visit is 409
  `visit-already-ended`. `called: true` means that the call was sent, not that it was seen.
- **4.5.** The opportunity follows the visit by the rule of a lead's assignment: when nobody or the earlier salesperson owns it, and never once it is
  Sold or Lost. "Me" on a visit that is the caller's already changes nothing.
- **The two notes on the customer's history** store ids, not names, because the database holds no person's name in plain form; the names are filled in
  when they are read. They have no author, or a note would count as an answer to the customer's last message.
- **The two reads of a store's open visits name their index in a hint.** SQL Server judged them by the average dealership, so one with a long
  history could have all of it read, one of the two reads under the queue lock. `IX_ShowroomVisit_Open` is required since then.
- When a visit ends, `visit_ended` is now sent before `upqueue.changed`. Nothing depends on the order.

### 9.2 Screens, and where they differ from section 5

- **5.3 was written for a menu on each visit.** There is no menu: a manager has a button under each visit.
- **A visit left open since an earlier day has no handover button**, only End visit: that customer has most likely gone.
- **The button in the list only opens a dialog that asks** (there were two until 30 Dec 2026), so the "one press" of section 2 is given up there. What it sends
  names the visit and the salesperson it shows, however the rows move meanwhile. When the visit ends or gets somebody else, it says so and can only
  be closed. After it closes, and when a visit leaves the list, the focus goes to the list's heading, never to a button of another visit. In the
  walk-in dialog nothing asks again: it is about one customer already.
- "Hand to the next person up" in the list needs `lead.assign` and `lead.write` at the store.
- One's own visit offers only "Show the visit" in the dialog, and only End visit in the list.
- **The dialog also stops before anything is sent**, when the open visits on screen say that a chosen customer has been here since earlier today. The
  server is the judge.
- **The two minutes** count from the first time that salesperson was told, in the page's memory: they go on when the dialog is closed, and start again
  after a reload. A handover forgets them. 5.1 waits "without the visit being opened by them": the page cannot know that, and counts time only.
- **The handover in the dialog is also open at once** when the salesperson cannot take customers any more. While the queue cannot be read it is not:
  they are told first. Until it opens, the button is there and waits, and the words say what for.
- **The toast of 5.2 has no date** when the list on screen did not hold the earlier visit: "Their earlier visit was still open and has been ended."
- **"Tell first" is a rule of the page only.** The server does not check that the salesperson was called before a handover.
- **The retry key (5.4) as built:** a new key on every opening of the dialog and for anything that is sent differently, not only the person. The key of
  each try with an unclear outcome is kept while the dialog is open, by what was sent, and goes with it when the same is sent again.
- **One save at a time at a store** covers changes of the queue, walk-ins, End visit, telling and handing over, also across a store switch and back. A
  dialog whose button waits for one says "Another change at this store is still being saved."
- **Each of these saves has 30 seconds to be answered**, and is then said to be unclear. The page waits 10 more seconds for the list it reads again
  before it says that it could not read it. The server may still do the work after that; the page then shows it with the next read.
- **"You're up"** comes for a start, a call and a handover. A call or handover raises it again after it was closed; the same one within 30 seconds is a
  repeat. It goes when the visit ends or is handed on. After a handover it is checked against the list, in case the push came late.
- **After "Tell" the page reads the open visits before it says who was told**, because the server calls whoever has the visit now. When that is no
  longer the person on screen, it says that the visit changed.
- **The note to the earlier salesperson names the customer**, unlike the other notes that come by a push. The push carries ids only; the names come
  from the open visits, which the page may read.
- A person who lost the store during a handover is told that "A customer's visit was handed over.", and no name.

### 9.3 Checks of record

On 25 Dec 2026, each on a clean tree. The server at e343d4a, the last commit that changes it: build 0 warnings; Crm part A 545 passed, part B
801 passed and 2 skipped (live provider tests); Platform part A 519 passed and 3 skipped (they check a web build, and
none was there), part B 578 passed and 1 skipped (a live key vault). The Data tests last ran in Task 1 (372 passed); only comments changed in that project since. The web at 16e0d4a: API types up to date,
type check, lint, 5,205 unit tests, build. End to end at 16e0d4a: the whole set 74 passed, the production-build project 7 passed.

After the final review's fixes, which changed the web application, its tests and one comment in the server's code, the web and end-to-end checks ran
again, and no server test: at 75f0126 the solution's build with 0 warnings, API types up to date, type check, lint, 5,236 unit tests and the web
build; end to end the whole set 75 passed and the production-build project 7 passed. After the follow-up, at 401c0a5: API types up to date, type
check, lint, 5,242 unit tests and the web build, and the showroom's end-to-end file alone (its 16 tests and the sign-in before them passed).

Two older unit tests had failed now and then: `At_the_store_s_midnight_the_check_is_for_the_new_day` timed out in two part runs, and
`Losing_the_store_on_Leads_moves_focus_to_the_heading_when_it_had_been_in_what_went` failed once. The probable causes are in the tests: the first
ran a whole dialog on fake timers that move in small real steps, against a limit of 5 seconds; the second looked at the focus at once, while the
page moves it a moment later. Both tests are corrected. By reading, the product is not at fault. The failures were not seen again, so
the causes are not proven. The showroom tests' shared wait was also corrected: it could end before the page had asked for anything.

**End to end.** `e2e/crm-showroom.spec.ts` gained five tests (16 now), in the pages of a manager and two salespeople, with the real broker and live
connection: a salesperson who greets a customer who is here is stopped and tells their salesperson, in whose own page "You're up" appears, while a
second call within the minute sends nothing; a manager hands the visit to the next person up and both salespeople are told; the customer typed as
new, under another name and with the same email, is stopped by the server's own refusal; the other salesperson takes the visit back (from the list
at first, and since 30 Dec 2026 from the walk-in dialog, while the list offers it to nobody), and the customer's history names everybody; a walk-in for a person with a name only, whose first answer is
dropped, is one visit when it is sent again, with the same key. They were written after the code they test, so none was seen to fail first.

Not end to end, and covered as said: **a return on a later day** (section 6 asks for it; the stack cannot move a store's day): server and unit
tests. **"Hand to the next person up" opening after two minutes**: unit tests only; the browser test checks that the button waits and that the page
says when it will work. **A write that is never answered**: unit tests only.

### 9.4 Not verified

- Azure SQL Database: the index hint and the new migration never ran there, nor is it known how long its index takes to build on a large table. Run the
  two reads of a store's open visits once on a staging Azure SQL database before go-live.
- The server under `READ_COMMITTED_SNAPSHOT`: the tests of requests at the same moment ran with it off, and production must have it on. By reading the
  rules hold: each read that decides begins after the store's queue lock.
- The plan of the retry key's lookup, which also runs under the queue lock.
- The day rule on a day the clocks change, and for an open visit dated in the future; and a handover at the same moment as a walk-in that picks the
  same next person. No test covers them; by reading they are right.
- Whether the two unit tests of 9.3 failed for the causes given there.
- A connection that really hangs, and rows that move or a double click under a real pointer.
- The browser's own time limit: every test in the repository puts a stand-in for `AbortSignal.timeout`, so none runs the real one through `fetch`. The
  second review did so once, in a test that was not kept, and it worked.
- Two walk-ins or handovers at the same instant from two browsers; the server tests do overlap them.
- A store with no time zone, or a store's midnight, in a browser.
- A screen reader; browsers other than Chromium; more than one API instance.
- Whether the broker really repeats or reorders pushes.

### 9.5 Known gaps

- **A customer can still be logged twice** when the server cannot find them. It finds a customer who was chosen, or a typed person by email, or by phone
  and last name together. A chosen customer is never logged twice on one day, whatever the order of presses, retries and browsers. The ways that are left:

  | Way | Why |
  |---|---|
  | Typed as new with no email and no phone | Nothing to match. The page warns when the name is that of somebody here. |
  | Typed with another email or phone than the one on file | No match. |
  | Typed with the right phone, and no last name or one spelt differently | A phone alone never matches. |
  | Typed with an email or phone that several customers share | The server makes a new customer, marked as a possible duplicate. |
  | An unclear try, then the dialog is closed and the person typed again | Closing forgets the retry key. |
  | An unclear try, then something is changed in the open dialog | What is sent is another walk-in, with its own key. The page says to check who is here first. |
  | An unclear try, then a reload, or the session ends and the greeter signs in again | The key is gone, and nothing is said to whoever signs in. |
  | Two greeters, or two tabs, type the same unknown person at the same moment | Each has a key of its own. |
  | The customer's record exists twice, and each is chosen once | There is no merging of customers. |

  A customer may also have one open visit at each of two stores of a dealership: the rule is for one store.
- **Nothing checks at start-up that the database's schema is current.** With people-encryption rollout step (d) pending, the migrator holds back
  `ShowroomOpenVisitIndex` and `ShowroomVisitClientKey` and still exits 0, and this build then answers 500 on every read and write of the Showroom.
- **The sentence of a call's note must not change without its reader** (`VisitNotes`, and the call window in `ShowroomService`): the server finds the
  calls of the last minute by the end of the stored text.
- **The stop before anything is sent goes by the browser's clock.** On a device whose clock is a day behind, it stops a return that the server would
  log. End the open visit, or take it.
- **A handover's push that comes late** makes the page forget that the present salesperson was told, so the two minutes start again.
- **"Next up" in the dialog that asks is outside its live region.** When somebody else becomes next up while it is open, the words change but a screen
  reader does not announce it. They are read with the button that confirms.
- **While the read of the antiforgery token itself hangs**, each save still lets go of the store after its 30 seconds, but the next one waits for the same
  read and ends the same way. It can happen to the first save of a session on a dead connection.
- **On a narrow screen the walk-in dialog's buttons can still move up** at the two-minute mark: the sentence with the time takes two lines there, and "Next
  up" takes one. The page is made for laptop widths, where both take one.
- **The same retry key sent at two stores twice within one request's time** ends in a 500. Sent again, it gets its answer.
- **A handover that moves the opportunity to another owner sends no event for that.** Screens read it again because of the handover's own event.
- **Handovers have no limit** like the call's minute: somebody with `lead.write` can hand a visit to and fro, with a note and two pushes each time.
- **The API document gives in words only** the three fields of the 409 `customer-already-in-showroom`, and that a retry's answer is a 201 too.
- **A call or a handover reaches only somebody who is in the CRM area and connected.** It is not repeated later. After a reconnect the lists are
  right and an outdated "You're up" goes, but none is raised.
- **More than 200 open visits at a store:** the dialog's stop does not notice that an old visit has ended. Changing a field, or opening the dialog again,
  is the way on.
- **`customerCreated` on a replay** is worked out from the rows, and wrong for a customer whose lead source is named exactly "Showroom". It only words
  a toast.
- **A role with `lead.assign` and without `lead.write`** cannot hand over (403). No built-in role has the one without the other.
- **A store open past midnight** cannot hand over a visit from before midnight in the list; it must be ended.
- **A handover sent twice** answers 409 `conflict` the second time, and the page reads the list again.
- A reason or salesperson the greeter chose by hand stays when they choose another customer, as before.
- The read that locks a customer's open visits has no test of its plan. It names dealership, store and customer.
- `noemail@dealer.com` remains in `tests/DealerPlatform.Crm.Tests/Contacts/CustomerMatcherTests.cs` from earlier work, to be replaced in a later change.

### 9.6 For the owner

- The two questions of section 8 were answered with the approval of 25 Dec 2026: two minutes, and tell first.
- **A check at start-up that the schema is current** would close the rollout gap of 9.5 for good. It is a later change.
- A salesperson in Chat, in Administration or offline is never told of a call or a handover.
- **People-encryption rollout step (d) comes before this build**, or it fails with "Invalid column name 'ClientKey'": see the go-live checklist in
  `docs/operations/crm-intake.md`.
- **The two unreliable unit tests** of 9.3 are corrected for their probable causes, which nobody has seen happen.
