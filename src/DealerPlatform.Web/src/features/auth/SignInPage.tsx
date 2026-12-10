import { zodResolver } from "@hookform/resolvers/zod";
import { useEffect, useId, useState } from "react";
import { useForm } from "react-hook-form";
import { Link, Navigate, useLocation, useNavigate } from "react-router";
import { z } from "zod";
import { api } from "../../api/client";
import type { SignInNotice } from "../../app/AuthProvider";
import { useAuth } from "../../app/useAuth";
import { Banner, Button, Field, Spinner, TextInput } from "../../ui";
import { AuthLayout } from "./AuthLayout";
import styles from "./AuthLayout.module.css";
import { isProblem, send } from "./request";
import { endSecondStep, startSecondStep } from "./signInFlow";
import { SignedInWithoutAccess } from "./SignedInWithoutAccess";
import { useSignInRedirect } from "./useSignInRedirect";
import { paths } from "../../app/paths";

/** The one message for a refused password step: it never says which part was wrong, or whether the address has an account. */
const genericSignInMessage = "That email or password is not right, or the account is locked.";
const tooManyAttempts = "There have been too many sign-in attempts. Wait a few minutes, then try again.";

const schema = z.object({
  email: z
    .string()
    .trim()
    .min(1, "Enter your email address.")
    .regex(/^[^\s@]+@[^\s@]+$/, "Enter an email address like name@example.com."),
  password: z.string().min(1, "Enter your password."),
});
type SignInValues = z.infer<typeof schema>;

/** Step one of signing in: email and password. Leads to the code step, to enrolment, or straight in. */
export function SignInPage() {
  const auth = useAuth();
  const redirect = useSignInRedirect();
  const navigate = useNavigate();
  const location = useLocation();
  // Read once: the router state is cleared below, so a reload does not show the notice again.
  const [notice] = useState(() => (location.state as SignInNotice | null)?.notice);
  const noticeId = useId();
  const [problem, setProblem] = useState<{ id: number; title: string } | undefined>(undefined);
  const [finished, setFinished] = useState(false);
  const {
    register,
    handleSubmit,
    setValue,
    formState: { errors, isSubmitting },
  } = useForm<SignInValues>({ resolver: zodResolver(schema), defaultValues: { email: "", password: "" } });

  // Opening this page starts a new sign-in: a second step left over from an earlier one can never be resumed.
  useEffect(() => {
    endSecondStep();
  }, []);

  const hasRouterState = location.state !== null && location.state !== undefined;
  useEffect(() => {
    if (hasRouterState) {
      void navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace: true, state: null });
    }
  }, [hasRouterState, location.pathname, location.search, location.hash, navigate]);

  if (redirect !== undefined) {
    return <Navigate to={redirect} replace />;
  }

  const onSubmit = async (values: SignInValues) => {
    setProblem(undefined);
    const result = await send(api.POST("/api/account/login", { body: { email: values.email, password: values.password } }));
    // The password is not kept once it has been sent, whatever the answer.
    setValue("password", "");
    if (!result.ok) {
      const refused = isProblem(result.error, "invalid-credentials") || isProblem(result.error, "account-locked");
      const title = refused ? genericSignInMessage : result.error?.status === 429 ? tooManyAttempts : result.message;
      setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, title }));
      return;
    }
    if (result.data.requiresTwoFactor) {
      startSecondStep();
      await navigate(paths.twoFactor);
      return;
    }
    // The browser now has a session: the antiforgery token it had, and any write still waiting, belong to the signed-out visitor.
    if (result.data.mfaEnrollmentRequired) {
      auth.sessionStarted("enrollmentRequired");
      await navigate(paths.authenticator);
      return;
    }
    auth.sessionStarted();
    await auth.refresh();
    setFinished(true);
  };

  const showNotice = auth.state !== "loading" && problem === undefined && !finished && notice !== undefined;

  return (
    <AuthLayout title="Sign in" describedBy={showNotice && notice === "sessionEnded" ? noticeId : undefined}>
      {auth.state === "loading" ? (
        <Spinner label="Checking whether you are signed in" showLabel />
      ) : (
        <>
          {problem !== undefined && <Banner key={problem.id} tone="bad" title={problem.title} />}
          {problem === undefined && finished && <SignedInWithoutAccess reason={auth.signedOutReason} />}
          {/* Plain text, no live role: it is the description of the heading, which gets focus, so it is read once as the page opens. */}
          {showNotice && notice === "sessionEnded" && (
            <p id={noticeId} className={styles.notice}>
              Your session has ended. Sign in again to carry on where you were.
            </p>
          )}
          {/* An alert, announced on its own when it appears. */}
          {showNotice && notice === "signOutIncomplete" && (
            <Banner tone="bad" title="Sign-out may not have finished on the server.">
              You are signed out on this page. To be safe, close every browser window before you leave this computer.
            </Banner>
          )}
          <form className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
            <Field label="Email address" required error={errors.email?.message}>
              <TextInput type="email" autoComplete="username" spellCheck={false} {...register("email")} />
            </Field>
            <Field label="Password" required error={errors.password?.message}>
              <TextInput type="password" autoComplete="current-password" {...register("password")} />
            </Field>
            <div className={styles.actions}>
              <Button type="submit" variant="primary" busy={isSubmitting}>
                Sign in
              </Button>
            </div>
          </form>
          <p className={styles.text}>
            <Link to={paths.forgotPassword}>Forgot your password?</Link>
          </p>
        </>
      )}
    </AuthLayout>
  );
}
