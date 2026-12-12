/**
 * The sentences of the staff console's dealer chat (`/chats`), in the staff's voice. The shared pieces' words are in `chatWords.ts`.
 * None holds message text.
 */
const dealerships = (count: number) => (count === 1 ? "1 dealership" : `${String(count)} dealerships`);

export const staffWords = {
  menu: "Dealer chat",
  /** The menu count, for screen readers (the number is shown). */
  waitingCount: (count: number) => `${dealerships(count)} waiting`,
  title: "Dealer chat",
  intro: "Dealerships that have written to DealerDynamo support. Waiting means the dealership's last message has no reply yet.",
  summary: (waiting: number) => (waiting === 0 ? "No dealerships waiting" : `${dealerships(waiting)} waiting`),
  caption: "Dealerships with a support conversation, waiting first",
  columns: { dealer: "Dealer", account: "Account", conversation: "Conversation", lastMessage: "Last message" },
  waitingSince: (when: string) => `Waiting since ${when}`,
  answered: "Answered",
  closedRow: "Closed. No reply possible.",
  loading: "Loading conversations",
  loadFailed: "The conversations could not be loaded",
  refused: "You do not have access to dealer chat",
  refusedDetail: "If you think you should, ask whoever manages staff accounts.",
  somethingWrong: "Something went wrong. Try again.",
  refreshFailed: "The list could not be refreshed",
  refreshFailedDetail: "The conversations below may be out of date.",
  tryAgain: "Try again",
  emptyTitle: "No dealer has written yet",
  emptyBody:
    "A dealership appears here once it writes to DealerDynamo support. To start a conversation, open the dealer from Dealers and choose Open chat.",
  goToDealers: "Go to Dealers",
  /** The document title of a dealership's conversation. */
  dealerTitle: (name: string) => `${name} · Dealer chat`,
  openDealerPage: "Open the dealer's page",
  identity: "The dealership sees every staff reply as from DealerDynamo support.",
  suspendedTitle: "This dealer is suspended",
  suspendedBody: "Its users cannot sign in while it is suspended, so they will see your replies only once it is reactivated.",
  loadingDealer: "Loading dealer",
  dealerFailed: "The dealer could not be loaded",
  dealerNotLoaded: "Dealer not loaded",
  dealerRefused: "You do not have access to this dealer",
  dealer: "Dealer",
  /** The dealer page's link into the conversation (the dealer's name follows for screen readers). */
  openChat: "Open chat",
} as const;
