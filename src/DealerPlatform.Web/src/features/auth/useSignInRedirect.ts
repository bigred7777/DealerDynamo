import { signedInAccount } from "../../app/authContext";
import { destinationFor } from "../../app/returnPath";
import { useAuth } from "../../app/useAuth";
import { paths } from "../../app/paths";

/**
 * Where the sign-in pages send the person instead of showing themselves, or undefined to stay:
 * - signed in (after the last step, or on arriving already signed in): the page they were on when this same account's session
 *   ended, else their start page;
 * - a restricted session (password done, authenticator not set up yet): the enrolment page, the only page it can use.
 */
export function useSignInRedirect(): string | undefined {
  const auth = useAuth();
  const account = signedInAccount(auth);
  if (account !== undefined) {
    return destinationFor(account);
  }
  if (auth.state === "signedOut" && auth.signedOutReason === "enrollmentRequired") {
    return paths.authenticator;
  }
  return undefined;
}
