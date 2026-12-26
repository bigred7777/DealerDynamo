/**
 * The words of the CRM area (CRM daily work design 5), in the dealer's voice: "store", never "rooftop"; no em dashes; dates such as
 * "18 Dec 2026" and times such as "8:00 AM" come from `crmTime.ts`. No sentence here holds a customer's name, number, address or
 * message text: rows put the customer's name in on their own.
 */
/** "1 minute", "3 minutes". */
const count = (n: number, unit: string) => `${String(n)} ${unit}${n === 1 ? "" : "s"}`;

export const crmWords = {
  area: "CRM",
  yourDealership: "Your dealership",
  signedInAs: "Signed in as",
  menu: {
    myDay: "My day",
    leads: "Leads",
    customers: "Customers",
    tasks: "Tasks",
    appointments: "Appointments",
    showroom: "Showroom",
    dashboard: "Dashboard",
    administration: "Administration",
    crmEntry: "CRM",
  },
  store: {
    label: "Store",
    zoneLine: (zone: string) => `Times are in ${zone}, the store's time zone.`,
    zoneLineOf: (zone: string, store: string) => `Times are in ${zone}, the time zone of ${store}.`,
    noZoneLine: "This store has no time zone set. Times are in your own time zone.",
    lost: "You no longer have access to the store you were working in.",
    nowShowing: (store: string) => `Showing ${store}.`,
  },
  /** Live updates (design 5.4; showroom design 5.6): the three toasts. Never a customer's name, number or message text. */
  live: {
    leadAssigned: "New lead assigned to you",
    openLead: "Open the lead",
    customerReplied: "A customer replied",
    openCustomer: "Open the customer",
    youAreUp: "You're up: a customer is waiting in the showroom.",
    openShowroom: "Open the showroom",
    /**
     * To the earlier salesperson of a visit. The names come from the open visits, never from a push; undefined: not known. `store`: for
     * somebody who has more than one.
     */
    handedAway: (customer: string | undefined, name: string | undefined, store: string | undefined) =>
      `${store === undefined ? "" : `${store}: `}${customer ?? "A customer"}'s visit was handed to ${name ?? "somebody else"}.`,
  },
  problems: {
    forbidden: "You no longer have access to this.",
    notFound: "This record is not available. It may belong to a store you cannot see.",
    busy: "DealerDynamo is busy. Try again in a minute.",
    unknown: "Something went wrong. Try again.",
  },
  myDay: {
    title: "My day",
    loading: "Loading your day",
    failed: "Your day could not be loaded",
    storeAndDay: (store: string, day: string) => `${store}, ${day}`,
    newLeads: "New leads waiting for you",
    waiting: "Customers waiting for your reply",
    tasks: "Your tasks due today or overdue",
    appointments: "Your appointments today",
    unowned: "Replies nobody owns",
    noNewLeads: "No new leads waiting.",
    noWaiting: "Nobody is waiting for a reply from you.",
    noTasks: "No tasks due today.",
    noAppointments: "No appointments today.",
    noUnowned: "Every reply has an owner.",
    noZone: "This store has no time zone set, so we cannot tell which tasks and appointments are today's.",
    shownOf: (shown: number, total: number) => `${String(shown)} of ${String(total)}`,
    longestFirst: "longest waiting first",
    seeAll: "See all",
    seeAllOf: (list: string) => `See all: ${list}`,
    customerWithNoName: "Customer with no name",
    due: (time: string) => `Due ${time}`,
    overdue: (dateTime: string) => `Overdue: due ${dateTime}`,
    highPriority: "High priority",
    timeRange: (from: string, to: string) => `${from} to ${to}`,
  },
  time: {
    am: "AM",
    pm: "PM",
  },
  /** How long a customer has waited (`waitedFor`). */
  waited: {
    lessThanMinute: "Waiting less than a minute",
    minutes: (n: number) => `Waiting ${count(n, "minute")}`,
    hours: (n: number) => `Waiting ${count(n, "hour")}`,
    days: (n: number) => `Waiting ${count(n, "day")}`,
  },
  channel: { Sms: "Text", Email: "Email" },
  leadType: { Sales: "Sales", Service: "Service", Parts: "Parts", Finance: "Finance" },
  appointmentType: { Sales: "Sales", Service: "Service", Delivery: "Delivery" },
  appointmentStatus: { Scheduled: "Scheduled", Confirmed: "Confirmed", Showed: "Showed", NoShow: "No show", Cancelled: "Cancelled" },
} as const;
