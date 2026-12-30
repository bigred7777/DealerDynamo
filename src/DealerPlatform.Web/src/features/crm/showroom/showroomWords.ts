/** "1 minute", "3 minutes". */
const count = (n: number, unit: string) => `${String(n)} ${unit}${n === 1 ? "" : "s"}`;

/** The answer to a save whose dialog went (another store or page was opened meanwhile): it names its store. */
const elsewhere = (store: string, what: string) => `${store}: ${what}`;

const startWithCapital = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);

/**
 * The Showroom page's words (CRM showroom design 5.2), in the dealer's voice: "store", never "rooftop"; no em dashes; dates come from
 * `crmTime.ts`. The queue's names are the store's own people; a customer's name comes in only from the row it is shown on.
 */
export const showroomWords = {
  title: "Showroom",
  /** Why a dialog's button waits: one save at a time at a store, also one from before the dialog was opened. */
  stillSaving: "Another change at this store is still being saved.",
  queue: {
    heading: "Up queue",
    list: "Up queue, in order",
    loading: "Loading the up queue",
    failed: "The up queue could not be loaded",
    namesTitle: "The names in the up queue cannot be read right now.",
    namesDetail: "Try again in a few minutes.",
    outOfDate: "The up queue could not be read again. It may have changed.",
    tryAgain: "Try again",
    empty: "Nobody is in the up queue.",
    nextUp: (name: string) => `Next up: ${name}`,
    nobodyAvailable: "Nobody is available. A walk-in needs a named salesperson.",
    status: { Available: "Available", WithCustomer: "With a customer", Away: "Away" },
    cannotTake: "Cannot take customers here",
    you: (name: string) => `${name} (you)`,
    // One's own place.
    join: "Join the queue",
    leave: "Leave the queue",
    away: "Step away",
    back: "I'm back",
    // A manager's buttons: the name starts with the words shown (WCAG 2.5.3).
    up: "Move up",
    down: "Move down",
    remove: "Remove",
    of: (action: string, name: string) => `${action}: ${name}`,
  },
  done: {
    joined: (place: number) => `You joined the queue, at number ${String(place)}.`,
    left: "You left the queue.",
    away: "You are marked as away.",
    back: "You are back in the queue.",
    moved: (name: string, place: number) => `${name} is now number ${String(place)} in the queue.`,
    removed: (name: string) => `${name} was removed from the queue.`,
  },
  refused: {
    changed: "The queue changed. It has been reloaded.",
    changedNotRead: "The queue changed, and it could not be read again.",
    unclear: "We could not tell whether the queue was changed.",
    unclearNext: "The queue was read again. Check it before you try again.",
    unclearNotRead: "We could not read the queue again. Check your connection, then reload the page.",
    notChanged: "The queue was not changed.",
    names: "Names cannot be read right now. Try again in a few minutes.",
  },
  removeDialog: {
    title: (name: string) => `Remove ${name} from the queue?`,
    body: "They can join again themselves.",
    cancel: "Cancel",
    remove: "Remove",
  },
  /** What both lists of visits say. */
  visits: {
    count: (n: number) => `(${String(n)})`,
    tryAgain: "Try again",
    namesDetail: "Try again in a few minutes.",
    upType: { Fresh: "Fresh", BeBack: "Be-back", Appointment: "Appointment" },
    withPerson: (name: string) => `With ${name}`,
    withNobody: "No salesperson",
    nameUnavailable: "Name unavailable",
  },
  open: {
    heading: "In the showroom now",
    list: "In the showroom now, longest first",
    loading: "Loading who is in the showroom",
    failed: "Who is in the showroom could not be loaded",
    namesTitle: "The names of the people in the showroom cannot be read right now.",
    outOfDate: "Who is in the showroom could not be read again. It may have changed.",
    empty: "Nobody is in the showroom.",
    more: "Only the 200 most recent open visits are shown.",
    end: "End visit",
    endOf: (customer: string) => `End visit: ${customer}`,
  },
  left: {
    heading: (day: string) => `Left on ${day}`,
    list: (day: string) => `Left on ${day}, newest first`,
    means: "Visits that began on this day and have ended.",
    day: "Day",
    future: "Choose a day up to today.",
    loading: "Loading the visits",
    failed: "The visits of this day could not be loaded",
    namesTitle: "The names on this list cannot be read right now.",
    outOfDate: "The visits of this day could not be read again. They may have changed.",
    empty: "No visits from this day have ended.",
    noZoneHeading: "Earlier visits",
    noZone: "This store has no time zone set, so the list of earlier visits cannot be worked out. DealerDynamo sets it: contact DealerDynamo support.",
  },
  time: {
    lessThanMinute: "less than a minute",
    minutes: (n: number) => count(n, "minute"),
    hours: (n: number) => count(n, "hour"),
    sinceYesterday: "since yesterday",
    since: (day: string) => `since ${day}`,
    range: (from: string, to: string) => `${from} to ${to}`,
  },
  endDialog: {
    title: "End visit",
    who: (customer: string, salesperson: string | undefined) => (salesperson === undefined ? `${customer}, with no salesperson.` : `${customer}, with ${salesperson}.`),
    quick: "Quick choices",
    quickOutcomes: ["Sold", "Left a deposit", "Will come back", "Left without buying", "Went to finance"],
    outcome: "Outcome",
    outcomeMissing: "Say how the visit ended.",
    outcomeTooLong: "Shorten the outcome: at most 200 characters.",
    cancel: "Cancel",
    save: "End visit",
    saved: "Visit ended.",
    savedOnDay: (day: string) => `Visit ended. It is listed under ${day}, the day it began.`,
    alreadyEnded: "Someone already ended this visit.",
    hasEnded: "The visit has ended.",
    hasEndedNext: "We could not tell whether your outcome was the one saved.",
    unclear: "We could not tell whether the visit was ended.",
    unclearNext: "The list was read again and still shows it.",
    unclearNotListed: "The list was read again. Check it before you try again.",
    unclearNotRead: "We could not read the list again. Check your connection before you try again.",
    notEnded: "The visit was not ended.",
    elsewhere,
  },
  /** On a customer's page and a lead's page: starting a visit, or going to the one they are in. */
  fromCustomer: {
    log: "Log a showroom visit",
    here: "In the showroom now",
  },
  walkIn: {
    title: "Log a walk-in",
    cancel: "Cancel",
    save: "Log walk-in",
    // 1. The customer.
    customer: "Customer",
    find: "Find a customer",
    typed: "New customer",
    another: "Choose another customer",
    customerMissing: "Choose a customer, or choose New customer.",
    customerGone: "This customer is no longer in DealerDynamo. Choose another.",
    /** The same for a customer the dialog was opened for: there is nobody else to choose. */
    givenGone: "This customer is no longer in DealerDynamo.",
    firstName: "First name",
    lastName: "Last name",
    phone: "Phone",
    email: "Email",
    matched: "If this person is already a customer (same email, or same phone and last name), the visit is logged for them.",
    sameName: (name: string) => `Someone named ${name} is in the showroom already. Check before you log this walk-in.`,
    // 2. Why they are here.
    why: "Why they are here",
    hint: (name: string, time: string, person: string | undefined) => `${name} has an appointment today at ${time}${person === undefined ? "" : ` with ${person}`}.`,
    checking: "Checking today's appointments",
    notChecked: "Today's appointments could not be checked.",
    noZone: "This store has no time zone set, so today's appointments are not checked.",
    // 3. The salesperson.
    salesperson: "Salesperson",
    nextUnknown: "Next up",
    someone: "Someone else",
    person: "Who is with the customer",
    choosePerson: "Choose a person",
    personMissing: "Choose who is with the customer.",
    personRefused: "This person can no longer take customers here. Choose someone else.",
    peopleLoading: "Loading the people who can take customers",
    peopleFailed: "The people who can take customers could not be read.",
    tryAgain: "Try again",
    // How it went.
    logged: "Walk-in logged.",
    loggedFor: (salesperson: string) => `Walk-in logged for ${salesperson}.`,
    /** A retry found its first try's visit, and that has ended since. */
    loggedEarlier: "This walk-in was logged earlier, and that visit has since ended. If the customer is here, log a new walk-in.",
    existing: "An existing customer was used.",
    existingNamed: (name: string) => `An existing customer was used: ${name}.`,
    endedEarlier: (day: string | undefined) => `Their ${day === undefined ? "earlier visit" : `visit of ${day}`} was still open and has been ended.`,
    notLogged: "The walk-in was not logged.",
    tryOnceMore: "Try again.",
    unclear: "We could not tell whether the walk-in was logged.",
    /** While what is on screen is what was sent: the same retry key goes with it. */
    unclearAgain: "The list was read again. You can press Log walk-in again: the visit is not logged twice.",
    unclearNotRead: "We could not read the list again. Check your connection before you try again.",
    /** Once the walk-in on screen is not that try any more. */
    unclearEarlier: "That is about an earlier try, before you changed the walk-in. Check who is in the showroom before you log it again.",
    elsewhere,
  },
  /** Telling a visit's salesperson and handing a visit over, in the walk-in dialog and in the open visits: the actions and how they went. */
  visitChange: {
    next: "Hand to the next person up",
    /** In the walk-in dialog only: the open visits do not offer it. */
    me: "Take this customer myself",
    of: (action: string, customer: string) => `${action}: ${customer}`,
    /** `name`: undefined when nothing names whoever has it now. */
    handedOver: (customer: string | undefined, name: string | undefined) => `${customer ?? "A customer"}'s visit ${name === undefined ? "was handed over" : `is now with ${name}`}.`,
    notHandedOver: "The visit was not handed over.",
    notTold: (name: string) => `${startWithCapital(name)} was not told.`,
    unclearHandOver: "We could not tell whether the visit was handed over.",
    unclearTold: (name: string) => `We could not tell whether ${name} was told.`,
    changed: "The visit changed.",
    readAgain: "The list was read again. Check who has the customer before you try again.",
    notRead: "We could not read the list again. Check your connection before you try again.",
    cannotTake: "You cannot take customers at this store.",
    nobodyElse: "Nobody else is available to take the customer.",
    nextUnknown: "Who is next up cannot be read right now.",
    elsewhere,
  },
  /** Asks before a visit in the list is handed to the next person up; its title is the action (`visitChange.next`). */
  handOverDialog: {
    cancel: "Cancel",
    confirm: "Hand over",
  },
  /** The customer is in the showroom today, so the walk-in is not logged a second time (CRM return visits design 5.1). */
  alreadyHere: {
    /** A salesperson whose name cannot be read, where a sentence needs one. */
    theirSalesperson: "their salesperson",
    with: (name: string, since: string) => `${startWithCapital(name)} has been with this customer since ${since}.`,
    withNobody: (since: string) => `This customer has an open visit since ${since}.`,
    withMe: (since: string) => `You have been with this customer since ${since}.`,
    matched: (customer: string) => `They are already a customer: ${customer}.`,
    ended: "The visit has ended. You can log the walk-in now.",
    tell: (name: string) => `Tell ${name} the customer is waiting`,
    told: (name: string, time: string) => `${startWithCapital(name)} was told at ${time}.`,
    toldByAnother: (name: string) => `${startWithCapital(name)} was already told in the last minute.`,
    /** The same, once that minute has passed: only the end of it is known. */
    toldBefore: (name: string, time: string) => `${startWithCapital(name)} was told just before ${time}.`,
    /** Why the handover waits, until they were told. */
    tellFirst: (name: string) => `Tell ${name} first. Two minutes later you can hand the customer to the next person up.`,
    opensAt: (time: string) => `You can hand the customer to the next person up at ${time}.`,
    show: "Show the visit",
  },
} as const;
