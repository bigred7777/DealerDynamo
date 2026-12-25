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
not their turn. When their visit is ended they are Available again and keep the place they have then. Three things to know:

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
| "Jordan Sample is already in the showroom with Riley Example since 2:10 PM." | This customer has a visit that was not ended. | "Show the visit" takes you to it. If it is an old one, end it first, then log the new one. |
| "This customer is no longer in DealerDynamo. Choose another." | The customer was removed. | Search again, or type a new customer. |
| "You no longer have access to this." | Your role at this store changed. | Ask your administrator. |

"Someone named Pat Sample is in the showroom already. Check before you log this walk-in." does not stop you: two people can have the same
name. Look at the list first.

### One customer logged twice

Two visits for one customer cost a salesperson their place in the queue, so the page tries to prevent it. It cannot always do so:

- A customer you **found** by search is checked against the list just before the visit is logged. If they are on it, the page stops you. If
  the list cannot be read at that moment, or more than 200 visits are open and theirs is an older one, the visit can be logged a second time.
- A customer you **typed as new** may turn out to be a customer who is in the showroom already. The visit is logged, and the page then says
  "They already had an open visit: end one of the two."
- Two people who log the same customer at the same moment can both succeed. So, rarely, can a second try after the connection dropped.

So search first, and if you see the same customer twice under "In the showroom now", end one of the two visits and say why in the outcome.

---

## From a customer's or a lead's page

"Log a showroom visit" is at the top of a customer's page and of a lead's page. It opens the same form with the customer filled in. On a
customer's page the visit is at the store you chose; on a lead's page it is at the lead's own store.

While the customer is in that store's showroom, the page says "In the showroom now" instead. Press it to go to the Showroom page. From a lead
at another of your stores, this also changes your chosen store to that one.

**It is not the same as "Log a visit".** That older button, on the History tab, writes a line in the history and nothing else: the customer is
not listed in the showroom, the queue does not move and nobody is told. It says so: "This only adds to the history." and then which control to use instead. Use it for a visit that
is over and was never logged. For a customer who is here now, use "Log a showroom visit".

---

## "You're up"

When somebody else logs a walk-in for you, a note appears in the corner of whatever CRM page you have open: "You're up: a customer is waiting
in the showroom." "Open the showroom" takes you to the page, at the store where the customer is.

- It never names the customer. The name is on the Showroom page.
- It stays while you are on CRM pages, until you press "Close" or "Open the showroom", or the visit is ended. Other notes go by themselves
  after a few seconds.
- It is gone if you open Chat or Administration, or reload the page. At most three notes show at once, so a fourth "You're up" closes the
  oldest. The Showroom page always shows who is waiting.
- You get none for a walk-in you logged yourself.
- It appears only on CRM pages, not in Chat or Administration, and not when DealerDynamo is closed. The greeter should still look for you.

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
date and "since yesterday" or, for example, "since 17 Dec 2026". Its salesperson stays "With a customer" and is passed over for walk-ins. End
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

**"We could not tell whether the walk-in was logged."** (or "... the visit was ended.", "... the queue was changed.") The connection dropped,
or DealerDynamo failed, before it answered. It may or may not have worked. Nothing is sent again by itself. The page reads the list again
and says whether it could. Look at the list before you try again.

After such a walk-in, the page may show a visit and ask you about it: "It may be this visit:". Look closely.

- If that is the customer you were logging, the first try worked: press "Cancel".
- If it is somebody else, tick "This is not the same person" (or "This is a different person with the same name"), then log your customer.

The page may ask again when you log the next customer, until it is clear what became of the first try.

**"The names in the up queue cannot be read right now."** The service that protects names cannot be reached. "Try again in a few minutes." One
name that cannot be read shows as "Name unavailable". If that lasts, contact DealerDynamo support.

---

## What each role can do

At each store your administrator gives them the role.

| Role | On the Showroom page |
|---|---|
| Salesperson, BDC Agent | See everything on the page, log walk-ins, end visits, and join, leave, step away and come back themselves. |
| Sales Manager, General Manager | The same, and move people up and down and remove them. |
| Administrator | Everything, at every store. |
| Service Advisor, Office, F&I Manager, Parts Counter, Technician | No Showroom page. |

---

## What is not here yet

- A role for greeters who only log walk-ins.
- Putting someone else in the queue, or marking them away.
- Changing a visit after it was logged (another salesperson, reason or customer), deleting one, or opening it again.
- Marking today's appointment as showed when you log the walk-in.
- Showroom figures on the store dashboard: visits, time in the store, results by reason.
- A display for a showroom screen, and a layout for phones and tablets: the page is made for laptop widths.
- The Showroom page under DealerDynamo staff's "view as" of your dealership: staff see the administration area only.
