import { useEffect, useState, type ReactNode } from "react";
import { Navigate, useLocation, useNavigate } from "react-router";
import { adminAccessLostState } from "./adminAccessNotice";
import { signedInAccount } from "./authContext";
import { AccessDeniedPage, LoadingPage, UnavailablePage } from "./guardViews";
import { rememberGuardedPath, roleHome, roleOf, type AppRole, type SignedInRole } from "./returnPath";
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

/** The kind of account a page for `needs` remembers itself for (an administrator is a dealership user). */
const rememberedAs: Readonly<Record<AppRole, SignedInRole>> = { staff: "staff", dealerAdmin: "dealerUser", dealerUser: "dealerUser" };

/**
 * Shows `children` only to an account of a part of the app it admits (`needs`, one or more `AppRole`s); see `RequireStaff`. Anyone
 * else signed in goes to their own start page. The decision uses only what the role check already returned, so nothing of the page
 * renders or asks for anything first.
 *
 * For the dealer area (`needs` only "dealerAdmin") it also remembers whom it let in: if that same user is later no longer an
 * administrator (the area found out and re-read `/api/me`), they go to their start page (`/chat`) with `adminAccessLostState`, which
 * says so there. Someone who never had the right gets no such notice.
 */
function RequireRole({ needs: admits, children }: { needs: AppRole | readonly AppRole[]; children: ReactNode }) {
  const needs: readonly AppRole[] = typeof admits === "string" ? [admits] : admits;
  const adminOnly = needs.length === 1 && needs[0] === "dealerAdmin";
  const auth = useAuth();
  const account = signedInAccount(auth);
  const [admittedUser, setAdmittedUser] = useState<string | undefined>(undefined);
  if (auth.state === "loading" || auth.endingSession === true) {
    // While a session ends the provider is taking the person to sign-in itself (and decides what to remember).
    return <LoadingPage />;
  }
  if (account !== undefined) {
    const role = roleOf(account);
    if (needs.includes(role)) {
      if (adminOnly && admittedUser !== account.id) {
        // Following the auth state during render (the accepted pattern): this guard has now let this user in.
        setAdmittedUser(account.id);
      }
      return children;
    }
    const lostRight = adminOnly && role === "dealerUser" && admittedUser === account.id;
    return <Navigate to={roleHome[role]} replace state={lostRight ? adminAccessLostState : undefined} />;
  }
  switch (auth.signedOutReason) {
    case "enrollmentRequired":
      return <SendOn to={paths.authenticator} needs={rememberedAs[needs[0] ?? "dealerUser"]} />;
    case "accessDenied":
      return <AccessDeniedPage />;
    case "unavailable":
      return <UnavailablePage />;
    default:
      return <SendOn to={paths.signIn} needs={rememberedAs[needs[0] ?? "dealerUser"]} />;
  }
}

/**
 * The guard for the staff console. Staff see `children`. While the role check runs, a loading state. A dealership user goes to
 * their start page (no staff request is made or cached for them). Nobody signed in: to `/sign-in`, back to this page afterwards. A session
 * that still needs an authenticator: to enrolment. An account with no access: a plain access-denied page with sign out. The API not
 * reachable: an error with "Try again".
 */
export function RequireStaff({ children }: { children: ReactNode }) {
  return <RequireRole needs="staff">{children}</RequireRole>;
}

/**
 * The same guard for every dealership user, administrator or not: the dealership areas (`/chat` and, inside a further
 * `RequireDealerAdmin`, `/admin`). Staff go to `/dealers`, also while viewing as a dealer.
 */
export function RequireDealershipUser({ children }: { children: ReactNode }) {
  return <RequireRole needs={dealershipRoles}>{children}</RequireRole>;
}

const dealershipRoles: readonly AppRole[] = ["dealerAdmin", "dealerUser"];

/**
 * The guard for the dealer administration area (`/admin/...`): a dealership user who is their dealer's administrator
 * (`isTenantAdmin`). Any other dealership user goes to `/chat` (nothing of the area renders and no area request is made), staff
 * to `/dealers`.
 */
export function RequireDealerAdmin({ children }: { children: ReactNode }) {
  return <RequireRole needs="dealerAdmin">{children}</RequireRole>;
}
