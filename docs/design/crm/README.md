# CRM mockups

Mockups for the CRM area of the dealership app (`/crm`), added screen by screen as the CRM daily work project builds them. Design:
[`docs/superpowers/specs/2026-12-18-crm-daily-work-design.md`](../../superpowers/specs/2026-12-18-crm-daily-work-design.md).

| File | Screen |
|---|---|
| `mockups/MyDay.dc.html` | My day: a salesperson at one store, ten of twelve new leads with See all, waiting customers, an overdue task, appointments |
| `mockups/MyDayEmpty.dc.html` | My day with every list empty |
| `mockups/MyDayManager.dc.html` | My day for a sales manager with two stores: the store selector, Replies nobody owns, and the time-zone line for a viewer in Pacific Time |
| `mockups/MyDayNoTimeZone.dc.html` | My day at a store with no time zone set: tasks and appointments replaced by a note |
| `mockups/MyDayLoading.dc.html` | My day while it loads |
| `mockups/MyDayFailed.dc.html` | My day when it could not be loaded, with Try again |
| `mockups/MyDayToast.dc.html` | My day just after a lead was routed to the salesperson: the "New lead assigned to you" toast with its link, and the lead now in the list |
| `mockups/canvas.json` | Layout of the screens on the design canvas, left to right in the order they were built |

Unlike the earlier mockups, these are taken from the app as built: each artboard is the rendered page (the app's own markup and
stylesheet from the production build), captured with made-up demo data and a fixed clock (18 Dec 2026, 10:00 AM Eastern). The
website's pictures of these screens come from the same run (see `website/README.md`).

These are the source files of a design canvas. They open in a browser as plain pages, without the canvas around them. All dealers,
names, addresses and numbers in them are made up.

They are a reference for layout and wording, not code to build from: the code is in `src/DealerPlatform.Web/src/features/crm`.
