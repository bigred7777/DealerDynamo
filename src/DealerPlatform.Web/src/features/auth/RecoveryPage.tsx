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
import { secondStepProblem, type SecondStepProblem } from "./secondStep";
import { SecondStepBanner } from "./SecondStepBanner";
import { endSecondStep, hasSecondStep } from "./signInFlow";
import { SignedInWithoutAccess } from "./SignedInWithoutAccess";
import { useSignInRedirect } from "./useSignInRedirect";
import { paths } from "../../app/paths";

const schema = z.object({
  code: z.string().trim().min(1, "Enter one of your recovery codes."),
});
type RecoveryValues = z.infer<typeof schema>;

/** Step two of signing in, without the phone: one of the recovery codes saved at enrolment. Each code works once. */
export function RecoveryPage() {
  const auth = useAuth();
  const redirect = useSignInRedirect();
  const [allowed] = useState(hasSecondStep);
  const [problem, setProblem] = useState<SecondStepProblem | undefined>(undefined);
  const [finished, setFinished] = useState(false);
  const {
    register,
    handleSubmit,
    setValue,
    formState: { errors, isSubmitting },
  } = useForm<RecoveryValues>({ resolver: zodResolver(schema), defaultValues: { code: "" } });

  if (redirect !== undefined) {
    return <Navigate to={redirect} replace />;
  }
  if (!allowed) {
    return <Navigate to={paths.signIn} replace />;
  }

  const onSubmit = async ({ code }: RecoveryValues) => {
    setProblem(undefined);
    const result = await send(api.POST("/api/account/login/recovery", { body: { code } }));
    if (!result.ok) {
      setProblem(secondStepProblem(result, "That recovery code is not right, or it has been used already. Each code works once.", problem));
      return;
    }
    setValue("code", "");
    endSecondStep();
    resetAntiforgery();
    await auth.refresh();
    setFinished(true);
  };

  return (
    <AuthLayout title="Use a recovery code">
      {auth.state === "loading" ? (
        <Spinner label="Checking whether you are signed in" showLabel />
      ) : (
        <>
          {problem !== undefined && <SecondStepBanner problem={problem} />}
          {problem === undefined && finished && <SignedInWithoutAccess reason={auth.signedOutReason} />}
          {problem?.kind !== "timedOut" && (
            <>
              <p className={styles.text}>
                Enter one of the recovery codes you saved when you set up your authenticator app. Each code works once.
              </p>
              <form className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
                <Field label="Recovery code" required error={errors.code?.message}>
                  <TextInput autoComplete="off" autoCapitalize="characters" spellCheck={false} {...register("code")} />
                </Field>
                <div className={styles.actions}>
                  <Button type="submit" variant="primary" busy={isSubmitting}>
                    Sign in
                  </Button>
                </div>
              </form>
              <ul className={styles.links}>
                <li>
                  <Link to={paths.twoFactor}>Use your authenticator app instead</Link>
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
