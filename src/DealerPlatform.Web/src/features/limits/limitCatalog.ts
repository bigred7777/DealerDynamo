/**
 * The contract limits (entitlements) the console knows, in plain words from the staff guide (docs/operations/admin-console.md) and
 * the design mockup. The keys and their kinds, store-level rule and "supported" flag mirror the server's catalog
 * (src/DealerPlatform.Settings/EntitlementCatalog.cs); `config/entitlementKeys.test.ts` fails when the two differ. A key the API
 * returns that is not here is still shown, under "Other" with its raw key (see `limitRows.ts`).
 */
export type LimitGroup = "texting" | "email" | "allowance";
export type LimitKind = "yesNo" | "count";
export type Channel = "Sms" | "Email";

export interface LimitDefinition {
  group: LimitGroup;
  label: string;
  help: string;
  kind: LimitKind;
  /** The value when no period applies (the server's catalog default), as the API writes values: "true", "false" or a number. */
  defaultValue: string;
  /** Set for the whole group only: a store cannot have its own value (the server refuses a store). */
  groupOnly?: boolean;
  /** The platform does not act on it yet: the server refuses any value but the default, so it is shown and never changed. */
  unsupported?: boolean;
  /** A monthly allowance of this channel, counted in `unit` ("texts"); 0 means no limit. Usage is shown under it. */
  allowance?: { channel: Channel; unit: string };
  /** The "whose account" limit of this channel: read-only once the channel has a connection. */
  account?: Channel;
  /** Words for a yes/no value (defaults "Yes" and "No"), used in the table and as the form's choices. */
  yes?: string;
  no?: string;
}

export const limitCatalog: Readonly<Record<string, LimitDefinition>> = {
  "sms.included": {
    group: "texting",
    label: "Texting included",
    help: "Whether the contract covers texting at all.",
    kind: "yesNo",
    defaultValue: "false",
  },
  "sms.monthlyAllowance": {
    group: "texting",
    label: "Monthly text allowance",
    help: "Each store's texts per calendar month. Automated and marketing texts stop at the allowance. 0 means no limit.",
    kind: "count",
    defaultValue: "0",
    allowance: { channel: "Sms", unit: "texts" },
  },
  "sms.numbersPerRooftop": {
    group: "texting",
    label: "Phone numbers per store",
    help: "How many texting numbers each store may hold.",
    kind: "count",
    defaultValue: "1",
  },
  "sms.dealerOwnedAccount": {
    group: "texting",
    label: "Account",
    help: "Who owns the Twilio account. Set for the whole group.",
    kind: "yesNo",
    defaultValue: "false",
    groupOnly: true,
    account: "Sms",
    yes: "Dealer's own account",
    no: "Managed by DealerDynamo",
  },
  "sms.separateSubaccount": {
    group: "texting",
    label: "Separate sub-account per store",
    help: "Managed accounts only.",
    kind: "yesNo",
    defaultValue: "false",
  },
  "sms.allowThirdPartyLeadConsent": {
    group: "texting",
    label: "Third-party lead consent",
    help: "Lets consent captured by an approved lead source count.",
    kind: "yesNo",
    defaultValue: "false",
  },
  "sms.campaignPerRooftop": {
    group: "texting",
    label: "Texting campaign per store",
    help: "A separate texting campaign for each store.",
    kind: "yesNo",
    defaultValue: "false",
    unsupported: true,
  },
  "email.included": {
    group: "email",
    label: "Email included",
    help: "Whether the contract covers email at all.",
    kind: "yesNo",
    defaultValue: "false",
  },
  "email.monthlyAllowance": {
    group: "email",
    label: "Monthly email allowance",
    help: "Each store's emails per calendar month. Automated and marketing email stops at the allowance. 0 means no limit.",
    kind: "count",
    defaultValue: "0",
    allowance: { channel: "Email", unit: "emails" },
  },
  "email.dealerOwnedAccount": {
    group: "email",
    label: "Account",
    help: "Who owns the SendGrid account. Set for the whole group.",
    kind: "yesNo",
    defaultValue: "false",
    groupOnly: true,
    account: "Email",
    yes: "Dealer's own account",
    no: "Managed by DealerDynamo",
  },
  "allowance.blockEssential": {
    group: "allowance",
    label: "Block essential messages too",
    help: "When the allowance is used up, also stop replies and transactional messages. No means only automated and marketing sends stop.",
    kind: "yesNo",
    defaultValue: "false",
  },
};

/** The catalog keys in display order (the order above). */
export const limitKeys: readonly string[] = Object.keys(limitCatalog);

/** The definition of `key`, or undefined for a key the console does not know. */
export function limitDefinition(key: string): LimitDefinition | undefined {
  return Object.hasOwn(limitCatalog, key) ? limitCatalog[key] : undefined;
}

/** The largest count the server accepts (a 32-bit whole number). */
export const maxCount = 2_147_483_647;
