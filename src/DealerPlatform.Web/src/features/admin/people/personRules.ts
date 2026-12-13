/**
 * The People writes' rules for a name and an address, as the server checks them (`AdminEndpoints.ValidName` and `ValidEmail`), with the
 * server's own sentences, so the form says before sending what the server would say after. Never stricter than the server: where its
 * rule is wider than can be written here (the framework's own address parser), the server has the last word and its message is shown.
 */

/** The longest name, after trimming (`platform.User.DisplayName`). */
export const maxNameLength = 100;
/** The most UTF-8 bytes of an address, after trimming: what a sign-in account can hold. */
export const maxEmailBytes = 254;

/** Control, format (invisible: U+200B, U+00AD, U+FEFF...) and line or paragraph separator characters. */
const hiddenOrControl = /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u;
/** The same for names, but for U+200C and U+200D (zero-width non-joiner and joiner), which Persian and Indic names need. */
const hiddenInName = /(?![\u200c\u200d])[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u;
const whitespace = /\s/u;
/** An IPv4 address in dotted form (what the server's `IPAddress.TryParse` reads as one; it reads more, which the server then refuses). */
const dottedIpv4 = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/;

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
  if (name.length > maxNameLength) return nameMessages.tooLong;
  if (hiddenInName.test(name)) return nameMessages.hidden;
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
 * name (not an IP literal in brackets or a bare IPv4 address, and no trailing dot).
 */
function isPlainAddress(email: string): boolean {
  if (whitespace.test(email) || hiddenOrControl.test(email)) return false;
  const at = email.indexOf("@");
  if (at <= 0 || at !== email.lastIndexOf("@") || at === email.length - 1) return false;
  const local = email.slice(0, at);
  const domain = email.slice(at + 1);
  if (local.includes('"') || domain.startsWith("[") || domain.endsWith(".")) return false;
  const ip = dottedIpv4.exec(domain);
  if (ip !== null && ip.slice(1).every((part) => Number(part) <= 255)) return false;
  return true;
}
