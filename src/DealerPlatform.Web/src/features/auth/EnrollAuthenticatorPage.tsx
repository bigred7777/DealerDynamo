import { zodResolver } from "@hookform/resolvers/zod";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { Link, Navigate } from "react-router";
import { z } from "zod";
import { api } from "../../api/client";
import { ApiError, toApiError } from "../../api/problem";
import { signedInAccount } from "../../app/authContext";
import { LoadingPage } from "../../app/guardViews";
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
 *
 * Whenever the server's session changes under this page (the code is accepted, or the account turns out to be set up already) the
 * role check runs at once, so the rest of the app never works from a "still to enrol" state that is no longer true. This page does
 * not move on because of that: the recovery codes stay until the person confirms they have saved them.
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
  // The account has an authenticator already, so the session is not (or no longer) the restricted one the app may believe it is:
  // find out who is signed in, so "Continue" leads somewhere. `checked` turns true when that answer is in.
  const alreadyEnrolled = isProblem(failure, "mfa-already-enrolled");
  const [checked, setChecked] = useState(false);
  const asked = useRef(false);
  useEffect(() => {
    // Once: `auth` is a new object after every check, this one included.
    if (!alreadyEnrolled || asked.current) return;
    asked.current = true;
    void auth.refresh().finally(() => {
      setChecked(true);
    });
  }, [alreadyEnrolled, auth]);

  if (signInAgain || failure?.status === 401) {
    // A session that ended here: the provider is already taking the person to sign-in, with the reason. Navigating from here
    // as well would replace that and lose the reason.
    if (auth.endingSession === true) {
      return <LoadingPage />;
    }
    // Nobody was signed in to begin with.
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
      if (isProblem(result.error, "mfa-already-enrolled")) {
        // Set up elsewhere in the meantime: the session's standing may have changed with it. Reading the setup again gives its
        // "already set up" answer, so the page shows that state and its way on (not a form that can never succeed).
        void auth.refresh();
        void setup.refetch();
      }
      return;
    }
    // The key has done its job. The codes page drops it from the cache once this one, which still watches it, has gone.
    onVerified(result.data.recoveryCodes);
    // The session is a full one from this moment: bring the app's state up to date now, not when "Continue" is pressed. The
    // codes stay on screen: this page does not redirect on the answer.
    void auth.refresh();
  };

  const account = signedInAccount(auth);

  let content;
  if (setup.isPending) {
    content = <Spinner label="Getting your setup key" showLabel />;
  } else if (isProblem(failure, "mfa-already-enrolled")) {
    content = (
      <>
        <Banner tone="bad" title="This account already has an authenticator app set up.">
          {account !== undefined && <Link to={destinationFor(account)}>Continue</Link>}
        </Banner>
        {account === undefined && !checked && <Spinner label="Checking who is signed in" showLabel />}
        {account === undefined && checked && (
          // The role check does not let this session in either (for example it is still a restricted one): the way on is to sign in again.
          <div className={styles.actions}>
            <Button variant="secondary" onClick={() => void auth.signOut()}>
              Sign out and sign in again
            </Button>
          </div>
        )}
      </>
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
  const queryClient = useQueryClient();
  // Removed here, after the setup step has unmounted: removing it under a mounted query would fetch the key again.
  useEffect(() => {
    queryClient.removeQueries({ queryKey: authenticatorKey });
  }, [queryClient]);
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
    // Already brought up to date after the code was accepted: a refresh now could only fail (a passing server error would read as
    // signed out and send a signed-in person to sign-in).
    if (signedInAccount(auth) === undefined) await auth.refresh();
    setDone(true);
  };

  return (
    <AuthLayout title="Save your recovery codes" step="recoveryCodes">
      <p className={styles.text}>
        If you lose your phone, each of these codes lets you sign in once instead of a code from the app. Keep them somewhere safe, such as
        a password manager. They will not be shown again.
        If you leave or reload this page before saving them, they are lost.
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
