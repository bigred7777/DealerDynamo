# CRM mockups

Mockups for the CRM area of the dealership app (`/crm`), added screen by screen as the CRM projects build them. Designs:
[`docs/superpowers/specs/2026-12-18-crm-daily-work-design.md`](../../superpowers/specs/2026-12-18-crm-daily-work-design.md) and, for the
showroom, [`docs/superpowers/specs/2026-12-23-crm-showroom-design.md`](../../superpowers/specs/2026-12-23-crm-showroom-design.md).

| File | Screen |
|---|---|
| `mockups/MyDay.dc.html` | My day: a salesperson at one store, ten of twelve new leads with See all, waiting customers, an overdue task, appointments |
| `mockups/MyDayEmpty.dc.html` | My day with every list empty |
| `mockups/MyDayManager.dc.html` | My day for a sales manager with two stores: the store selector, Replies nobody owns, and the time-zone line for a viewer in Pacific Time |
| `mockups/MyDayNoTimeZone.dc.html` | My day at a store with no time zone set: tasks and appointments replaced by a note |
| `mockups/MyDayLoading.dc.html` | My day while it loads |
| `mockups/MyDayFailed.dc.html` | My day when it could not be loaded, with Try again |
| `mockups/MyDayToast.dc.html` | My day just after a lead was routed to the salesperson: the "New lead assigned to you" toast with its link, and the lead now in the list |
| `mockups/Customers.dc.html` | Customers: the dealership's customers, 25 to a page, with the search explained under its box, the order the list is in, a possible duplicate marked, and the pager |
| `mockups/CustomersNoMatch.dc.html` | Customers after a search that matched nobody, saying how to search |
| `mockups/CustomersEmpty.dc.html` | Customers at a dealership with no customers yet |
| `mockups/NewCustomer.dc.html` | New customer, with the problems found before saving shown on their fields |
| `mockups/CustomerDetails.dc.html` | A customer's page, Details tab: consent in plain words (agreed, asked not to, no answer, asked not to be called), a bounced email, the profile, the lead and opportunity at the person's store, a vehicle and a deal |
| `mockups/CustomerReadOnly.dc.html` | The same customer for a person who may only read customers: the same facts, no controls, no lead or deal sections |
| `mockups/CustomerConsentDialog.dc.html` | Recording that the customer agreed to texts at one of their numbers |
| `mockups/CustomerAskedToStopDialog.dc.html` | Recording that the customer asked to stop email at one of their addresses |
| `mockups/CustomerProfileStale.dc.html` | Editing the profile after someone else changed the customer: what was typed stays, with Reload |
| `mockups/CustomerHistory.dc.html` | A customer's page on its History tab: writing to the customer from the selected store above the conversation and history, newest first (a reply, texts delivered, a call, an email not sent with its reason, a note, the lead's comments) |
| `mockups/ComposerText.dc.html` | Writing a text from one of the store's templates: its words with the customer's details as blanks, filled in when it is sent |
| `mockups/ComposerQuietHours.dc.html` | A text refused for quiet hours: the earliest time it may be sent, in store time, and that nothing was queued; the message is kept |
| `mockups/ComposerNoConsent.dc.html` | A text to a number with no agreement: refused, with Record agreement for a customer who agreed when you spoke |
| `mockups/ComposerOptedOut.dc.html` | A number the customer asked not to be texted at: Send is off and only the customer can start texts again |
| `mockups/ComposerNoSender.dc.html` | A store that cannot send texts yet: only DealerDynamo support can set it up, with the support address |
| `mockups/ComposerNoAccess.dc.html` | A person who may only read leads at the selected store: the history, and why there is no composer |
| `mockups/LogCallDialog.dc.html` | Log a call: who called, the outcome, the length and notes, said to go on the customer's open lead at the store; just now or earlier on the store's clock |
| `mockups/CustomerWork.dc.html` | The Tasks and appointments tab: open tasks soonest due first with one overdue, a salesperson told only their tasks are listed; appointments from today on with their reminder, the past opened, and the actions each allows |
| `mockups/BookAppointment.dc.html` | Book an appointment at the selected store: type, day and start on the store's clock, length, with whom, notes; the reminder the customer gets and the opportunity's new stage said before saving |
| `mockups/BookAppointmentOverlap.dc.html` | A booking that overlaps another appointment for the same person, for a manager: the person named and "Book it anyway" |
| `mockups/CompleteTaskStale.dc.html` | Completing a task someone else changed first: nothing saved, the typed outcome kept, Reload offered |
| `mockups/Lead.dc.html` | A lead's page for its salesperson: status with Mark as converted ("Use when the customer has bought") and Close this lead, the lead's facts on its store's clock (first response after 12 minutes), who has it, the opportunity's stage with Move forward; the customer's workspace beside it, acting for the lead's store |
| `mockups/LeadClose.dc.html` | Closing a lead: Mark as lost or Mark as bad, one reason, and said before saving that its open opportunity is marked lost with the same reason and that it cannot be undone |
| `mockups/LeadCloseHalf.dc.html` | A lead that was closed while its opportunity stayed open (the second change did not go through): said from the data, with Close the opportunity |
| `mockups/LeadAssign.dc.html` | A manager reassigns a lead: salesperson and BDC agent from the store's people, the agent kept, and the open opportunity and tasks said to follow |
| `mockups/LeadReadOnly.dc.html` | A lead at another store than the one selected, where the person may only read leads: its store and time zone said, no status, stage or assign control, no composer |
| `mockups/Leads.dc.html` | The Leads list at the selected store: filters for status, who has the leads and the days they arrived (applied with Show leads), newest first, open leads nobody has answered marked "Not answered yet", "Nobody" for an unassigned lead and "Name unavailable" when a name cannot be read |
| `mockups/LeadsFromMyDay.dc.html` | Leads opened from My day's See all: new and assigned to me, with the line saying it includes leads already answered while My day lists only the ones nobody has answered |
| `mockups/LeadsManagerUnassigned.dc.html` | A sales manager lists the leads nobody has: the Nobody choice (only with lead.assign at the store), said to mean no salesperson yet, duplicates included |
| `mockups/NewLead.dc.html` | New lead for a phone-up: the store, a known source fixing its category, type, the customer (matched by email or phone), the vehicle of interest, trade-in, comments, and the customer's agreement to texts with what they were told, saying that it replaces an earlier written agreement and that an earlier opt-out stays |
| `mockups/NewLeadErrors.dc.html` | New lead with problems found before saving: no source, an email address that is not whole, no phone number for the agreed texts, a year out of range and nothing written about what the customer was told |
| `mockups/Tasks.dc.html` | A salesperson's open tasks across their stores, grouped Overdue, Today and Later on the store's clock, soonest due first: the customer (linked by id), when it is due, its type, Complete and Cancel, and the line "Only your tasks are listed." |
| `mockups/TasksManager.dc.html` | A sales manager lists another salesperson's tasks with Whose tasks: the line says they are that person's tasks at the stores where the manager assigns leads, and their tasks linked only to a customer; Complete, Cancel and Reassign on each |
| `mockups/TaskReassign.dc.html` | Reassigning a task: the people who can be given it at the task's own store, the person who has it chosen at first, and the line that only the task moves |
| `mockups/Appointments.dc.html` | The selected store's appointments for one day (Previous day, the day, Next day, Today; Everyone or Mine): time on the store's clock, customer, type, with whom, status, reminder and notes, the status actions, a cancelled one listed, muted and said to be |
| `mockups/AppointmentsEmpty.dc.html` | A salesperson's own appointments on a day with none: "You have no appointments on 18 Dec 2026." |
| `mockups/Dashboard.dc.html` | The Store dashboard for a sales manager at a busy store, month to date: quick choices and From/To in the store's days, every figure with what it counts (leads, duplicates, first response median and average with hours from an hour up, within the response time and show rate with a bar and their counts, close rate with no bar as it can pass 100%), then By source and By person with notes on what the rows count and why they need not add up to the store's figures |
| `mockups/DashboardEmpty.dc.html` | The dashboard for a day with no leads: every rate said in words ("No leads in these days", "No appointments set", "No responses yet"), never 0%, and both tables saying they are empty |
| `mockups/DashboardNoTimeZone.dc.html` | A store with no time zone: the dashboard says it cannot work out its days and that DealerDynamo sets the time zone, and asks the server nothing |
| `mockups/DashboardBusy.dc.html` | The key that protects people's names cannot be reached (503): "The dashboard cannot be shown right now. Try again in a few minutes." with Try again |
| `mockups/Showroom.dc.html` | Showroom for a salesperson, a full floor: the up queue in order with each person's status in words, who is next up, and Leave the queue and Step away; who is in the showroom now, longest first, each with why they came, with whom, since when, how long, End visit and Take this customer myself; today's ended visits with their times and outcome; and Log a walk-in |
| `mockups/ShowroomManager.dc.html` | The same floor for a sales manager who is not in the queue: Move up and Move down (not past an end) and Remove on each person, and Join the queue; and on each visit from today Hand to the next person up and Take this customer myself |
| `mockups/ShowroomQueueEmpty.dc.html` | An empty floor: nobody in the up queue (with the line that a walk-in then needs a named salesperson, and Join the queue), nobody in the showroom, and no ended visits from today |
| `mockups/ShowroomOvernight.dc.html` | A visit nobody ended yesterday: first in the list, with its date and "since yesterday"; it can only be ended, not handed over |
| `mockups/ShowroomNoTimeZone.dc.html` | A store with no time zone: the queue and who is in the showroom work, on the viewer's clock, and Earlier visits says why it has no list and whom to contact |
| `mockups/ShowroomEndVisit.dc.html` | Ending a visit: who it is, the quick choices with one taken, the outcome it filled in and its count |
| `mockups/ShowroomEarlierDay.dc.html` | The visits of the day before, one of which ended after midnight and so shows the later date |
| `mockups/ShowroomWalkInFind.dc.html` | Log a walk-in, finding the customer: the search with three matches to choose from, why they are here with Fresh chosen, and the salesperson who is next up |
| `mockups/ShowroomWalkInNew.dc.html` | Log a walk-in for a new customer: name, phone and email, and the line that the visit is logged for an existing customer when they are one already |
| `mockups/ShowroomWalkInAppointment.dc.html` | The chosen customer has a Sales appointment today: it says when and with whom, and Appointment and that salesperson are chosen; both can be changed |
| `mockups/ShowroomWalkInNobody.dc.html` | Nobody in the queue is available: Next up cannot be chosen, with the reason, and Someone else is, with a salesperson named |
| `mockups/ShowroomWalkInAlreadyHere.dc.html` | The chosen customer has been in the showroom since earlier today, for a sales manager: who has them and since when, no way to log them again, and what can be done: tell the salesperson, hand the visit to the next person up (named) at once, take it, or show it |
| `mockups/ShowroomWalkInHereSalesperson.dc.html` | The same for a salesperson: tell the customer's salesperson first, or take the customer; Hand to the next person up is in its place and waits, and the page says that they must be told first |
| `mockups/ShowroomWalkInHereTold.dc.html` | The salesperson was told: when, and from when the visit can be handed to the next person up (two minutes after the first time); until then its button waits |
| `mockups/ShowroomWalkInHereHandOver.dc.html` | Two minutes later: Hand to the next person up can be pressed, with who that is |
| `mockups/ShowroomWalkInHereNobody.dc.html` | The customer's open visit has no salesperson: nobody to tell, so it can be handed to the next person up or taken at once |
| `mockups/ShowroomWalkInCameBack.dc.html` | Just after a walk-in was logged for a customer whose visit of the day before nobody had ended: the toast says that it was ended, and the new visit is in the list |
| `mockups/ShowroomYoureUp.dc.html` | My day for a salesperson when somebody else logs a walk-in for them: the "You're up" toast, which names no customer, with its link to the showroom; it stays until it is closed or followed, or the visit ends or is handed to somebody else |
| `mockups/ShowroomHandedOver.dc.html` | The Showroom page of a salesperson whose visit was just handed to somebody else: an ordinary toast says whose customer it was and who has them now, and the list shows it |
| `mockups/ShowroomHandOver.dc.html` | Hand to the next person up in the list, for a manager: the dialog asks first, with the customer, who has them and who is next up; Hand over or Cancel |
| `mockups/ShowroomTake.dc.html` | Take this customer myself in the list, for a salesperson: the dialog asks first, with the customer and who has them; Take this customer or Cancel |
| `mockups/CustomerLogVisit.dc.html` | Log a showroom visit from a customer's page (a lead's page has the same button): the Log a walk-in dialog with the customer given, and no search |
| `mockups/CustomerInShowroom.dc.html` | A customer's page while they are in the showroom (since earlier today): "In the showroom now", a link to the Showroom page, in the button's place |
| `mockups/canvas.json` | Layout of the screens on the design canvas: one row per task, left to right in the order they were built |

Unlike the earlier mockups, these are taken from the app as built: each artboard is the rendered page (the app's own markup and
stylesheet from the production build), captured with made-up demo data and a fixed clock (18 Dec 2026, 10:00 AM Eastern). The
website's pictures of these screens come from the same run (see `website/README.md`).

These are the source files of a design canvas. They open in a browser as plain pages, without the canvas around them. All dealers,
names, addresses and numbers in them are made up.

They are a reference for layout and wording, not code to build from: the code is in `src/DealerPlatform.Web/src/features/crm`.
