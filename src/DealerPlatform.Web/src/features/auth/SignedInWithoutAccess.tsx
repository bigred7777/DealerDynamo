import type { SignedOutReason } from "../../app/authContext";
import { Banner } from "../../ui";

/**
 * Shown when every sign-in step succeeded but the role check still finds no usable session: the account is not allowed in (for
 * example a disabled user or dealer), or the API could not be reached.
 */
export function SignedInWithoutAccess({ reason }: { reason: SignedOutReason | undefined }) {
  if (reason === "accessDenied") {
    return (
      <Banner tone="bad" title="This account cannot use DealerDynamo right now.">
        Your password and code were right, but the account or its dealer is not active. Ask your administrator for help.
      </Banner>
    );
  }
  return (
    <Banner tone="bad" title="We could not finish signing you in.">
      Check your connection and try again in a few minutes.
    </Banner>
  );
}
