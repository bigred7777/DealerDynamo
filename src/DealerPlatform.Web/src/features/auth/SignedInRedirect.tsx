import { Navigate } from "react-router";
import { destinationFor } from "../../app/returnPath";
import { useAuth } from "../../app/useAuth";

/**
 * On the sign-in pages: once the person is signed in (after the last step, or on arriving already signed in), sends them to the
 * page they were on when their session ended, if that page suits their account, else to their start page.
 */
export function SignedInRedirect() {
  const { state } = useAuth();
  if (state === "staff" || state === "dealerUser") {
    return <Navigate to={destinationFor(state)} replace />;
  }
  return null;
}
