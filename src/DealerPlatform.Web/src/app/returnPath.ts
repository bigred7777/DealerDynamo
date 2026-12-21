import type { CrmAccess } from "./crmAccess";
import { paths } from "./paths";

/**
 * Where to send a person after they sign in again: the in-app page they were on when their session ended. Kept in this module's
 * memory only (never in storage or the query string), so it lasts for this page session and no longer.
 */

export type SignedInRole = "staff" | "dealerUser";

/**
 * A signed-in account: its kind, its id (the operator's account id, or the dealership user's user id) and, for a dealership user,
 * whether they are their dealer's administrator (`isTenantAdmin` from `/api/me`; left out means no) and what they may do in the CRM
 * area (`crmAccessOf`; left out means none).
 */
export interface SignedInAccount {
  role: SignedInRole;
  id: string;
  admin?: boolean | undefined;
  crm?: CrmAccess | undefined;
}

/**
 * Which part of the app an account belongs in: the staff console, the dealer administration area (a dealership user who is their
 * dealer's administrator) or the dealership's chat area (every other dealership user; administrators reach it from their menu).
 */
export type AppRole = "staff" | "dealerAdmin" | "dealerUser";

export function roleOf(account: SignedInAccount): AppRole {
  if (account.role === "staff") return "staff";
  return account.admin === true ? "dealerAdmin" : "dealerUser";
}

export interface InAppLocation {
  pathname: string;
  search: string;
  hash: string;
}

/** The start page for each kind of account (a dealership administrator's is `/admin`: see `homeFor`). */
export const homePath: Readonly<Record<SignedInRole, string>> = { staff: paths.dealers, dealerUser: paths.chat.home };

/** The start page of each part of the app. */
export const roleHome: Readonly<Record<AppRole, string>> = { ...homePath, dealerAdmin: paths.admin.overview };

/**
 * An account's start page: `/dealers` for staff, `/admin` for a dealership administrator, `/crm` (My day) for a dealership user who
 * holds `lead.read` at some store (CRM daily work design 5.1), `/chat` for any other dealership user.
 */
export function homeFor(account: SignedInAccount): string {
  const role = roleOf(account);
  if (role === "dealerUser" && account.crm === "full") return paths.crm.home;
  return roleHome[role];
}

/** First path segments the server owns (the dev proxy and the API's reserved prefixes): never app pages. */
const serverSegments: ReadonlySet<string> = new Set(["api", "ops", "openapi", "intake", "webhooks", "u", "health", "hubs"]);

let remembered: { path: string; role: SignedInRole; accountId: string | undefined } | undefined;

/**
 * True from an explicit sign-out, or from the moment the provider hands an ended session over to the guards (its arrival fallback),
 * until the next successful sign-in: guards then remember nothing, so an expiry's account-bound path is kept and nothing is saved
 * for the next person.
 */
let guardedPathsPaused = false;

/** Stops guards remembering pages until someone signs in (after an explicit sign-out, and in the arrival fallback). */
export function pauseGuardedPaths(): void {
  guardedPathsPaused = true;
}

/** Once someone has signed in (and between tests). */
export function resumeGuardedPaths(): void {
  guardedPathsPaused = false;
}

/** The path's segments, percent-decoded as the router decodes them; undefined if any segment does not decode. */
function decodedSegments(pathname: string): string[] | undefined {
  try {
    return pathname.split("/").map((segment) => decodeURIComponent(segment));
  } catch {
    return undefined;
  }
}

/** The sign-in and account pages (compared decoded and case-insensitively, as the router matches): never a place to return to. */
export function isAuthPath(pathname: string): boolean {
  const segments = decodedSegments(pathname);
  if (segments === undefined) {
    return false;
  }
  const first = segments.find((segment) => segment !== "")?.toLowerCase();
  return first === "sign-in" || first === "account";
}

/**
 * `path` (path, query string and hash) if it is safe to send the person to, else undefined. Safe means all of:
 * - no whitespace or control characters anywhere (browsers drop tabs and newlines while parsing, so "/\t/host" would become "//host");
 * - starts with exactly one "/" (not "//" or "/\"), before and after normalising;
 * - parsing it against this origin changes nothing (so no "." or ".." segments, no "%2e%2e", no backslashes) and stays on this origin;
 * - every segment percent-decodes, and once decoded it is not a sign-in or account page, does not start with a server-owned segment
 *   (`/api`, `/ops`, ...) and has no dot in its last segment (the server treats those paths as files).
 */
export function safeReturnPath(path: unknown): string | undefined {
  // Callers may pass whatever a router or history entry held.
  if (typeof path !== "string") {
    return undefined;
  }
  const startsSafely = (value: string) => value.startsWith("/") && !value.startsWith("//") && !value.startsWith("/\\");
  // eslint-disable-next-line no-control-regex
  if (!startsSafely(path) || /[\s\u0000-\u001f\u007f]/.test(path)) {
    return undefined;
  }
  let url: URL;
  try {
    url = new URL(path, globalThis.location.origin);
  } catch {
    return undefined;
  }
  const normalised = url.pathname + url.search + url.hash;
  if (url.origin !== globalThis.location.origin || normalised !== path || !startsSafely(normalised)) {
    return undefined;
  }
  const segments = decodedSegments(url.pathname);
  if (segments === undefined || isAuthPath(url.pathname)) {
    return undefined;
  }
  const named = segments.filter((segment) => segment !== "");
  const first = named[0]?.toLowerCase();
  const last = named.at(-1);
  if ((first !== undefined && serverSegments.has(first)) || (last?.includes(".") ?? false)) {
    return undefined;
  }
  return normalised;
}

/**
 * Remembers `location` to return to after the next sign-in. With `accountId` (a session that ended), it is offered only to that same
 * account signing in again. Without it (a signed-out visitor sent to sign-in by a guard), it is offered to any account of `role`.
 * Either way it is never offered to the other kind of account. An unsafe location is not remembered, and clears any earlier one.
 */
export function rememberReturnPath(location: InAppLocation, role: SignedInRole, accountId?: string): void {
  const path = safeReturnPath(location.pathname + location.search + location.hash);
  remembered = path === undefined ? undefined : { path, role, accountId };
}

/**
 * For a guard sending a signed-out visitor to sign-in: remembers `location` for any account of `role`, unless the same path is
 * already remembered for that role. Then the stored entry is kept as it is, so a path tied to the account whose session just ended
 * stays tied to it (the guard can see the signed-out state before the provider's own navigation to sign-in lands). Does nothing
 * between an explicit sign-out and the next sign-in (see `pauseGuardedPaths`).
 */
export function rememberGuardedPath(location: InAppLocation, role: SignedInRole): void {
  if (guardedPathsPaused) {
    return;
  }
  const path = safeReturnPath(location.pathname + location.search + location.hash);
  if (path !== undefined && remembered?.path === path && remembered.role === role) {
    return;
  }
  rememberReturnPath(location, role);
}

/** Whether `path` is in the dealer administration area (`/admin`, `/admin/...`; decoded and any case, as the router matches). */
export function isAdminAreaPath(path: string): boolean {
  const pathname = path.split(/[?#]/, 1)[0] ?? "";
  const first = decodedSegments(pathname)?.find((segment) => segment !== "");
  return first?.toLowerCase() === "admin";
}

/** Whether `path` is in the CRM area (`/crm`, `/crm/...`; decoded and any case, as the router matches). */
export function isCrmAreaPath(path: string): boolean {
  const pathname = path.split(/[?#]/, 1)[0] ?? "";
  const first = decodedSegments(pathname)?.find((segment) => segment !== "");
  return first?.toLowerCase() === "crm";
}

/**
 * The remembered path, if there is one for this account and it is still safe. A path into the dealer administration area is offered
 * only to an account that is an administrator now, and a path into the CRM area only to an account with CRM access now (a session's
 * own path only to that same user, as every bound path). Does not forget it: see `clearReturnPath`.
 */
export function returnPathFor(account: SignedInAccount): string | undefined {
  if (remembered === undefined || remembered.role !== account.role) {
    return undefined;
  }
  if (remembered.accountId !== undefined && remembered.accountId !== account.id) {
    return undefined;
  }
  if (isAdminAreaPath(remembered.path) && roleOf(account) !== "dealerAdmin") {
    return undefined;
  }
  if (isCrmAreaPath(remembered.path) && (account.crm ?? "none") === "none") {
    return undefined;
  }
  return safeReturnPath(remembered.path);
}

/** Where a person who has just signed in goes: the remembered path for their account, else their start page. */
export function destinationFor(account: SignedInAccount): string {
  return returnPathFor(account) ?? homeFor(account);
}

/** Forgets the remembered path (once used, on sign-out, and between tests). */
export function clearReturnPath(): void {
  remembered = undefined;
}
