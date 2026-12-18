# Dealer chat: staff guide

This guide is for DealerDynamo staff who answer dealers in the staff console's **Dealer chat**. It says what you see, what "Waiting"
means, what the dealer sees of you, what you cannot see, and what happens when a dealer is suspended or closed. Where to click elsewhere
in the console is in the [staff console guide](staff-console.md); the rules behind chat (endpoints, live updates, limits, what is
recorded) are in section 9 of the [staff guide to dealer accounts](admin-console.md). What a dealer's administrators see is in the
[dealer administration guide](dealer-admin.md), under "Chat".

> The repository is public. Never paste a dealer's keys, tokens, phone numbers, real domains or account ids into a ticket, a chat or this
> guide. The examples use placeholders such as `dealer.example.com`.

---

## What chat is

Each dealership has **one support conversation** with DealerDynamo. It is shared: every member of staff sees the whole of it and can
write in it, and on the dealer's side everyone who may use support sees the whole of it too. There are no private conversations between
one member of staff and one dealer.

Dealership users can also chat with each other, one to one, with a status (Online, Away, Offline). Those conversations belong to the
dealership: no staff page or request shows them, nor anyone's status. A dealership's administrators add their colleagues on their own
People page; each appears in chat once they have accepted their invitation.

Messages are plain text, up to 4,000 characters. Nobody can change or delete a message once it is sent, and messages are kept.

## Dealer chat in the menu

"Dealer chat" in the menu on the left opens the inbox. When dealerships are waiting for an answer, the menu shows how many (screen
readers hear, for example, "3 dealerships waiting"). The count updates by itself as dealers write and as staff answer, and is read again
every minute while the page is visible; you do not need to reload.

## The inbox

The inbox lists every dealership that has a support conversation, with:

- **Dealer:** the dealer's name; choose it to open the conversation.
- **Account:** the account status (Trial, Active, Suspended, Closed). The trial's end date is on the conversation page, not here.
- **Conversation:** "Waiting since {time}" in bold when the dealership is waiting for an answer; "Answered" when it is not; "Closed. No
  reply possible." for a closed dealer.
- **Last message:** when the last message was sent, by either side.

Dealerships that are waiting come first, the longest wait first; then the others, the most recent conversation first. A dealership
that has never written and was never written to is not listed. The line above the table says how many are waiting.

**What Waiting means.** A dealership is waiting when the last message in its conversation is the dealership's and no member of staff
has written since. Any staff reply clears it, whoever writes it. Opening the conversation does not clear it: the team owes an answer,
not a glance.

## A dealership's conversation

Choose a dealer in the inbox, or **"Open chat"** on the dealer's page (the first button beside "View as dealer admin"; it is there for
every status, a closed dealer included). The page shows the dealer's name and account status, "Waiting since {time}" while the
dealership waits, a link to the dealer's page, and the conversation:

- each dealership user's message under their name ("Name unavailable" if their name cannot be read);
- each staff message under the staff member's sign-in address, yours as "You", and "DealerDynamo staff" for a staff account that no
  longer exists;
- messages oldest first, grouped by day; "Show earlier messages" at the top loads older ones.

**Writing.** Type in the "Message" box. Enter sends; Shift+Enter starts a new line. A count appears near the 4,000-character limit. You
can send up to 30 messages a minute across all dealers; after that the box says how long to wait. A message that could not be sent stays
in the box with "Send again", even if it failed after you had left the conversation or while you were typing something else: it is
put back in the box as soon as the box is empty (never over text you are typing), and kept until you send it, change its text, it is
refused for good (for example the dealer was closed), or your session ends (for example when you sign out). Only one unsent message
is kept per conversation: if a second message also fails while the first is waiting, the second takes its place.

**Starting a conversation.** A dealer who has never written has an empty conversation that says "No messages yet. Your reply starts the
conversation with this dealer." Your first message starts it, and the dealer then appears in the inbox as "Answered" (the inbox lists
every dealership with a support conversation, whoever wrote first).

**Live updates.** New messages appear by themselves. If the live connection is lost, a line at the top says "Reconnecting. New
messages may be delayed." The page keeps working and catches up as soon as the connection is back (it also re-reads when you come
back to the tab).

## What the dealer sees

- Every staff message appears as from **"DealerDynamo support"**: never your name or address. The page reminds you: "The dealership
  sees every staff reply as from DealerDynamo support."
- The dealer sees no status for staff and no promise of a reply time.
- On the dealer's side, the support conversation is open to users with the support permission: by default administrators and general
  managers, and anyone a dealership's administrator gives one of those roles. They see each other's names on their own messages.
- The dealer sees an unread count beside "Chat" in their administration menu and beside "DealerDynamo support" in their chat area.

## What staff cannot see

- A dealership's conversations between its own users, and their status. No staff page or request reaches them.
- Chat while viewing as a dealer: the dealer's area has no Chat entry in a view, and the staff menu's "Dealer chat" is hidden on the
  view's pages. Open Dealer chat as yourself.

## Suspended and closed dealers

- **Suspended:** the dealer's users cannot sign in, so they cannot read or write. You can still read the conversation and write; the
  page says "This dealer is suspended. Its users cannot sign in while it is suspended, so they will see your replies only once it is
  reactivated."
- **Closed:** read only. The box is replaced by "This dealer is closed. You can read the conversation but not reply." A closed dealer
  stays in the inbox ("Closed. No reply possible.") but is never counted as waiting. If the dealer is closed while you are writing, your
  text stays in the box, read only, with the same line and "Discard".

## What is recorded

- Each staff message writes an entry in the audit log saying which member of staff wrote in which dealer's conversation and when,
  never the text. It does not appear in the dealer's History.
- Message text is never written to the audit log or to the application's logs.
- Reading a conversation records nothing and does not mark anything as read for anyone else.
