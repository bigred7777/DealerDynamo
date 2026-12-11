import { Navigate } from "react-router";
import { AccessDeniedPage, LoadingPage, UnavailablePage } from "./guardViews";
import { signedInAccount } from "./authContext";
import { homeFor } from "./returnPath";
import { useAuth } from "./useAuth";
import { paths } from "./paths";

/** `/`: sends each person to their start page, to enrolment if it is pending, or to sign-in. */
export function HomeRedirect() {
  const auth = useAuth();
  const { state, signedOutReason, endingSession } = auth;
  const account = signedInAccount(auth);
  if (state === "loading" || endingSession === true) {
    return <LoadingPage />;
  }
  if (state === "signedOut" || account === undefined) {
    if (signedOutReason === "accessDenied") return <AccessDeniedPage />;
    if (signedOutReason === "unavailable") return <UnavailablePage />;
    return <Navigate to={signedOutReason === "enrollmentRequired" ? paths.authenticator : paths.signIn} replace />;
  }
  return <Navigate to={homeFor(account)} replace />;
}
