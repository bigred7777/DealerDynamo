import { useState } from "react";
import { Link } from "react-router";
import { api } from "../../api/client";
import { AuthLayout } from "./AuthLayout";
import styles from "./AuthLayout.module.css";
import { NewPasswordForm, type NewPasswordProblem } from "./NewPasswordForm";
import { passwordProblem } from "./passwordProblem";
import { isProblem, send } from "./request";
import { useLinkParams } from "./useLinkParams";
import { paths } from "../../app/paths";

const linkParams = ["token"] as const;

/**
 * `/account/accept-invite?token=…`, the link in an invitation email. The token is taken out of the address bar at once and kept in
 * memory until the account is made. Accepting does not sign in: the person signs in next and sets up their authenticator app.
 */
export function AcceptInvitePage() {
  const params = useLinkParams(linkParams);
  const [token, setToken] = useState<string | undefined>(params.token);
  const [outcome, setOutcome] = useState<"form" | "done" | "refused" | "emailInUse">(token === undefined ? "refused" : "form");
  const [problem, setProblem] = useState<NewPasswordProblem | undefined>(undefined);

  const onSubmit = async (password: string) => {
    if (token === undefined) return;
    setProblem(undefined);
    const result = await send(api.POST("/api/account/invites/accept", { body: { token, password } }));
    if (result.ok) {
      setToken(undefined);
      setOutcome("done");
      return;
    }
    if (isProblem(result.error, "invalid-invite")) {
      setToken(undefined);
      setOutcome("refused");
      return;
    }
    if (isProblem(result.error, "email-in-use")) {
      setToken(undefined);
      setOutcome("emailInUse");
      return;
    }
    setProblem(passwordProblem(result, problem));
  };

  if (outcome === "done") {
    return (
      <AuthLayout title="Your account is ready" step="done">
        <p className={styles.text}>
          Sign in with the email address the invitation was sent to and your new password. You will then set up an authenticator app.
        </p>
        <p className={styles.text}>
          <Link to={paths.signIn}>Sign in</Link>
        </p>
      </AuthLayout>
    );
  }

  if (outcome === "emailInUse") {
    return (
      <AuthLayout title="You already have an account" step="emailInUse">
        <p className={styles.text}>
          An account already uses this email address. Sign in with it, or reset its password if you have forgotten it.
        </p>
        <ul className={styles.links}>
          <li>
            <Link to={paths.signIn}>Go to sign in</Link>
          </li>
          <li>
            <Link to={paths.forgotPassword}>Reset your password</Link>
          </li>
        </ul>
      </AuthLayout>
    );
  }

  if (outcome === "refused" || token === undefined) {
    return (
      <AuthLayout title="This invitation link does not work" step="refused">
        <p className={styles.text}>
          The invitation may have expired or was already used, or the link was cut short by your email program. Ask the person who
          invited you to send a new invitation.
        </p>
        <p className={styles.text}>
          <Link to={paths.signIn}>Go to sign in</Link>
        </p>
      </AuthLayout>
    );
  }

  return (
    <AuthLayout title="Set your password" step="form">
      <p className={styles.text}>You have been invited to DealerDynamo. Choose a password to finish making your account.</p>
      <NewPasswordForm submitLabel="Set password" onSubmit={onSubmit} problem={problem} />
    </AuthLayout>
  );
}
