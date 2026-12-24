/**
 * The Showroom page's words (CRM showroom design 5.2), in the dealer's voice: "store", never "rooftop"; no em dashes; dates come from
 * `crmTime.ts`. Names here are the store's own people, never a customer's.
 */
export const showroomWords = {
  title: "Showroom",
  board: "In the showroom now",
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
} as const;
