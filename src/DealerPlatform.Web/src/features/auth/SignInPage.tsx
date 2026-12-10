import { zodResolver } from "@hookform/resolvers/zod";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { Link, useLocation, useNavigate } from "react-router";
import { z } from "zod";
import { api, resetAntiforgery } from "../../api/client";
import type { SignInNotice } from "../../app/AuthProvider";
import { useAuth } from "../../app/useAuth";
import { Banner, Button, Field, Spinner, TextInput } from "../../ui";
import { AuthLayout } from "./AuthLayout";
import styles from "./AuthLayout.module.css";
import { isProblem, send } from "./request";
import { SignedInRedirect } from "./SignedInRedirect";
import { startSecondStep } from "./signInFlow";
import { SignedInWithoutAccess } from "./SignedInWithoutAccess";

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
  const navigate = useNavigate();
  const location = useLocation();
  const notice = (location.state as SignInNotice | null)?.notice;
  const [problem, setProblem] = useState<{ id: number; title: string } | undefined>(undefined);
  const [finished, setFinished] = useState(false);
  const {
    register,
    handleSubmit,
    setValue,
    formState: { errors, isSubmitting },
  } = useForm<SignInValues>({ resolver: zodResolver(schema), defaultValues: { email: "", password: "" } });

  if (auth.state === "staff" || auth.state === "dealerUser") {
    return <SignedInRedirect />;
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
      await navigate("/sign-in/two-factor");
      return;
    }
    // The browser now has a session: the antiforgery token it had belongs to the signed-out visitor.
    resetAntiforgery();
    if (result.data.mfaEnrollmentRequired) {
      await navigate("/account/authenticator");
      return;
    }
    await auth.refresh();
    setFinished(true);
  };

  return (
    <AuthLayout title="Sign in">
      {auth.state === "loading" ? (
        <Spinner label="Checking whether you are signed in" showLabel />
      ) : (
        <>
          {problem !== undefined && <Banner key={problem.id} tone="bad" title={problem.title} />}
          {problem === undefined && finished && <SignedInWithoutAccess reason={auth.signedOutReason} />}
          {problem === undefined && !finished && notice === "sessionEnded" && (
            <Banner tone="info" title="Your session has ended. Sign in again to carry on where you were." />
          )}
          {problem === undefined && !finished && notice === "signOutIncomplete" && (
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
            <Link to="/account/forgot-password">Forgot your password?</Link>
          </p>
        </>
      )}
    </AuthLayout>
  );
}
