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

const linkParams = ["email", "token"] as const;

/**
 * `/account/reset-password?email=…&token=…`, the link the forgot-password email carries (the API builds it with both). Both are
 * taken out of the address bar at once and kept in memory until the password is changed.
 */
export function ResetPasswordPage() {
  const params = useLinkParams(linkParams);
  const [link, setLink] = useState<{ email: string; token: string } | undefined>(() =>
    params.email !== undefined && params.token !== undefined ? { email: params.email, token: params.token } : undefined,
  );
  const [outcome, setOutcome] = useState<"form" | "done" | "refused">(link === undefined ? "refused" : "form");
  const [problem, setProblem] = useState<NewPasswordProblem | undefined>(undefined);

  const onSubmit = async (newPassword: string) => {
    if (link === undefined) return;
    setProblem(undefined);
    const result = await send(api.POST("/api/account/password/reset", { body: { email: link.email, token: link.token, newPassword } }));
    if (result.ok) {
      setLink(undefined);
      setOutcome("done");
      return;
    }
    if (isProblem(result.error, "invalid-token")) {
      setLink(undefined);
      setOutcome("refused");
      return;
    }
    setProblem(passwordProblem(result, problem));
  };

  if (outcome === "done") {
    return (
      <AuthLayout title="Your password has been changed" step="done">
        <p className={styles.text}>Sign in with your new password. Anywhere else this account was signed in will be signed out within a minute.</p>
        <p className={styles.text}>
          <Link to={paths.signIn}>Sign in</Link>
        </p>
      </AuthLayout>
    );
  }

  if (outcome === "refused" || link === undefined) {
    return (
      <AuthLayout title="This reset link does not work" step="refused">
        <p className={styles.text}>
          The link may have expired, been used already, or been cut short by your email program. Ask for a new link and try again.
        </p>
        <ul className={styles.links}>
          <li>
            <Link to={paths.forgotPassword}>Ask for a new link</Link>
          </li>
          <li>
            <Link to={paths.signIn}>Back to sign in</Link>
          </li>
        </ul>
      </AuthLayout>
    );
  }

  return (
    <AuthLayout title="Choose a new password" step="form">
      <p className={styles.text}>
        Choose a new password for <strong>{link.email}</strong>.
      </p>
      <NewPasswordForm submitLabel="Change password" onSubmit={onSubmit} problem={problem} />
    </AuthLayout>
  );
}
