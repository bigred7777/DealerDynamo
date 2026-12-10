import { useState } from "react";
import { AuthLayout } from "../features/auth/AuthLayout";
import authStyles from "../features/auth/AuthLayout.module.css";
import { Button, Spinner } from "../ui";
import styles from "./App.module.css";
import { useAuth } from "./useAuth";

/** While the role check runs (or a session is ending): a spinner, never a page and never a redirect. */
export function LoadingPage() {
  return (
    <main className={styles.loading}>
      <Spinner label="Loading" showLabel />
    </main>
  );
}

/** A "Sign out" button that shows it is working. */
export function SignOutButton() {
  const auth = useAuth();
  const [busy, setBusy] = useState(false);
  return (
    <Button
      variant="secondary"
      busy={busy}
      onClick={() => {
        setBusy(true);
        void auth.signOut();
      }}
    >
      Sign out
    </Button>
  );
}

/**
 * The account is signed in, but neither the staff console nor the dealer app lets it in (for example a disabled account). No staff
 * or dealer data is requested; the only way on is to sign out.
 */
export function AccessDeniedPage() {
  return (
    <AuthLayout title="You cannot use this page">
      <p className={authStyles.text}>
        You are signed in, but your account does not have access to DealerDynamo right now. If you think it should, ask the person
        who manages your account.
      </p>
      <div className={authStyles.actions}>
        <SignOutButton />
      </div>
    </AuthLayout>
  );
}

/** The role check could not reach the API (network error or 5xx): say so and offer to try again, never the sign-in form. */
export function UnavailablePage() {
  const auth = useAuth();
  const [busy, setBusy] = useState(false);
  const [tries, setTries] = useState(0);
  return (
    <AuthLayout title="DealerDynamo cannot be reached right now">
      <p className={authStyles.text}>This can happen when the connection drops or the service is busy. Check your connection, then try again.</p>
      {tries > 0 && !busy && (
        <p className={authStyles.text} role="status">
          Still not reachable. Wait a moment and try again.
        </p>
      )}
      <div className={authStyles.actions}>
        <Button
          variant="primary"
          busy={busy}
          onClick={() => {
            setBusy(true);
            void auth.refresh().finally(() => {
              setBusy(false);
              setTries((count) => count + 1);
            });
          }}
        >
          Try again
        </Button>
      </div>
    </AuthLayout>
  );
}
