/**
 * Where to send a person after they sign in again: the in-app page they were on when their session ended. Kept in this module's
 * memory only (never in storage or the query string), so it lasts for this page session and no longer.
 */

export type SignedInRole = "staff" | "dealerUser";

export interface InAppLocation {
  pathname: string;
  search: string;
  hash: string;
}

/** The start page for each kind of account. */
export const homePath: Readonly<Record<SignedInRole, string>> = { staff: "/dealers", dealerUser: "/welcome" };

let remembered: { path: string; role: SignedInRole } | undefined;

/** The sign-in and account pages: never a place to return to. */
export function isAuthPath(pathname: string): boolean {
  const path = pathname.toLowerCase().replace(/\/+$/, "");
  return path === "/sign-in" || path.startsWith("/sign-in/") || path === "/account" || path.startsWith("/account/");
}

/**
 * `path` as path, query string and hash if it is safe to send the person to: it starts with exactly one "/" (not "//" or "/\"),
 * has no control characters, stays on this origin once parsed, and is not a sign-in or account page. Otherwise undefined.
 */
export function safeReturnPath(path: string): string | undefined {
  if (!path.startsWith("/") || path.startsWith("//") || path.startsWith("/\\")) {
    return undefined;
  }
  // Browsers drop tabs and newlines while parsing, so "/\t/host" would become "//host".
  // eslint-disable-next-line no-control-regex
  if (/[\u0000-\u001f\u007f]/.test(path)) {
    return undefined;
  }
  let url: URL;
  try {
    url = new URL(path, globalThis.location.origin);
  } catch {
    return undefined;
  }
  if (url.origin !== globalThis.location.origin || isAuthPath(url.pathname)) {
    return undefined;
  }
  return url.pathname + url.search + url.hash;
}

/**
 * Remembers `location` to return to after the next sign-in, for the kind of account it belongs to: a path remembered for staff is
 * never offered to a dealership user, and the other way round. An unsafe location is not remembered (and clears any earlier one).
 */
export function rememberReturnPath(location: InAppLocation, role: SignedInRole): void {
  const path = safeReturnPath(location.pathname + location.search + location.hash);
  remembered = path === undefined ? undefined : { path, role };
}

/** The remembered path, if there is one for `role` and it is still safe. Does not forget it: see `clearReturnPath`. */
export function returnPathFor(role: SignedInRole): string | undefined {
  if (remembered?.role !== role) {
    return undefined;
  }
  return safeReturnPath(remembered.path);
}

/** Where a person who has just signed in goes: the remembered path for their role, else their start page. */
export function destinationFor(role: SignedInRole): string {
  return returnPathFor(role) ?? homePath[role];
}

/** Forgets the remembered path (once used, on sign-out, and between tests). */
export function clearReturnPath(): void {
  remembered = undefined;
}
