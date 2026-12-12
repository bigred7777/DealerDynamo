import type { ChatStatus, SendFailureKind } from "./chatModel";

/**
 * Every sentence the shared chat pieces show, in the dealer's voice (`/chat`) or the staff's (`/chats`) where they differ. Nothing here
 * ever holds message text: an announcement names the sender only.
 */
export type ChatVoice = "dealer" | "staff";

export const chatWords = {
  messages: "Messages",
  loading: "Loading the conversation",
  loadFailed: "The conversation could not be loaded",
  loadFailedDetail: "Check your connection and try again.",
  gone: "This conversation is no longer available",
  empty: (voice: ChatVoice) => (voice === "staff" ? "No messages yet. Your reply starts the conversation with this dealer." : "No messages yet."),
  showEarlier: "Show earlier messages",
  earlierFailed: "Earlier messages could not be loaded. Try again.",
  start: "This is the start of the conversation.",
  you: "You",
  sending: "Sending",
  label: "Message",
  help: "Enter sends. Shift+Enter starts a new line.",
  send: "Send",
  sendAgain: "Send again",
  discard: "Discard",
  emptyBody: "Write a message first.",
  tooLong: "A message can be at most 4,000 characters.",
  readOnly: "You can read this conversation but not send new messages.",
  closed: "This dealer is closed. You can read the conversation but not reply.",
  cannotReceive: "This colleague can no longer receive messages. You can still read your conversation.",
  inactiveColleague: (name: string) => `${name} is no longer active at your dealership. You can read your conversation but not send new messages.`,
  newMessageFrom: (name: string) => `New message from ${name}`,
  newMessages: (count: number) => `${String(count)} new messages`,
  status: { Online: "Online", Away: "Away", Offline: "Offline" } satisfies Record<ChatStatus, string>,
  unread: (count: number) => `${String(count)} unread`,
  colleagues: "Your colleagues",
  noLongerActive: "No longer active",
  noMessagesYet: "No messages yet",
  lastMessage: (when: string) => `Last message ${when}`,
  colleaguesEmpty: "Nobody else at your dealership can chat yet",
  colleaguesEmptyDetail: "When your dealership adds more people, they appear here with their status.",
  colleaguesFailed: "Your colleagues could not be loaded",
} as const;

const seconds = (n: number) => (n === 1 ? "1 second" : `${String(n)} seconds`);

/** What a failed send says under the text box (the text stays in the box). */
export function sendFailureWords(kind: SendFailureKind, voice: ChatVoice, retryAfterSeconds?: number): string {
  switch (kind) {
    case "network":
      return "Your message was not sent. Check your connection, then send it again.";
    case "server":
    case "failed":
      return "Your message was not sent because of a problem on our side. Send it again in a moment.";
    case "tooFast":
      return `You are sending messages too quickly. Wait ${retryAfterSeconds === undefined ? "a moment" : seconds(retryAfterSeconds)}, then send it again.`;
    case "invalidBody":
      return "This message cannot be sent. It needs some text and at most 4,000 characters.";
    case "cannotReceive":
      return chatWords.cannotReceive;
    case "closed":
      return chatWords.closed;
    case "notFound":
      return voice === "staff" ? "This dealer was not found." : "This conversation is no longer available to you.";
  }
}
