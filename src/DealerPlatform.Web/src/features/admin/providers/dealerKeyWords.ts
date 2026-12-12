/**
 * The dealer's words for their provider keys (`/admin/providers`): every refusal of `PUT /api/admin/connections/{id}/secret` and every
 * `lastErrorCode` of `GET /api/admin/connections`, each saying what happened and what to do in Twilio or SendGrid. Coupled to the
 * server's codes by `config/dealerReasonWords.test.ts`. Pure; no provider status beyond the code shown for support.
 */

export type KeyProviderName = "Twilio" | "SendGrid";

export interface KeyWords {
  /** What happened. */
  title: string;
  /** What to do. */
  todo: string;
}

type Words = (provider: KeyProviderName) => KeyWords;

const permissionsLine = "the eight permissions listed here";

/** One entry per exact code the key write answers or the connection list shows. */
const exact: Readonly<Record<string, Words>> = {
  "twilio-auth-failed": () => ({
    title: "Twilio did not accept these keys.",
    todo: "In your Twilio console, copy the current Auth Token of your account (and, if you use one, a Standard API key and its secret), then enter them again.",
  }),
  "twilio-account-not-active": () => ({
    title: "Your Twilio account is not active.",
    todo: "Reactivate it with Twilio, then enter the keys again.",
  }),
  "twilio-account-mismatch": () => ({
    title: "Twilio answered for a different account than the one DealerDynamo connected.",
    todo: "Check that you copied the Auth Token from the Twilio account DealerDynamo set up. If you are not sure which one that is, contact DealerDynamo.",
  }),
  "twilio-key-scope-missing": () => ({
    title: "Your Twilio API key is not allowed to read your phone numbers or messaging services.",
    todo: "Create a Standard API key in Twilio, or leave both API key fields empty and enter only the Auth Token.",
  }),
  "sendgrid-auth-failed": () => ({
    title: "SendGrid did not accept this API key.",
    todo: `In SendGrid, create an API key with ${permissionsLine}, then enter it.`,
  }),
  "sendgrid-scope-missing": () => ({
    title: `This SendGrid API key is missing at least one of ${permissionsLine}.`,
    todo: "In SendGrid, give the key all eight permissions or create a new one, then enter it again.",
  }),
  "provider-unreachable": (provider) => ({
    title: `We could not reach ${provider} to check the keys.`,
    todo: "Try again in a few minutes.",
  }),
  "account-changed": (provider) => ({
    title: `These keys belong to a different ${provider} account from the one already connected.`,
    todo: "Use keys from the connected account. To move to another account, contact DealerDynamo.",
  }),
  "provider-error": () => ({
    title: "Something went wrong with this connection.",
    todo: "DealerDynamo can see the details and will follow up.",
  }),
};

/** The open families: a provider's refusal by its status, which only the code for support repeats. */
const patterns: readonly { pattern: RegExp; words: Words }[] = [
  {
    pattern: /^twilio-http-\d{1,8}$/,
    words: () => ({
      title: "Twilio refused the check for a reason we did not expect.",
      todo: "Try again in a few minutes. If it happens again, contact DealerDynamo and give them the code below.",
    }),
  },
  {
    pattern: /^sendgrid-http-\d{1,8}$/,
    words: () => ({
      title: "SendGrid refused the check for a reason we did not expect.",
      todo: "Try again in a few minutes. If it happens again, contact DealerDynamo and give them the code below.",
    }),
  },
];

export const dealerKeyCodes: readonly string[] = Object.keys(exact);
export const dealerKeyCodePatterns: readonly RegExp[] = patterns.map((p) => p.pattern);

/** Whether `code` has words of its own (not the fallback). */
export function isWordedKeyCode(code: string): boolean {
  return code in exact || patterns.some((p) => p.pattern.test(code));
}

const fallback: Words = (provider) => ({
  title: `${provider} did not accept these keys.`,
  todo: "Check the keys and try again. If it happens again, contact DealerDynamo.",
});

/** The words for a refusal code (from `errors.credentials` or `reasonCode`, or a list's `lastErrorCode`). */
export function keyCodeWords(code: string, provider: KeyProviderName): KeyWords {
  const words = exact[code] ?? patterns.find((p) => p.pattern.test(code))?.words ?? fallback;
  return words(provider);
}

/** What the channel is called in a sentence. */
export const channelWord = (provider: KeyProviderName) => (provider === "Twilio" ? "texting" : "email");

const replaceTodo = (provider: KeyProviderName) =>
  provider === "Twilio"
    ? "In your Twilio console, copy the current Auth Token of your account (and, if you use one, a Standard API key and its secret), then replace the keys here."
    : `In SendGrid, create an API key with ${permissionsLine}, then replace the key here.`;

/** The provider stopped accepting the keys saved: an AuthFailed connection (it was sending) with the auth-failed code. */
export function stoppedWorkingWords(provider: KeyProviderName): KeyWords {
  const keys = provider === "Twilio" ? "keys" : "key";
  return { title: `${provider} stopped accepting your saved ${keys}, so ${channelWord(provider)} through this connection is paused.`, todo: replaceTodo(provider) };
}

/** Said first on an AuthFailed connection whose last code is not the auth-failed one: sending is paused either way. */
export function pausedLine(provider: KeyProviderName): string {
  return `${provider === "Twilio" ? "Texting" : "Email"} through this connection is paused.`;
}

/** The provider refused the keys when they were last checked, on a Draft connection (never switched on, so nothing was paused). */
export function notAcceptedWords(provider: KeyProviderName): KeyWords {
  return { title: provider === "Twilio" ? "Twilio did not accept the keys last checked." : "SendGrid did not accept the key last checked.", todo: replaceTodo(provider) };
}

/** The refusals that carry no code. */
export const noCodeWords = {
  accountSidMissing: {
    title: "DealerDynamo has not finished setting up this connection, so your keys cannot be checked yet.",
    todo: "Contact DealerDynamo.",
  },
  collision: {
    title: "Another connection is in the way, so these keys cannot be used yet.",
    todo: "Contact DealerDynamo.",
  },
} satisfies Record<string, KeyWords>;

/** Said with every refusal: whether earlier keys are still in use. */
export const nothingSavedLine = "Nothing was saved. Any keys saved before stay in use.";
/** Said for a list's code when keys are still in use. */
export const lastKeysRefusedLine = "Your last keys were not accepted. The keys saved before stay in use.";
/** Said for a list's code when no key was ever saved. */
export const firstKeysRefusedLine = "Your last keys were not accepted.";

/** The success toast, by the connection's status when the form opened. */
export function acceptedWords(provider: KeyProviderName, status: string): string {
  if (status === "Draft") return "Your keys were accepted. DealerDynamo will switch this on.";
  if (status === "AuthFailed") return `Your ${provider} keys were accepted. ${channelWord(provider) === "texting" ? "Texting" : "Email"} through this connection works again.`;
  if (status === "Active") return `Your ${provider} keys were accepted and are in use.`;
  return `Your ${provider} keys were accepted.`;
}

/** The note shown in place of key entry while staff view as the dealer (the mockup's words). */
export const viewAsKeysNote = "While staff are viewing as you, keys can't be entered or replaced here. Staff replace keys from the staff console.";

/** Every sentence above that a dealer can read for a refusal or a code, for the voice check. */
export function allDealerKeyWords(): string[] {
  const providers: KeyProviderName[] = ["Twilio", "SendGrid"];
  const sets: KeyWords[] = [
    ...providers.flatMap((p) => dealerKeyCodes.map((code) => keyCodeWords(code, p))),
    ...providers.flatMap((p) => patterns.map((entry) => entry.words(p))),
    ...providers.map((p) => fallback(p)),
    ...providers.map((p) => stoppedWorkingWords(p)),
    ...providers.map((p) => notAcceptedWords(p)),
    ...Object.values(noCodeWords),
  ];
  return [
    ...sets.flatMap((w) => [w.title, w.todo]),
    nothingSavedLine,
    lastKeysRefusedLine,
    firstKeysRefusedLine,
    ...providers.map((p) => pausedLine(p)),
    ...providers.flatMap((p) => ["Draft", "Active", "AuthFailed", "Disabled"].map((s) => acceptedWords(p, s))),
  ];
}
