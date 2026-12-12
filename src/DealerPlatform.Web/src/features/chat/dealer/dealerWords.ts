/**
 * The sentences of the dealership's chat area (`/chat`), in the dealer's voice. The shared pieces' words are in `chatWords.ts`. None
 * holds message text: an announcement names the sender, or the support conversation, only.
 */
export const dealerWords = {
  area: "Chat",
  yourDealership: "Your dealership",
  colleagues: "Colleagues",
  support: "DealerDynamo support",
  administration: "Administration",
  adminChat: "Chat",
  signedInAs: "Signed in as",
  loadingColleagues: "Loading your colleagues",
  tryAgainDetail: "Check your connection and try again.",
  conversation: "Conversation",
  opening: "Opening your conversation",
  openFailed: "Your conversation could not be opened",
  colleagueNotFound: "This colleague was not found",
  colleagueNotFoundDetail: "They may no longer be part of your dealership.",
  backToColleagues: "Back to your colleagues",
  noLongerActive: "No longer active",
  supportIntro: "Write to DealerDynamo here. Everyone at your dealership who can use support sees this conversation.",
  supportUnavailable: "DealerDynamo support is not available to you",
  supportUnavailableDetail: "Ask your dealership's administrator if you need to write to DealerDynamo.",
  checking: "Checking what you can use",
  newInSupport: "New message in DealerDynamo support",
} as const;
