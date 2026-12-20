/**
 * The customer workspace's words (design 5.3): the History tab and writing to the customer. The dealer's voice, "store" never
 * "rooftop", no em dashes. Nothing here holds a customer's data: functions take only a store name, a count, a formatted time or a
 * number or address the page already shows.
 */
type Channel = "Sms" | "Email";

const noun: Record<Channel, string> = { Sms: "texts", Email: "email" };
const thing: Record<Channel, string> = { Sms: "Text", Email: "Email" };

export const workspaceWords = {
  tab: "History",
  history: {
    heading: "Conversation and history",
    loading: "Loading the history",
    failed: "The history could not be loaded",
    empty: "Nothing has happened with this customer yet.",
    showEarlier: "Show earlier",
    earlierFailed: "Earlier history could not be loaded. Try again.",
    newReply: (channel: Channel) => `New ${channel === "Sms" ? "text" : "email"} from the customer. It is at the top of the history.`,
    message: (channel: Channel, direction: "Inbound" | "Outbound") =>
      `${thing[channel]} ${direction === "Inbound" ? "from" : "to"} the customer`,
    states: { Queued: "Queued", Sent: "Sent", Delivered: "Delivered", NotSent: "Not sent" },
    sentBy: (name: string) => `Sent by ${name}`,
    loggedBy: (name: string) => `By ${name}`,
    subject: (subject: string) => `Subject: ${subject}`,
    notSentAlone: (channel: Channel | undefined) =>
      channel === "Email" ? "An email to the customer was not sent" : channel === "Sms" ? "A text to the customer was not sent" : "A message to the customer was not sent",
    bouncedAlone: "An email to the customer bounced after it was delivered",
    bouncedLater: "Delivered, but the address bounced later.",
    call: (direction: "Inbound" | "Outbound" | null) =>
      direction === "Inbound" ? "Call from the customer" : direction === "Outbound" ? "Call to the customer" : "Call",
    logged: (channel: Channel, direction: "Inbound" | "Outbound" | null) =>
      direction === "Inbound" ? `${thing[channel]} from the customer, logged` : direction === "Outbound" ? `${thing[channel]} to the customer, logged` : `${thing[channel]}, logged`,
    note: "Note",
    visit: "Visit",
    taskCompleted: "Task completed",
    leadComments: "Comments sent with the lead",
    outcome: (outcome: string) => `Outcome: ${outcome}`,
    minutes: (seconds: number) => {
      if (seconds < 60) return "Under a minute";
      const minutes = Math.round(seconds / 60);
      return minutes === 1 ? "1 minute" : `${String(minutes)} minutes`;
    },
    system: {
      optedOut: (channel: Channel | undefined) =>
        channel === undefined ? "The customer asked not to get messages." : `The customer asked not to get ${noun[channel]}.`,
      slaBreached: "The first-response deadline passed without a response.",
      processStopped: "The sales process stopped.",
      processStepSkipped: "A sales process step was not sent.",
    },
    reasons: {
      couldNot: "It could not be sent.",
      unknownOutcome: "It may not have reached the customer. It was not sent again.",
      smsNoOptIn: "The customer had not agreed to get texts at this number, or asked not to.",
      emailOptedOut: "The customer asked not to get email at this address.",
      bounced: "Email to this address bounced.",
      quietHours: "It was too late in the day to send it.",
      noCommonWindow: "There was no time the store may text this number.",
      gate: (channel: Channel | undefined) =>
        `${channel === "Email" ? "Email" : channel === "Sms" ? "Texts" : "Messages"} cannot be sent from this store right now. DealerDynamo support can help.`,
      paused: "Sending is paused for your dealership.",
      allowance: (channel: Channel | undefined) => `The store has used this month's ${channel === undefined ? "messages" : noun[channel]}.`,
      providerOptOut: (channel: Channel | undefined) =>
        channel === "Email" ? "The customer's email provider says they asked to stop." : "The customer's phone company says they asked to stop.",
    },
  },
  composer: {
    heading: "Write to the customer",
    from: (store: string) => `Sending from ${store}`,
    channel: "Send a",
    text: "Text",
    email: "Email",
    to: "To",
    point: (label: string, shown: string) => `${label} ${shown}`,
    pointOptedOut: (channel: Channel) => `asked not to get ${noun[channel]}`,
    pointBounced: "bounced",
    noPhone: "This customer has no phone number. Add one under Details.",
    noEmail: "This customer has no email address. Add one under Details.",
    otherOptedOut: (channel: Channel, shown: string) => `This customer asked not to get ${noun[channel]} at ${shown}.`,
    template: "Template",
    writeOwn: "Write my own",
    templatesFailed: "Templates could not be loaded. You can still write your own.",
    templateText: "Template text",
    templateFilled: "The customer's details are filled in when it is sent.",
    subject: "Subject",
    subjectHelp: "Leave it empty to use the template's subject.",
    message: "Message",
    send: (channel: Channel) => (channel === "Sms" ? "Send text" : "Send email"),
    queued: "Message queued to send.",
    noAccess: (store: string) => `You cannot write to customers for ${store}. Ask a manager if you need to.`,
    otherStore: "You can write from another of your stores: choose it under Store at the top of the page.",
    recordAgreement: "Record agreement",
    openDetails: "Open Details",
    notSent: "Not sent",
    typeMessage: "Type a message.",
    tooLong: (max: number) => `Shorten the message: at most ${max.toLocaleString("en-US")} characters.`,
    subjectTooLong: "Shorten the subject: at most 200 characters.",
  },
  refusals: {
    noAgreement: {
      title: "This customer has not agreed to get texts at this number.",
      next: "If they agreed when you spoke, record their consent, then send again.",
    },
    textsOptedOut: {
      title: "This customer asked not to get texts at this number.",
      next: "Only the customer can start texts again, by texting START to the store.",
    },
    emailOptedOut: { title: "This customer asked not to get email at this address.", next: "Only the customer can start email again." },
    bounced: {
      title: "Email to this address bounced, so it was not sent.",
      next: "Check the address with the customer, then fix it or clear the bounce under Details.",
    },
    quietHours: {
      title: "Texts cannot be sent to this customer right now.",
      next: (when: string, zone: string) => `You can send it from ${when} (${zone}). Nothing was queued, so send it again then.`,
    },
    noCommonWindow: {
      title: "Texts cannot reach this number at a time the store may send them.",
      next: "Send an email or call the customer instead.",
    },
    noSender: {
      title: (store: string, channel: Channel) => `${store} cannot send ${channel === "Sms" ? "texts" : "email"} yet.`,
      next: "Only DealerDynamo support can set this up: email support@dealerdynamo.com.",
    },
    otherConsent: {
      title: "This message cannot be sent because of the customer's consent settings.",
      next: "Check the customer's consent under Details.",
    },
    tooLongFilled: {
      title: (channel: Channel) =>
        channel === "Sms"
          ? "This text is longer than 1,600 characters with the customer's details filled in."
          : "This email is too long with the customer's details filled in.",
      next: "Shorten it, then send again.",
    },
    subjectTooLong: { title: "The subject is longer than 200 characters with the customer's details filled in.", next: "Shorten it, then send again." },
    unknownField: {
      title: "The message has {{ }} in it that DealerDynamo cannot fill in.",
      next: "Remove it, or pick a template.",
    },
    senderUnreadable: {
      title: "Your name cannot be filled in right now.",
      next: "Send it without the salesperson fields, or write your own message.",
    },
    changed: { title: "This customer's details changed since you opened the page.", next: "Check them and send again." },
    empty: { title: "The message is empty.", next: "Type a message, then send again." },
    notSent: "It was not sent.",
    unclear: { title: "We could not tell whether this was sent.", next: "Check the history before you send it again." },
  },
} as const;
