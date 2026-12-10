import { zodResolver } from "@hookform/resolvers/zod";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { Link, Navigate } from "react-router";
import { z } from "zod";
import { api } from "../../api/client";
import { ApiError, toApiError } from "../../api/problem";
import { signedInAccount } from "../../app/authContext";
import { destinationFor } from "../../app/returnPath";
import { useAuth } from "../../app/useAuth";
import { Banner, Button, Checkbox, ErrorState, Field, Spinner, TextInput } from "../../ui";
import { AuthLayout } from "./AuthLayout";
import styles from "./AuthLayout.module.css";
import { CopyButton } from "./CopyButton";
import enrolStyles from "./EnrollAuthenticatorPage.module.css";
import { QrCode } from "./QrCode";
import { isProblem, send } from "./request";
import { normaliseCode } from "./secondStep";
import { paths } from "../../app/paths";

/** The setup key is a secret: this query lives only while this page shows it (gcTime 0) and is removed once it is used. */
const authenticatorKey = ["account", "authenticator"] as const;

const schema = z.object({
  code: z.string().refine((code) => /^\d{6}$/.test(normaliseCode(code)), "Enter the 6-digit code from your authenticator app."),
});
type CodeValues = z.infer<typeof schema>;

/** "ABCDEFGH" as "ABCD EFGH": easier to read and type. */
function grouped(key: string): string {
  return key.match(/.{1,4}/g)?.join(" ") ?? key;
}

/**
 * `/account/authenticator`: sets up the authenticator app. Shows the setup key (grouped, with Copy), the otpauth link as text and
 * as a QR code drawn here, then checks a code from the app. On success the API turns the session into a full one and returns the
 * recovery codes once: they are shown with Copy and a required "I have saved these" confirmation, and leaving the page drops them.
 * Reachable in the restricted session that a password-only sign-in gives an account without an authenticator.
 */
export function EnrollAuthenticatorPage() {
  const [codes, setCodes] = useState<string[] | undefined>(undefined);
  if (codes !== undefined) {
    return <RecoveryCodes codes={codes} />;
  }
  return <Setup onVerified={setCodes} />;
}

function Setup({ onVerified }: { onVerified: (codes: string[]) => void }) {
  const auth = useAuth();
  const queryClient = useQueryClient();
  const [problem, setProblem] = useState<{ id: number; title: string } | undefined>(undefined);
  const [signInAgain, setSignInAgain] = useState(false);
  const setup = useQuery({
    queryKey: authenticatorKey,
    queryFn: async () => {
      const { data, error, response } = await api.GET("/api/account/authenticator");
      if (data === undefined || !response.ok) {
        throw toApiError(response, error);
      }
      return data;
    },
    gcTime: 0,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const {
    register,
    handleSubmit,
    setValue,
    formState: { errors, isSubmitting },
  } = useForm<CodeValues>({ resolver: zodResolver(schema), defaultValues: { code: "" } });

  const failure = setup.error instanceof ApiError ? setup.error : undefined;
  if (signInAgain || failure?.status === 401) {
    return <Navigate to={paths.signIn} replace />;
  }

  const onSubmit = async ({ code }: CodeValues) => {
    setProblem(undefined);
    const result = await send(api.POST("/api/account/authenticator/verify", { body: { code: normaliseCode(code) } }));
    setValue("code", "");
    if (!result.ok) {
      if (result.error?.status === 401) {
        setSignInAgain(true);
        return;
      }
      const title = isProblem(result.error, "invalid-code")
        ? "That code is not right. Check the app and enter the code it shows now. It changes every 30 seconds."
        : isProblem(result.error, "mfa-already-enrolled")
          ? "This account already has an authenticator app set up."
          : result.message;
      setProblem({ id: (problem?.id ?? 0) + 1, title });
      return;
    }
    // The key has done its job: drop it from the cache before showing the codes.
    queryClient.removeQueries({ queryKey: authenticatorKey });
    onVerified(result.data.recoveryCodes);
  };

  let content;
  if (setup.isPending) {
    content = <Spinner label="Getting your setup key" showLabel />;
  } else if (isProblem(failure, "mfa-already-enrolled")) {
    content = (
      <Banner tone="bad" title="This account already has an authenticator app set up.">
        <Link to="/">Continue</Link>
      </Banner>
    );
  } else if (failure?.status === 403) {
    // For example a disabled user or dealer: trying again cannot help.
    content = (
      <>
        <Banner tone="bad" title="This account cannot use DealerDynamo right now.">
          The account or its dealer is not active. Ask your administrator for help.
        </Banner>
        <div className={styles.actions}>
          <Button variant="secondary" onClick={() => void auth.signOut()}>
            Sign out
          </Button>
        </div>
      </>
    );
  } else if (setup.isError) {
    // Only a failed fetch or a server error can succeed on a second try.
    const retryable = failure === undefined || failure.status >= 500;
    content = (
      <ErrorState
        title="We could not get your setup key."
        detail={setup.error.message}
        onRetry={retryable ? () => void setup.refetch() : undefined}
      />
    );
  } else {
    const { sharedKey, authenticatorUri } = setup.data;
    content = (
      <>
        {problem !== undefined && <Banner key={problem.id} tone="bad" title={problem.title} />}
        <p className={styles.text}>Your account needs an authenticator app on your phone before you can go on. It takes a few minutes.</p>
        <ol className={enrolStyles.steps}>
          <li>Install an authenticator app on your phone if you do not have one, such as Microsoft Authenticator or Google Authenticator.</li>
          <li>
            In the app, add an account and scan this QR code.
            <div className={enrolStyles.qr}>
              <QrCode value={authenticatorUri} label="QR code for setting up your authenticator app" />
            </div>
            <p className={styles.text}>If you cannot scan it, type the key into the app instead:</p>
            <p className={enrolStyles.secret}>
              <span className={enrolStyles.key}>{grouped(sharedKey)}</span> <CopyButton label="Copy key" text={sharedKey} />
            </p>
            <p className={styles.muted}>The full setup link, if your app asks for one:</p>
            <p className={enrolStyles.link}>{authenticatorUri}</p>
          </li>
          <li>
            Enter the 6-digit code the app now shows for DealerDynamo.
            <form className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
              <Field label="Code" required error={errors.code?.message}>
                <TextInput inputMode="numeric" autoComplete="one-time-code" spellCheck={false} {...register("code")} />
              </Field>
              <div className={styles.actions}>
                <Button type="submit" variant="primary" busy={isSubmitting}>
                  Check code
                </Button>
              </div>
            </form>
          </li>
        </ol>
        <p className={styles.text}>
          <Button variant="link" onClick={() => void auth.signOut()}>
            Sign out and use a different account
          </Button>
        </p>
      </>
    );
  }

  return (
    <AuthLayout title="Set up your authenticator app" step="setup">
      {content}
    </AuthLayout>
  );
}

function RecoveryCodes({ codes }: { codes: string[] }) {
  const auth = useAuth();
  const errorId = useId();
  const [saved, setSaved] = useState(false);
  const [missing, setMissing] = useState(false);
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState(false);

  if (done) {
    const account = signedInAccount(auth);
    return <Navigate to={account === undefined ? paths.signIn : destinationFor(account)} replace />;
  }

  const onContinue = async () => {
    if (!saved) {
      setMissing(true);
      return;
    }
    setBusy(true);
    await auth.refresh();
    setDone(true);
  };

  return (
    <AuthLayout title="Save your recovery codes" step="recoveryCodes">
      <p className={styles.text}>
        If you lose your phone, each of these codes lets you sign in once instead of a code from the app. Keep them somewhere safe, such as
        a password manager. They will not be shown again.
      </p>
      <ul className={enrolStyles.codes} aria-label="Recovery codes">
        {codes.map((code) => (
          <li key={code}>{code}</li>
        ))}
      </ul>
      <div>
        <CopyButton label="Copy codes" text={codes.join("\n")} />
      </div>
      <div className={styles.form}>
        <div>
          <Checkbox
            label="I have saved these"
            checked={saved}
            aria-invalid={missing && !saved ? true : undefined}
            aria-describedby={missing && !saved ? errorId : undefined}
            onChange={(event) => {
              setSaved(event.target.checked);
            }}
          />
          <div aria-live="polite">
            {missing && !saved && (
              <p id={errorId} className={enrolStyles.error}>
                Tick the box to confirm you have saved the codes.
              </p>
            )}
          </div>
        </div>
        <div className={styles.actions}>
          <Button variant="primary" busy={busy} onClick={() => void onContinue()}>
            Continue
          </Button>
        </div>
      </div>
    </AuthLayout>
  );
}
