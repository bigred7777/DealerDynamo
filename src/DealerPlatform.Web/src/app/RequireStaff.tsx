import { useEffect, type ReactNode } from "react";
import { Navigate, useLocation, useNavigate } from "react-router";
import { AccessDeniedPage, LoadingPage, UnavailablePage } from "./guardViews";
import { homePath, rememberGuardedPath, type SignedInRole } from "./returnPath";
import { useAuth } from "./useAuth";
import { paths } from "./paths";

/**
 * Sends a visitor who is not signed in (or whose authenticator is not set up yet) on to `to`, remembering the page so they come back
 * to it after signing in. The page is remembered for any account of the kind `needs`, unless the same page is already remembered (then the
 * account it is tied to is kept).
 */
function SendOn({ to, needs }: { to: string; needs: SignedInRole }) {
  const location = useLocation();
  const navigate = useNavigate();
  useEffect(() => {
    rememberGuardedPath(location, needs);
    void navigate(to, { replace: true });
  }, [location, navigate, needs, to]);
  return <LoadingPage />;
}

/** Shows `children` only to an account of the kind it `needs`; see `RequireStaff`. */
function RequireRole({ needs, children }: { needs: SignedInRole; children: ReactNode }) {
  const auth = useAuth();
  if (auth.state === "loading" || auth.endingSession === true) {
    // While a session ends the provider is taking the person to sign-in itself (and decides what to remember).
    return <LoadingPage />;
  }
  if (auth.state === needs) {
    return children;
  }
  if (auth.state === "staff" || auth.state === "dealerUser") {
    return <Navigate to={homePath[auth.state]} replace />;
  }
  switch (auth.signedOutReason) {
    case "enrollmentRequired":
      return <SendOn to={paths.authenticator} needs={needs} />;
    case "accessDenied":
      return <AccessDeniedPage />;
    case "unavailable":
      return <UnavailablePage />;
    default:
      return <SendOn to={paths.signIn} needs={needs} />;
  }
}

/**
 * The guard for the staff console. Staff see `children`. While the role check runs, a loading state. A dealership user goes to
 * `/welcome` (no staff request is made or cached for them). Nobody signed in: to `/sign-in`, back to this page afterwards. A session
 * that still needs an authenticator: to enrolment. An account with no access: a plain access-denied page with sign out. The API not
 * reachable: an error with "Try again".
 */
export function RequireStaff({ children }: { children: ReactNode }) {
  return <RequireRole needs="staff">{children}</RequireRole>;
}

/** The same guard for the dealership user's pages: staff go to `/dealers`. */
export function RequireDealerUser({ children }: { children: ReactNode }) {
  return <RequireRole needs="dealerUser">{children}</RequireRole>;
}
