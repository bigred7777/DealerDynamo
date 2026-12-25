/**
 * The words of the Customers list, New customer and the customer page (CRM daily work design 5.2 screens 5, 6, 7), in the dealer's voice:
 * "store", never "rooftop"; no em dashes; dates such as "18 Dec 2026" come from `crmTime.ts` and are passed in. No sentence holds a
 * customer's name, number or address except where the screen shows that point beside it (a dialog about one number names it).
 */
type Channel = "Sms" | "Email";

const channelNoun: Record<Channel, string> = { Sms: "texts", Email: "email" };

/** "1 customer matches.", "12 customers match." */
const matches = (n: number) => (n === 1 ? "1 customer matches." : `${String(n)} customers match.`);

/** After an unclear outcome, when the customer could not be read again either. */
const notRead = "We could not read the customer again. Check your connection, then reload the page before you try again.";

export const customerWords = {
  noName: "Customer with no name",
  list: {
    title: "Customers",
    shared: "Customers are shared by every store of your dealership.",
    newCustomer: "New customer",
    searchName: "Find a customer",
    searchLabel: "Find a customer",
    searchHelp: "Search by a full email address, a full phone number, or the first letters of a last name or company name (at least 2).",
    search: "Search",
    showEveryone: "Show everyone",
    tooShort: "Type at least 2 letters, a full email address or a full phone number.",
    loading: "Loading customers",
    failed: "Customers could not be loaded",
    none: "No customers yet.",
    noMatch: "No customers match. Check the spelling, or search by a full email address or phone number.",
    matches,
    caption: "Customers",
    order: "Listed by last name. A business with a contact person is listed by that person's last name.",
    pages: "Customer pages",
    name: "Name",
    email: "Email",
    phone: "Phone",
    noValue: "None",
    duplicate: "Possible duplicate",
  },
  /** Choosing a customer inside a dialog (Task 15: Add task and Book appointment on the Tasks and Appointments pages). */
  pick: {
    label: "Find the customer",
    found: "Customers found",
    firstOf: (shown: number, total: number) => `Showing the first ${String(shown)} of ${String(total)}. Search more exactly to see fewer.`,
    cancel: "Cancel",
  },
  create: {
    title: "New customer",
    searchFirst: "Search first",
    searchFirstRest: ": the customer may already be here.",
    type: "Type",
    person: "A person",
    business: "A business",
    firstName: "First name",
    lastName: "Last name",
    companyName: "Company name",
    contactFirstName: "Contact first name",
    contactLastName: "Contact last name",
    emails: "Email addresses",
    phones: "Phone numbers",
    emailRow: (n: string) => `Email address ${n}`,
    phoneRow: (n: string) => `Phone number ${n}`,
    address: "Address",
    number: "Number",
    label: "Label",
    primary: "Primary",
    remove: "Remove",
    addEmail: "Add an email address",
    addPhone: "Add a phone number",
    store: "Primary store",
    storeHelp: "The store this customer mostly deals with.",
    save: "Create customer",
    cancel: "Cancel",
    notSaved: "The customer was not saved.",
    correctFields: "Correct the fields marked below.",
    forbidden: "You no longer have access to this.",
    storeGone: "You can no longer add customers at that store. Choose another store.",
    conflict: "This customer was not saved because something changed at the same time. Try again.",
    unclear: {
      title: "We could not tell whether the customer was saved.",
      next: "Search for the customer before you try again, so they are not added twice.",
    },
  },
  fields: {
    companyRequired: "Enter the company name.",
    nameRequired: "Enter a first or last name.",
    atMost: (n: string) => `At most ${n} characters.`,
    email: "Enter a whole email address.",
    phone: "Enter a phone number with its area code.",
    phoneNobody: "Check this number: no phone can have it.",
    repeated: "Listed more than once.",
  },
  labels: { Home: "Home", Work: "Work", Mobile: "Mobile", Other: "Other" },
  type: { Individual: "A person", Business: "A business" },
  stage: { Prospect: "Prospect", Customer: "Customer", Lost: "Lost" },
  prefers: { Sms: "Prefers texts", Email: "Prefers email", Call: "Prefers calls" },
  contactChoice: { none: "No preference", Sms: "Texts", Email: "Email", Call: "Calls" },
  header: {
    primaryStore: (store: string) => `Primary store: ${store}`,
    otherStore: "Primary store: one you do not work at",
    notDuplicate: "Not a duplicate",
    stale: "Someone else changed this record after you opened it.",
    staleNext: "Reload to see the record as it is now.",
    reload: "Reload",
    notSaved: "The change was not saved.",
    unclear: { title: "We could not tell whether the change was saved.", next: "The customer was read again. Check it before you try again.", notRead },
  },
  page: {
    documentTitle: "Customer",
    loading: "Loading the customer",
    failed: "This customer could not be loaded",
    tabs: "Customer",
    details: "Details",
  },
  consent: {
    agreed: (channel: Channel, day: string) => `Agreed to ${channelNoun[channel]} on ${day}`,
    optedOut: (channel: Channel, day: string) => `Asked not to get ${channelNoun[channel]} on ${day}`,
    none: (channel: Channel) => `No answer about ${channelNoun[channel]} yet`,
    noCalls: "Asked not to be called",
    bounced: (day: string) => `Email bounced on ${day}`,
    onlyCustomer: { Sms: "Only the customer can start texts again, by texting START.", Email: "Only the customer can start emails again." } as Record<Channel, string>,
    recordAgreement: "Record agreement",
    askedToStop: "Asked to stop",
    agreeTitle: (channel: Channel) => `Record that they agreed to ${channelNoun[channel]}`,
    agreeText: {
      Sms: (point: string) =>
        `The customer told you they agree to get texts at ${point}. People at your stores can then text them. Automated texts still need their written agreement.`,
      Email: (point: string) => `The customer told you they agree to get email at ${point}. People at your stores can then email them.`,
    } as Record<Channel, (point: string) => string>,
    agreeConfirm: "Record their agreement",
    stopTitle: (channel: Channel) => `Record that they asked to stop ${channelNoun[channel]}`,
    stopText: {
      Sms: (point: string) =>
        `The customer asked not to get texts at ${point}. Texts to this number stop at once, automated ones too. Only the customer can start them again.`,
      Email: (point: string) =>
        `The customer asked not to get email at ${point}. Email to this address stops at once, automated email too. Only the customer can start it again.`,
    } as Record<Channel, (point: string) => string>,
    stopConfirm: "Record that they asked to stop",
    notRecorded: "Nothing was recorded.",
    unclear: { title: "We could not tell whether it was recorded.", next: "The customer's consent was read again. Check it before you record it again.", notRead },
  },
  points: {
    phones: "Phone numbers",
    emails: "Email addresses",
    primary: "Primary",
    none: { phones: "No phone numbers.", emails: "No email addresses." },
    addPhone: "Add a phone number",
    addEmail: "Add an email address",
    phoneField: "Phone number",
    emailField: "Email address",
    label: "Label",
    makePrimary: { phone: "Make this the primary phone number", email: "Make this the primary email address" },
    add: "Add",
    cancel: "Cancel",
    notAdded: "It was not added.",
    hasPhone: "This customer already has this phone number.",
    hasEmail: "This customer already has this email address.",
    remove: "Remove",
    removeTitle: { phone: "Remove this phone number?", email: "Remove this email address?" },
    removeText: (point: string) => `${point} will no longer be listed for this customer.`,
    nextPrimary: { phone: "Another number becomes the primary.", email: "Another address becomes the primary." },
    notRemoved: "It was not removed.",
    changedMeanwhile: "Someone changed it at the same time. Close this and look again.",
    gone: "It is no longer listed for this customer.",
    clearBounce: "Clear the bounce",
    clearTitle: "Clear the bounce?",
    clearText:
      "Only clear it when you know the address works now, for example after the customer fixed their mailbox. This clears it for every customer of your dealership with this address.",
    notCleared: "The bounce was not cleared.",
    unclear: { title: "We could not tell whether the change was saved.", next: "The customer was read again. Check it before you try again.", notRead },
  },
  profile: {
    title: "Profile",
    edit: "Edit profile",
    type: "Type",
    name: "Name",
    company: "Company",
    preferredContact: "Preferred contact",
    preferredLanguage: "Preferred language",
    stage: "Stage",
    primaryStore: "Primary store",
    noPrimaryStore: "No primary store",
    otherStore: "A store you do not work at",
    added: "Added on",
    noValue: "None",
    save: "Save",
    cancel: "Cancel",
    notSaved: "The profile was not saved.",
    unclear: { title: "We could not tell whether the profile was saved.", next: "The customer was read again. Check it before you try again.", notRead },
    staleNext: "Reload to see the record as it is now. What you typed stays.",
    storeGone: "You can no longer choose that store. Choose another one.",
    /** After Reload, under a field both people changed: the colleague's value (the person's own stays). */
    changedToo: (value: string) => `Someone else changed this to ${value}. Save keeps yours.`,
    clearedToo: "Someone else cleared this. Save keeps yours.",
  },
  records: {
    leads: "Leads at your stores",
    opportunities: "Opportunities at your stores",
    vehicles: "Vehicles",
    deals: "Deals",
    repairOrders: "Repair orders",
    none: "None.",
    lead: (type: string, status: string) => `${type} lead, ${status}`,
    leadLine: (store: string, day: string, person: string) => `${store}, received ${day}, assigned to ${person}`,
    nobody: "nobody",
    opportunityLine: (store: string, person: string) => `${store}, salesperson ${person}`,
    closes: (day: string) => `expected to close ${day}`,
    openLead: "Open its lead",
    vin: (vin: string) => `VIN ${vin}`,
    deal: (n: string) => `Deal ${n}`,
    repairOrder: (n: string) => `Repair order ${n}`,
    opened: (day: string) => `opened ${day}`,
    closed: (day: string) => `closed ${day}`,
    created: (day: string) => `started ${day}`,
    otherStore: "another store",
  },
  leadType: { Sales: "Sales", Service: "Service", Parts: "Parts", Finance: "Finance" },
  leadStatus: { New: "New", Working: "Working", Converted: "Converted", Duplicate: "Duplicate", Bad: "Bad", Lost: "Lost" },
  opportunityStage: {
    New: "New",
    Contacted: "Contacted",
    AppointmentSet: "Appointment set",
    Showed: "Showed",
    Demo: "Demo",
    WriteUp: "Write-up",
    Sold: "Sold",
    Lost: "Lost",
  },
  relationship: { Owner: "Owner", Driver: "Driver", Previous: "Previous owner" },
  dealType: { Retail: "Retail", Lease: "Lease", Cash: "Cash", Wholesale: "Wholesale", Fleet: "Fleet" },
  dealStatus: { Quote: "Quote", Pending: "Pending", Contracted: "Contracted", Booked: "Booked", Unwound: "Unwound" },
  dealRole: { Buyer: "Buyer", CoBuyer: "Co-buyer", Guarantor: "Guarantor" },
  roStatus: { Open: "Open", WorkInProgress: "Work in progress", WaitingParts: "Waiting for parts", Ready: "Ready", Closed: "Closed", Void: "Void" },
} as const;

const clean = (value: string | null | undefined) => {
  const trimmed = value?.trim() ?? "";
  return trimmed === "" ? undefined : trimmed;
};

/**
 * The name a customer is shown by: the server's rule (`CustomerNames.Display`, Task 3), kept here too because the list and the customer
 * page carry the raw names. A business by its company, else its contact's name; a person by their name, else a company; "Customer with
 * no name" when there is none.
 */
export function customerDisplayName(c: { type: string; firstName?: string | null; lastName?: string | null; companyName?: string | null }): string {
  const company = clean(c.companyName);
  const person = [clean(c.firstName), clean(c.lastName)].filter((part): part is string => part !== undefined).join(" ");
  const personName = person === "" ? undefined : person;
  return (c.type === "Business" ? (company ?? personName) : (personName ?? company)) ?? customerWords.noName;
}
