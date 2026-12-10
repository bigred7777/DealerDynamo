import { useEffect } from "react";
import { Navigate } from "react-router";
import { Spinner } from "../ui";
import styles from "./App.module.css";
import { homePath } from "./returnPath";
import { useAuth } from "./useAuth";

/** A page Task 7 replaces: only its heading, so sign-in can land somewhere real. */
function Placeholder({ title }: { title: string }) {
  useEffect(() => {
    document.title = `${title} | DealerDynamo`;
  }, [title]);
  return (
    <main className={styles.shell}>
      <h1 className={styles.title}>{title}</h1>
    </main>
  );
}

/** `/dealers`: where staff land. Placeholder until Task 7. */
export function DealersPlaceholder() {
  return <Placeholder title="Dealers" />;
}

/** `/welcome`: where a dealership user lands. Placeholder until Task 7. */
export function WelcomePlaceholder() {
  return <Placeholder title="Welcome" />;
}

/** `/`: sends each person to their start page, to enrolment if it is pending, or to sign-in. */
export function HomeRedirect() {
  const { state, signedOutReason } = useAuth();
  if (state === "loading") {
    return (
      <main className={styles.shell}>
        <Spinner label="Loading" showLabel />
      </main>
    );
  }
  if (state === "signedOut") {
    return <Navigate to={signedOutReason === "enrollmentRequired" ? "/account/authenticator" : "/sign-in"} replace />;
  }
  return <Navigate to={homePath[state]} replace />;
}
