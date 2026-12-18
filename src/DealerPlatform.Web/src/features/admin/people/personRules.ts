/**
 * The People writes' rules for a name and an address, as the server checks them (`AdminEndpoints.ValidName` and `ValidEmail`), with the
 * server's own sentences, so the form says before sending what the server would say after. Never stricter than the server: where its
 * rule is wider than can be written here (the framework's own address parser), the server has the last word and its message is shown.
 */

/** The longest name, after trimming (the server's `AdminEndpoints.MaxDisplayNameLength`). */
export const maxNameLength = 100;
/** The most UTF-8 bytes of an address, after trimming: what a sign-in account can hold. */
export const maxEmailBytes = 254;

/** Control, format (invisible: U+200B, U+00AD, U+FEFF...) and line or paragraph separator characters: one UTF-16 unit at a time. */
const hiddenOrControlUnit = /^[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]$/u;
const whitespace = /\s/u;

/**
 * Whether `value` holds a hidden or control character as the server sees it: it looks at each UTF-16 unit on its own
 * (`char.GetUnicodeCategory`), so a character outside the Basic Multilingual Plane is two surrogate units and never counts, even one that
 * is a format character as a whole (the tag characters of a subdivision flag emoji). The units U+200C and U+200D are allowed when
 * `joiners` is true (names).
 */
function hasHiddenUnit(value: string, joiners: boolean): boolean {
  for (let i = 0; i < value.length; i += 1) {
    const unit = value.charCodeAt(i);
    if (unit >= 0xd800 && unit <= 0xdfff) continue;
    if (joiners && (unit === 0x200c || unit === 0x200d)) continue;
    if (hiddenOrControlUnit.test(String.fromCharCode(unit))) return true;
  }
  return false;
}

export const nameMessages = {
  empty: "Enter a name.",
  tooLong: `A name is at most ${String(maxNameLength)} characters.`,
  hidden: "A name cannot contain hidden or control characters.",
} as const;

export const emailMessages = {
  empty: "Enter an email address.",
  tooLong: "This address is too long to sign in with.",
  invalid: "Enter a valid email address, like name@example.com.",
} as const;

/**
 * Trims as .NET's `string.Trim()` does (every `char.IsWhiteSpace` at either end), so the page never refuses what the server accepts:
 * JavaScript's `trim()` keeps U+0085 (next line), which .NET trims. (JavaScript also trims U+FEFF, which .NET keeps and then refuses as
 * hidden: that only makes the page less strict, and the server's message is shown.)
 */
export function serverTrim(value: string): string {
  return value.replace(/^[\s\u0085]+|[\s\u0085]+$/gu, "");
}

/** What is wrong with a name, or undefined. Trimmed first, as the server does. */
export function nameProblem(raw: string): string | undefined {
  const name = serverTrim(raw);
  if (name.length === 0) return nameMessages.empty;
  // UTF-16 units, as the server counts (`string.Length`).
  if (name.length > maxNameLength) return nameMessages.tooLong;
  if (hasHiddenUnit(name, true)) return nameMessages.hidden;
  return undefined;
}

/** What is wrong with an address, or undefined. Trimmed first, as the server does. */
export function emailProblem(raw: string): string | undefined {
  const email = serverTrim(raw);
  if (email.length === 0) return emailMessages.empty;
  if (new TextEncoder().encode(email).length > maxEmailBytes) return emailMessages.tooLong;
  if (!isPlainAddress(email)) return emailMessages.invalid;
  return undefined;
}

/**
 * One plain mailbox: no whitespace or hidden characters, exactly one "@" with something on each side, no quoted local part, and a domain
 * name (not an IP literal in brackets, and no trailing dot). A domain that is an IP address is left to the server: which forms .NET reads
 * as one (`IPAddress.TryParse`: octal, hexadecimal, fewer than four parts) cannot be mirrored exactly here, and the page must never refuse
 * what the server accepts; the server's message is shown.
 */
function isPlainAddress(email: string): boolean {
  if (whitespace.test(email) || hasHiddenUnit(email, false)) return false;
  const at = email.indexOf("@");
  if (at <= 0 || at !== email.lastIndexOf("@") || at === email.length - 1) return false;
  const local = email.slice(0, at);
  const domain = email.slice(at + 1);
  return !(local.includes('"') || domain.startsWith("[") || domain.endsWith("."));
}
