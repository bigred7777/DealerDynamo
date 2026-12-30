# The showroom: a guide for greeters, salespeople and managers

This guide is for the people who run a store's showroom floor in DealerDynamo: whoever greets the customers who walk in, the salespeople
who take them, and the sales manager. It explains the Showroom page: whose turn it is (the up queue), who is in the showroom now and with
whom, logging a walk-in, ending a visit, and looking back at an earlier day. It says plainly what the page refuses and why, and what is not
here yet. Every example in this guide is made up.

Leads, customers, tasks and appointments are in [Your CRM: a guide for salespeople and managers](crm-daily-work.md).

If something here does not work as described, email DealerDynamo support at support@dealerdynamo.com.

---

## Who can use it, and where it is

"Showroom" is in the CRM menu, after "Appointments". You have it when you work leads at the store chosen under "Store": Salesperson, BDC
Agent, Sales Manager, General Manager and administrators do (see "What each role can do" at the end). There is no role for a greeter only
yet: a person who logs walk-ins needs one of those roles, given by your administrator.

The page shows one store at a time, the one you chose. A page you may not use is not in your menu, and opening it by its address says "Page
not found". If an administrator changes your roles while you have the page open, a button you press may answer "You no longer have access to
this.", and nothing is changed.

---

## The page at a glance

The line under the heading names the store and its day, for example "Harbor Motors, 23 Dec 2026". There are three parts:

- **"Up queue"**: whose turn it is to take the next customer, in order.
- **"In the showroom now"**: every customer whose visit has not been ended, the one who has been here longest first.
- **"Left on 23 Dec 2026"**: the visits of one day that have ended.

"Log a walk-in" is at the top of the page. Times are on the store's clock.

The page follows what other people do by itself, within seconds as a rule. If one part cannot be loaded, the others still work, and that
part has "Try again".

---

## The up queue

Each person has a number, their name (yours says "(you)") and their status:

| It says | It means |
|---|---|
| "Available" | They can take the next customer. |
| "With a customer" | They have a visit at this store that has not been ended. |
| "Away" | They stepped away. They keep their place and are passed over. |
| "Cannot take customers here" | They no longer work leads at this store, or their account is off. They are passed over until a manager removes them. |

Under the list, "Next up: Morgan Example" names the person a walk-in goes to when nobody is named: the first one in the queue who is
Available and can take customers here. When there is nobody, it says "Nobody is available. A walk-in needs a named salesperson." An empty
queue says "Nobody is in the up queue."

**Your own place.** Only you can put yourself in the queue or step away.

- "Join the queue" puts you at the bottom. If you still have a customer in the showroom, you start as "With a customer".
- "Step away" marks you Away. "I'm back" makes you Available again, or "With a customer" if a visit of yours is still open. Your place does
  not change.
- "Leave the queue" takes you out. If you join again, you start at the bottom.

**How places change.** Whoever is given a customer becomes "With a customer" and goes to the bottom, also when they were named and it was
not their turn. Only somebody who takes a colleague's customer themselves keeps their place. When their visit is ended, or somebody else gets
it, they are Available again and keep the place they have then. Three things to know:

- Someone who is Away can still be named for a customer. They then read "With a customer", and are Available when the visit ends.
- If you step away while a customer is with you, you stay Away when the visit ends. Press "I'm back".
- With two customers in the showroom, you stay "With a customer" until both visits are ended.

---

## For managers: changing the queue

People who assign leads at the store (sales managers and general managers) also see, on each person:

- "Move up" and "Move down": one place at a time. The button is not there where nobody is above or below. The page then says, for example,
  "Morgan Example is now number 1 in the queue."
- "Remove": it asks first, "Remove Riley Example from the queue?", and says "They can join again themselves."

You cannot put someone else into the queue or mark them away: people do that themselves.

**"The queue changed. It has been reloaded."** Somebody else changed the queue just before you pressed, for example because a walk-in was
logged. Nothing you pressed was done, so nobody's change is undone from an old screen. Look at the queue as it is now, and press again if
you still want to.

---

## Logging a walk-in

Press "Log a walk-in" as soon as you have greeted the customer.

1. **"Customer".**
   - "Find a customer": search under "Find the customer" by a full email address, a full phone number, or the first letters of a last name
     or company name, and choose them from the list. "Choose another customer" goes back.
   - "New customer": a first or a last name is enough. Phone and email are optional, but help you find them next time. "If this person is
     already a customer (same email, or same phone and last name), the visit is logged for them." A phone number alone never matches.
2. **"Why they are here":** "Fresh", "Be-back" (they have been here before) or "Appointment". If the customer you found has a sales
   appointment at the store today, the page says so, for example "Jamie Sample has an appointment today at 2:00 PM with Riley Example.", and
   chooses Appointment, and that salesperson if they can take customers at this store. You can change both. Service and delivery
   appointments are not mentioned.
3. **"Salesperson":** "Next up: Morgan Example", or "Someone else" and then a name under "Who is with the customer". The list holds the
   people who can take customers at this store, in the queue or not.
4. Press "Log walk-in".

The page says "Walk-in logged for Morgan Example." If the person you typed was a customer already, it adds, for example, "An existing
customer was used: Pat Sample."

**What it does.** The customer is listed under "In the showroom now", the salesperson goes to the bottom of the queue and is told (see
"You're up"), and the visit is in the customer's history. The customer's newest open opportunity at the store moves forward to Showed; if
there is none, one is opened. If the customer was waiting for a reply from the store, the visit counts as the answer, as a logged visit does.

**An appointment is not marked for you.** Logging the walk-in does not change the appointment. Mark it "Showed" on the Appointments page, or
the dashboard's show rate counts it as not showed.

**The walk-in log is for the sales floor.** Do not log a customer who came for service or a delivery: it would open or move a sales
opportunity.

### When the page stops you, and why

| The page says | Why | What to do |
|---|---|---|
| "Enter a first or last name." | A new customer needs a name. | Type one of the two. |
| "Nobody is available. A walk-in needs a named salesperson." | Nobody in the queue is Available. A customer is never logged with nobody. | Choose who takes them under "Who is with the customer". |
| "This person can no longer take customers here. Choose someone else." | Their role or account changed a moment ago. | Choose another person. |
| "Riley Example has been with this customer since 2:10 PM." | This customer is in the showroom already. | See "The customer is in the showroom already" below. |
| "This customer is no longer in DealerDynamo. Choose another." | The customer was removed. | Search again, or type a new customer. |
| "You no longer have access to this." | Your role at this store changed. | Ask your administrator. |

"Someone named Pat Sample is in the showroom already. Check before you log this walk-in." does not stop you: two people can have the same
name. Look at the list first.

### The customer is in the showroom already

Two people can greet the same customer. While a customer has an open visit from today at the store, nobody can log a second one there (once it is
ended, a customer who returns the same day is logged again as usual): the page
stops before the walk-in is logged, or when you press "Log walk-in", and says who has them, for example "Riley Example has been with this
customer since 2:10 PM." It then offers what you may do:

- **"Tell Riley Example the customer is waiting"** sends that salesperson "You're up" again. The page then says "Riley Example was told at
  3:05 PM." Within a minute of that nothing more is sent: if somebody else has just told them, it says "Riley Example was already told in the
  last minute." That they were told does not mean that they saw it (see "You're up").
- **"Hand to the next person up"** gives the visit to the first person in the queue who is Available, other than the one who has it. The page
  names them: "Next up: Morgan Example". They go to the bottom of the queue, as with a walk-in. Managers can press it at once. For everybody else
  the button is in its place but does not work yet, and the page says why: "Tell Riley Example first. Two minutes later you can hand the customer
  to the next person up." Once they were told it says when: "You can hand the customer to the next person up at 3:07 PM." It works at once when
  there is nobody to wait for: the visit has no salesperson, or theirs is Away, not in the queue, or cannot take customers here.
- **"Take this customer myself"** gives the visit to you, without waiting. You become "With a customer" and keep your place in the queue.
  Everybody who can take customers at the store has it: salespeople, BDC agents and managers. This is the only place to take a colleague's
  customer yourself: the list "In the showroom now" does not offer it.
- **"Show the visit"** takes you to it on the Showroom page. If the visit is your own, this is all there is: "You have been with this customer
  since 2:10 PM."

After a handover the page says "Jordan Sample's visit is now with Morgan Example." The salesperson who had the visit is told, and so is the next
person up when it goes to them. The customer's history says who was asked to come back, and by whom, and from whom to whom the visit was handed.

If the visit ends while you look at it, the page says "The visit has ended. You can log the walk-in now."

If it ended a moment before you pressed, the page says the same. If somebody else handed it over a moment before you pressed, it says "The visit
changed." and "The list was read again. Check who has the customer before you try again." Nothing you pressed was done.

### The customer comes back on another day

Log the walk-in as usual: every return is a visit of its own, so the customer has a history of visits. If nobody ended their visit of an
earlier day, it is ended at that moment, with the outcome "Ended when the customer came back.", and the page adds, for example, "Their visit of
22 Dec 2026 was still open and has been ended." Its salesperson is free again if that was their only customer. A visit that began before midnight
is one of an earlier day, also when the store is still open.

At a store with no time zone nobody can tell the day, so any open visit of the customer stops the walk-in. End it first.

### When a customer can still be logged twice

A customer you **typed as new** is recognized by the same email, or by the same phone and last name. Somebody typed with neither, or with
another number, is a new customer to DealerDynamo and gets a visit of their own. The page then only warns you when the name is that of somebody who
is here. So search first, and if you see the same customer twice under "In the showroom now", end one of the two visits and say why in the
outcome.

---

## From a customer's or a lead's page

"Log a showroom visit" is at the top of a customer's page and of a lead's page. It opens the same form with the customer filled in. On a
customer's page the visit is at the store you chose; on a lead's page it is at the lead's own store.

While the customer has been in that store's showroom since earlier today, the page says "In the showroom now" instead. Press it to go to the Showroom page. From a lead
at another of your stores, this also changes your chosen store to that one.

**It is not the same as "Log a visit".** That older button, on the History tab, writes a line in the history and nothing else: the customer is
not listed in the showroom, the queue does not move and nobody is told. It says so: "This only adds to the history." and then which control to use instead. Use it for a visit that
is over and was never logged. For a customer who is here now, use "Log a showroom visit".

---

## "You're up"

When somebody else logs a walk-in for you, hands you a visit, or asks you to come back to your customer, a note appears in the corner of whatever CRM page you have open: "You're up: a customer is waiting
in the showroom." "Open the showroom" takes you to the page, at the store where the customer is.

- It never names the customer. The name is on the Showroom page.
- It stays while you are on CRM pages, until you press "Close" or "Open the showroom", or the visit is ended or handed to somebody else. If you are
  asked again, it comes again. Other notes go by themselves
  after a few seconds.
- It is gone if you open Chat or Administration, or reload the page. At most three "You're up" show at once: a fourth closes the
  oldest. The Showroom page always shows who is waiting.
- You get none for a walk-in you logged yourself or a customer you took yourself.
- It appears only on CRM pages, not in Chat or Administration, and not when DealerDynamo is closed or your connection is down. It is not sent again
  later. The greeter should still look for you.

**When your customer is handed to somebody else,** a note says who has them now, for example "Jordan Sample's visit was handed to Morgan
Example." If you have more than one store, it begins with the store's name. It goes by itself after a few seconds, and it too appears only on CRM pages.

---

## Handing a visit over from the list

Managers do not need to open "Log a walk-in" to give a customer to somebody else: under each colleague's visit from today in "In the
showroom now" they have "Hand to the next person up". To take a colleague's customer yourself, press "Log a walk-in" and find the customer (see
"The customer is in the showroom already" above).

The page asks first, because this cannot be undone: a turn in the queue is used, people are told, and the customer's history says so. The
dialog names the customer and who they are with, for example "Jordan Sample, with Riley Example.", and says who is next up now: "Next up: Morgan
Example", "Nobody else is available to take the customer." or "Who is next up cannot be read right now." Press "Hand over" to do it, or "Cancel".

The salesperson who had the visit is told, and so is the next person up. If the visit gets somebody else while the dialog is
open, or ended just as you pressed, it says "The visit changed."; if it ends while you look at it, "The visit has ended." Nothing was done then:
press "Close" and look at the list.

Your own visit, and one from an earlier day, can only be ended.

---

## Ending a visit

When the customer leaves, press "End visit" beside their name. Anyone who works leads at the store can end any visit, so none stays open
because its salesperson went home.

"Outcome" is required, up to 200 characters. The buttons above it fill it in: "Sold", "Left a deposit", "Will come back", "Left without
buying", "Went to finance". You can change the words. The outcome is a note about the visit: "Sold" there does not mark the lead or the
opportunity as sold.

The page says "Visit ended.", and the visit moves to the list of its day. If it began on another day than the one on screen, the page says
which: "Visit ended. It is listed under 22 Dec 2026, the day it began."

If somebody else ended the visit while you had it open, the page says "Someone already ended this visit." Their outcome stays, and yours is
not saved. A visit that has ended cannot be changed, deleted or opened again.

---

## Visits left open, and earlier days

**A visit nobody ended.** Nothing closes by itself at night. A visit from an earlier day stays at the top of "In the showroom now" with its
date and "since yesterday" or, for example, "since 17 Dec 2026". Only when its customer comes back is it ended for you (see above). Its salesperson stays "With a customer" and is passed over for walk-ins. End
it with an outcome that says what happened. A good habit is to look at this list before closing time.

At most the 200 newest open visits are shown. If there are more, the page says "Only the 200 most recent open visits are shown."

**An earlier day.** Choose a "Day" to see its visits: who came, why, with whom, from when to when, for how long and how it ended. The list
holds "Visits that began on this day and have ended." A customer who came on 22 Dec 2026 and whose visit was ended on 23 Dec 2026 is under
22 Dec 2026. A day that has not come is refused: "Choose a day up to today."

**A store with no time zone.** In place of this list you see "Earlier visits" and "This store has no time zone set, so the list of earlier
visits cannot be worked out. DealerDynamo sets it: contact DealerDynamo support." The queue, the customers in the showroom and logging a
walk-in still work, with times on your own computer's clock, and today's appointments are not checked. DealerDynamo staff set a store's time
zone, not your administrator.

---

## When the page could not tell, or cannot read names

**"We could not tell whether the walk-in was logged."** (or "... the visit was ended.", "... the visit was handed over.", "... the queue was
changed.") The connection dropped, DealerDynamo failed before it answered, or there was no answer within 30 seconds. It may or may not have worked. Nothing is sent again by itself. The page reads the list again
and says whether it could. Look at the list before you try again.

After such a walk-in, leave the dialog open and press "Log walk-in" again. The page says so: "The list was read again. You can press Log walk-in
again: the visit is not logged twice." That is true whether the first try worked or not, as long as you change nothing. If you change something, the page treats it as another walk-in, and says so at once: "Check who is in the
showroom before you log it again." If the first try had worked and that visit has been ended meanwhile, it says "This walk-in was logged earlier,
and that visit has since ended. If the customer is here, log a new walk-in." If you close the dialog, look at the list before you start again.

"Another change at this store is still being saved." means that something you pressed a moment ago has not been answered yet. The button works
again as soon as it has, or once the page has given up waiting.

**"The names in the up queue cannot be read right now."** The service that protects names cannot be reached. "Try again in a few minutes." One
name that cannot be read shows as "Name unavailable". If that lasts, contact DealerDynamo support.

---

## What each role can do

At each store your administrator gives them the role.

| Role | On the Showroom page |
|---|---|
| Salesperson, BDC Agent | See everything on the page, log walk-ins, end visits, tell a visit's salesperson, take a colleague's customer themselves in the walk-in dialog, and join, leave, step away and come back themselves. |
| Sales Manager, General Manager | The same, and hand a visit to the next person up at once, also from the list, and move people up and down and remove them. |
| Administrator | Everything, at every store. |
| Service Advisor, Office, F&I Manager, Parts Counter, Technician | No Showroom page. |

---

## What is not here yet

- A role for greeters who only log walk-ins.
- Putting someone else in the queue, or marking them away.
- Choosing by name who gets a visit that is handed over: it goes to the next person up, or to you.
- Changing the reason or the customer of a visit after it was logged, deleting one, or opening it again.
- Marking today's appointment as showed when you log the walk-in.
- Showroom figures on the store dashboard: visits, time in the store, results by reason.
- A display for a showroom screen, and a layout for phones and tablets: the page is made for laptop widths.
- The Showroom page under DealerDynamo staff's "view as" of your dealership: staff see the administration area only.
