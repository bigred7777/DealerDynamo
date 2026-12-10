import { zodResolver } from "@hookform/resolvers/zod";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { Link, Navigate } from "react-router";
import { z } from "zod";
import { api, resetAntiforgery } from "../../api/client";
import { useAuth } from "../../app/useAuth";
import { Button, Field, Spinner, TextInput } from "../../ui";
import { AuthLayout } from "./AuthLayout";
import styles from "./AuthLayout.module.css";
import { send } from "./request";
import { normaliseCode, secondStepProblem, type SecondStepProblem } from "./secondStep";
import { SecondStepBanner } from "./SecondStepBanner";
import { endSecondStep, hasSecondStep } from "./signInFlow";
import { SignedInWithoutAccess } from "./SignedInWithoutAccess";
import { useSignInRedirect } from "./useSignInRedirect";
import { paths } from "../../app/paths";

const schema = z.object({
  code: z.string().refine((code) => /^\d{6}$/.test(normaliseCode(code)), "Enter the 6-digit code from your authenticator app."),
});
type CodeValues = z.infer<typeof schema>;

/** Step two of signing in: the 6-digit code from the authenticator app. Reachable only right after the password step. */
export function TwoFactorPage() {
  const auth = useAuth();
  const redirect = useSignInRedirect();
  // Decided once, when the page opens: a direct visit has no password step behind it.
  const [allowed] = useState(hasSecondStep);
  const [problem, setProblem] = useState<SecondStepProblem | undefined>(undefined);
  const [finished, setFinished] = useState(false);
  const {
    register,
    handleSubmit,
    setValue,
    formState: { errors, isSubmitting },
  } = useForm<CodeValues>({ resolver: zodResolver(schema), defaultValues: { code: "" } });

  if (redirect !== undefined) {
    return <Navigate to={redirect} replace />;
  }
  if (!allowed) {
    return <Navigate to={paths.signIn} replace />;
  }

  const onSubmit = async ({ code }: CodeValues) => {
    setProblem(undefined);
    const result = await send(api.POST("/api/account/login/2fa", { body: { code: normaliseCode(code), rememberMachine: false } }));
    setValue("code", "");
    if (!result.ok) {
      setProblem(secondStepProblem(result, "That code is not right. Check the app and enter the code it shows now. It changes every 30 seconds.", problem));
      return;
    }
    endSecondStep();
    resetAntiforgery();
    await auth.refresh();
    setFinished(true);
  };

  return (
    <AuthLayout title="Enter your sign-in code">
      {auth.state === "loading" ? (
        <Spinner label="Checking whether you are signed in" showLabel />
      ) : (
        <>
          {problem !== undefined && <SecondStepBanner problem={problem} />}
          {problem === undefined && finished && <SignedInWithoutAccess reason={auth.signedOutReason} />}
          {problem?.kind !== "timedOut" && (
            <>
              <p className={styles.text}>Open the authenticator app on your phone and enter the 6-digit code it shows for DealerDynamo.</p>
              <form className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
                <Field label="Code" required error={errors.code?.message}>
                  <TextInput inputMode="numeric" autoComplete="one-time-code" spellCheck={false} {...register("code")} />
                </Field>
                <div className={styles.actions}>
                  <Button type="submit" variant="primary" busy={isSubmitting}>
                    Continue
                  </Button>
                </div>
              </form>
              <ul className={styles.links}>
                <li>
                  <Link to={paths.recovery}>Use a recovery code instead</Link>
                </li>
                <li>
                  <Link to={paths.signIn} onClick={endSecondStep}>
                    Start again
                  </Link>
                </li>
              </ul>
            </>
          )}
        </>
      )}
    </AuthLayout>
  );
}
