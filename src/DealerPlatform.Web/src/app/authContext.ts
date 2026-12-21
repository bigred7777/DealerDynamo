import { createContext } from "react";
import type { components } from "../api/schema";
import { crmAccessOf } from "./crmAccess";
import type { SignedInAccount } from "./returnPath";

export type MeResponse = components["schemas"]["MeResponse"];

/** Who is signed in: still checking, nobody (with a full session), a platform operator, or a dealership user. */
export type AuthState = "loading" | "signedOut" | "staff" | "dealerUser";

/** The signed-in platform operator (`GET /ops/me`). The API may have no email for an account, hence null. */
export interface Operator {
  id: string;
  email: string | null;
}

/**
 * Why the state is "signedOut" when the browser does have a session, or could not tell:
 * - `enrollmentRequired`: signed in with a password, but the authenticator app is not set up yet; only `/account/authenticator`
 *   works until it is (the API answers 403 `mfa-enrollment-required` to everything else).
 * - `accessDenied`: signed in, but neither probe lets the account in (for example a disabled user or dealer: 403).
 * - `unavailable`: the API could not be reached or failed (network error or 5xx), so the state is unknown.
 * Undefined when the probes simply answered 401 (nobody is signed in).
 */
export type SignedOutReason = "enrollmentRequired" | "accessDenied" | "unavailable";

export interface AuthContextValue {
  state: AuthState;
  /** Set when `state` is "staff". */
  operator?: Operator | undefined;
  /** Set when `state` is "dealerUser". */
  user?: MeResponse | undefined;
  /** Set only when `state` is "signedOut"; see `SignedOutReason`. */
  signedOutReason?: SignedOutReason | undefined;
  /**
   * True from the moment a session ends (sign-out or expiry) until the sign-in page is shown. The provider is already taking the
   * person to sign-in (remembering the page when the session expired), so guards show a loading state instead of redirecting or
   * remembering the page themselves.
   */
  endingSession?: boolean | undefined;
  /**
   * Called by the sign-in pages the moment a sign-in succeeds (a full or a restricted session now exists): forgets the signed-out
   * visitor's antiforgery token, stops any write that began before the sign-in from being sent under the new session, and tells
   * this browser's other tabs. After a full sign-in, call `refresh()` next to load who signed in. When the sign-in answer says the
   * authenticator app must be set up first, pass "enrollmentRequired" instead: the state becomes signed out with that reason at
   * once (what the role check would answer), so the enrolment page counts as a session in progress and is ended like one.
   */
  sessionStarted(restricted?: "enrollmentRequired"): void;
  /** Runs the role check again (`GET /ops/me`, then `GET /api/me`). The state stays as it is while the check runs. */
  refresh(): Promise<void>;
  /**
   * Signs out on the server, clears the antiforgery token, and goes to `/sign-in`; the query cache is cleared on arrival there, once
   * the previous page has gone. Local state is cleared whether or not the server answered.
   */
  signOut(): Promise<void>;
  /**
   * Registers `task` to run when this tab signs out: after the realtime connection is stopped and before the logout request, while
   * the session still exists (chat clears the user's status this way). Tasks run together and are waited for at most
   * `beforeSignOutTimeoutMs`; a failure is ignored. Returns a function that unregisters it.
   */
  beforeSignOut: (task: () => Promise<void>) => () => void;
}

export const AuthContext = createContext<AuthContextValue | undefined>(undefined);

/** The signed-in account (kind, id, whether an administrator and its CRM access), or undefined when nobody is signed in. Used to tie a return path to one account. */
export function signedInAccount(value: Pick<AuthContextValue, "state" | "operator" | "user">): SignedInAccount | undefined {
  if (value.state === "staff" && value.operator !== undefined) return { role: "staff", id: value.operator.id };
  if (value.state === "dealerUser" && value.user !== undefined) {
    return { role: "dealerUser", id: value.user.userId, admin: value.user.isTenantAdmin, crm: crmAccessOf(value.user) };
  }
  return undefined;
}
