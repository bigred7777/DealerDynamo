import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import type { Path } from "react-hook-form";
import { ifMatch, ifMatchFromRowVersion, readEtag } from "../../../api/etag";
import { ApiError, reasonCodeOf, toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Table, useToast } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { ProviderKeyFields, type ProviderKeyFieldWords } from "../../shared/ProviderKeyFields";
import { credentialFields, type ProviderKeyValues } from "../../shared/providerKeys";
import { sendGridScopes } from "../../shared/sendGridPermissions";
import { useProviderKeyForm } from "../../shared/useProviderKeyForm";
import { useAdminArea } from "../area/AdminAreaContext";
import { adminKey, isAdminAreaLeft } from "../area/adminKeys";
import { useAdminMutation } from "../area/useAdminMutation";
import { useAdminQuery } from "../area/useAdminQuery";
import { acceptedWords, keyCodeWords, noCodeWords, nothingSavedLine, viewAsKeysNote, type KeyWords } from "./dealerKeyWords";
import type { AdminConnectionView } from "./providerCards";
import styles from "./ProvidersPage.module.css";

export interface DealerKeysFormProps {
  /** The connection as it was when the form opened: its version is pinned from it, and then only from the server's answers. */
  connection: AdminConnectionView;
  /** The section's name ("Your whole group", a store), for the form's name. */
  sectionName: string;
  /** The form is done: keys accepted (`saved`) or closed without saving. */
  onDone: (outcome: "saved" | "closed") => void;
}

/** The variables of the one write: never a key. */
interface WriteVariables {
  connectionId: string;
  ifMatch: string;
}

/** What the write answers: never a key; the connection's new version (also on a refusal that recorded it), or the refusal. */
type SecretAnswer = { ok: true; etag: string | undefined } | { ok: false; etag: string | undefined; error: ApiError };

interface Problem {
  id: number;
  tone: "bad" | "info";
  title: string;
  lines: readonly string[];
  code?: string | undefined;
  /** Offers Reload (the connection changed, or could not be read again). */
  stale?: boolean | undefined;
}

const dealerFieldWords: ProviderKeyFieldWords = {
  authToken: {
    label: "Auth Token",
    help: "From your Twilio console. Always needed: Twilio signs the messages it sends DealerDynamo with it, even when you also give an API key.",
  },
  apiKeyAdvice:
    "An API key is optional. If you give one, DealerDynamo uses it for everything it does in your Twilio account. Use a Standard API key, or leave both API key fields empty and give only the Auth Token.",
  apiKeySid: { label: "API key SID", help: "Optional. Not a secret." },
  apiKeySecret: { label: "API key secret", help: "Optional. Only with the API key SID." },
  apiKey: { label: "API key", help: "A SendGrid API key with the eight permissions listed above." },
};

const quote = (rowVersion: string | null) => (rowVersion === null ? "" : ifMatchFromRowVersion(rowVersion)["If-Match"]);
/** A reason code, as the server's are (`DealerReasonCodes.IsReasonCode`), as opposed to a sentence such as "Required.". */
const isCode = (value: string) => /^[a-z0-9-]{1,64}$/.test(value);

/**
 * The dealer's keys for one of their own provider connections (`PUT /api/admin/connections/{id}/secret`). Twilio: the Auth Token and an
 * optional API key pair; SendGrid: the API key, with the eight permissions it needs. The provider checks them before anything is stored.
 *
 * While staff view as the dealer (`canEnterKeys` false) it renders only a note: no field, no button, nothing that could send.
 *
 * The keys are never kept: the shared `useProviderKeyForm` hands them to exactly one request (a ref, emptied as the request starts;
 * the mutation's variables are the connection and the `If-Match` only, and `useAdminMutation` keeps nothing afterwards), and every
 * submit, accepted, refused or without an answer, empties the secret fields. `If-Match` comes from the version pinned when the form
 * opened; a refusal that carries a new ETag re-pins from it; 412 and 428 read the connections again and offer Reload. A background read
 * showing another version holds Save back until Reload (which empties the secret fields); the form is never closed by a read.
 */
export function DealerKeysForm(props: DealerKeysFormProps) {
  const area = useAdminArea();
  if (!area.canEnterKeys) return <p className={styles.line}>{viewAsKeysNote}</p>;
  return <KeysForm {...props} />;
}

function KeysForm({ connection, sectionName, onDone }: DealerKeysFormProps) {
  const area = useAdminArea();
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const provider = connection.provider;
  const list = useAdminQuery("/api/admin/connections", {});
  const live = list.data?.find((c) => c.id === connection.id);
  const [pin, setPin] = useState(() => ({ header: quote(connection.rowVersion), basis: undefined as string | undefined, status: connection.status }));
  const [problem, setProblem] = useState<(Problem & { focus: boolean }) | undefined>(undefined);
  const [heldFocus, setHeldFocus] = useState(false);
  const problemRef = useRef<HTMLDivElement>(null);
  const heldRef = useRef<HTMLDivElement>(null);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  const keys = useProviderKeyForm(provider);
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    formState: { errors, isSubmitting },
  } = keys.form;
  useEffect(() => {
    // Opened by the person's own press: the first field takes focus.
    setFocus(provider === "Twilio" ? "authToken" : "apiKey");
  }, [setFocus, provider]);
  useEffect(() => {
    if (problem?.focus === true) problemRef.current?.focus();
  }, [problem]);

  const gone = list.data !== undefined && (live === undefined || live.ownership !== "Dealer" || live.status === "Disabled");
  const liveHeader = live === undefined ? undefined : quote(live.rowVersion);
  // A version this form did not pin and did not just move away from (the list may not have caught up with a refusal yet).
  const stale = !gone && liveHeader !== undefined && liveHeader !== pin.header && liveHeader !== pin.basis;
  const heldNotice = gone ? "This connection can no longer take keys here." : stale ? "This connection changed since you opened the form." : "";
  useEffect(() => {
    if (!heldFocus || heldNotice === "" || heldRef.current === null) return;
    heldRef.current.focus();
    setHeldFocus(false);
  }, [heldFocus, heldNotice]);

  const write = useAdminMutation({
    mutationFn: async ({ connectionId, ifMatch: version }: WriteVariables, { api }): Promise<SecretAnswer> => {
      // The keys leave the hand-over before anything is awaited; only the request's body holds them from here.
      const credentials = keys.take();
      const { error, response } = await api.PUT("/api/admin/connections/{connectionId}/secret", {
        params: { path: { connectionId }, header: ifMatch(version) },
        body: { credentials },
      });
      return response.ok ? { ok: true, etag: readEtag(response) } : { ok: false, etag: readEtag(response), error: toApiError(response, error) };
    },
  });
  const { mutateAsync, reset: resetMutation } = write;
  const busy = isSubmitting || write.isPending;

  const show = (next: Omit<Problem, "id">, focus = true) => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus }));
  };
  const showWords = (words: KeyWords, code: string | undefined, extra: readonly string[] = [nothingSavedLine]) => {
    show({ tone: "bad", title: words.title, lines: [words.todo, ...extra], code });
  };
  const rereadConnections = () => queryClient.invalidateQueries({ queryKey: adminKey(area, "/api/admin/connections") });

  const refused = (error: ApiError) => {
    const fields = error.fieldErrors ?? {};
    const keyCode = fields["credentials"]?.[0];
    const fieldKeys = Object.keys(fields).filter((k) => credentialFields[k.toLowerCase()] !== undefined);
    if (error.status === 412 || error.status === 428) {
      show({ tone: "bad", title: "This connection changed since you opened the form, so nothing was saved.", lines: ["Reload to see it as it is now, then enter the keys again."], stale: true });
    } else if (error.status === 403) {
      show({ tone: "bad", title: "You cannot enter keys here right now.", lines: ["Nothing was saved. If you think you should be able to, ask the person who manages your account."] });
    } else if (error.status === 404) {
      show({ tone: "bad", title: "This connection is no longer there.", lines: ["Nothing was saved. Your connections have been read again."] });
    } else if (error.status >= 500 && reasonCodeOf(error) === undefined) {
      show({ tone: "bad", title: "We could not confirm whether your keys were saved.", lines: ["Your connection has been read again: check the key ending shown here before you enter the keys again."] });
    } else if (keyCode !== undefined && isCode(keyCode)) {
      showWords(keyCodeWords(keyCode, provider), keyCode);
    } else if (fields["config.accountSid"] !== undefined) {
      showWords(noCodeWords.accountSidMissing, undefined, ["Nothing was saved."]);
    } else if (fieldKeys.length > 0) {
      for (const k of fieldKeys) {
        setError(credentialFields[k.toLowerCase()] as Path<ProviderKeyValues>, { type: "server", message: "Check this value and enter it again." });
      }
      show({ tone: "bad", title: "Correct the fields marked with a problem, then enter the keys again.", lines: [nothingSavedLine] });
    } else if (error.status === 409 && error.reasonCode === undefined) {
      showWords(noCodeWords.collision, undefined, ["Nothing was saved."]);
    } else {
      const code = reasonCodeOf(error);
      showWords(keyCodeWords(code ?? "", provider), code);
    }
  };

  const onSubmit = (values: ProviderKeyValues) =>
    runOnce(async () => {
      // A third fence: the form is not rendered while viewing as the dealer, and the area refuses the write before sending.
      if (!area.canEnterKeys) return;
      setProblem(undefined);
      if (gone || stale) {
        // Nothing is sent until Reload (or Close), a separate deliberate action; what was typed stays until then.
        setHeldFocus(true);
        return;
      }
      const sent = pin.header;
      keys.prepare(values);
      let answer: SecretAnswer | undefined;
      let failure: unknown;
      try {
        answer = await mutateAsync({ connectionId: connection.id, ifMatch: sent });
      } catch (error) {
        failure = error;
      } finally {
        // Whatever happened: the keys leave the form and the mutation (the API key SID, not a secret, stays for a retry).
        keys.clearAfterSubmit(answer?.ok === true, resetMutation);
      }
      const here = mounted.current;
      if (failure !== undefined) {
        if (isSessionEnded(failure) || isAdminAreaLeft(failure)) return;
        void rereadConnections();
        if (!here) {
          toast.show(`We could not confirm whether your ${provider} keys were saved. Open Messaging providers to check.`, { tone: "bad" });
          return;
        }
        show({ tone: "bad", title: "We could not confirm whether your keys were saved.", lines: ["Your connection has been read again: check the key ending shown here before you enter the keys again."] });
        return;
      }
      if (answer === undefined) return;
      void rereadConnections();
      if (answer.ok) {
        // Outcome only when the form has gone: never a key, nor a hint the person has not seen.
        toast.show(here ? acceptedWords(provider, pin.status) : `Your ${provider} keys were accepted.`);
        if (here) onDone("saved");
        return;
      }
      if (!here) {
        toast.show(`Your ${provider} keys were not saved. Open Messaging providers to see why.`, { tone: "bad" });
        return;
      }
      const { error, etag } = answer;
      // A refusal that recorded itself on the connection carries the connection's new version: the retry uses it.
      if (etag !== undefined) setPin((p) => ({ ...p, header: etag, basis: sent }));
      refused(error);
    });

  const reload = async () => {
    keys.clearSecrets();
    const fresh = await list.refetch();
    if (!mounted.current) return;
    const latest = fresh.status === "error" ? undefined : fresh.data?.find((c) => c.id === connection.id);
    if (fresh.status === "error") {
      show({ tone: "bad", title: "The connection could not be read again.", lines: ["Try Reload again in a moment."], stale: true });
      return;
    }
    if (latest === undefined || latest.ownership !== "Dealer" || latest.status === "Disabled") {
      setProblem(undefined);
      setHeldFocus(true);
      return;
    }
    setPin({ header: quote(latest.rowVersion), basis: undefined, status: latest.status });
    show({ tone: "info", title: "Reloaded. Enter the keys again.", lines: [] });
  };

  const twilio = provider === "Twilio";
  const showHeld = heldNotice !== "" && problem?.stale !== true;
  return (
    <form
      noValidate
      autoComplete="off"
      aria-label={`${provider} keys for ${sectionName}`}
      className={styles.form}
      onSubmit={(event) => {
        // A submit refused here empties the secret fields too: nothing typed stays behind.
        void handleSubmit(onSubmit, keys.onInvalid)(event);
      }}
    >
      {/* Always present, so a change behind the form is announced once when it appears; not while a stale refusal (an alert) says it. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {showHeld ? heldNotice : ""}
      </span>
      {showHeld && (
        <div ref={heldRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            tone="warn"
            live={false}
            title={heldNotice}
            action={
              gone
                ? {
                    label: "Close",
                    onClick: () => {
                      onDone("closed");
                    },
                  }
                : {
                    label: "Reload",
                    onClick: () => {
                      void reload();
                    },
                  }
            }
          >
            <p className={styles.line}>
              {gone ? "Nothing was sent. Close this form; the page shows the connection as it is now." : "Nothing will be sent until you reload. Reload empties the key fields."}
            </p>
          </Banner>
        </div>
      )}
      {problem !== undefined && (
        <div ref={problemRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            key={problem.id}
            tone={problem.tone}
            title={problem.title}
            action={
              problem.stale === true
                ? {
                    label: "Reload",
                    onClick: () => {
                      void reload();
                    },
                  }
                : undefined
            }
          >
            {problem.lines.map((line) => (
              <p key={line} className={styles.line}>
                {line}
              </p>
            ))}
            {problem.code !== undefined && <p className={styles.line}>{`Code for support: ${problem.code}`}</p>}
          </Banner>
        </div>
      )}
        {!twilio && (
          <>
            <Table
              columns={[
                { key: "scope", header: "Permission", rowHeader: true, cell: (p: (typeof sendGridScopes)[number]) => <code>{p.scope}</code> },
                { key: "why", header: "Why", cell: (p: (typeof sendGridScopes)[number]) => p.dealerWhy },
              ]}
              rows={[...sendGridScopes]}
              rowKey={(p) => p.scope}
              caption="The permissions your SendGrid API key needs"
              empty="None."
            />
            <p className={styles.muted}>
              Give the key all eight permissions, and preferably no others. SendGrid accounts in the EU region are not supported yet: if yours is, contact
              DealerDynamo before you enter a key.
            </p>
          </>
        )}
        <ProviderKeyFields provider={provider} register={register} errors={errors} words={dealerFieldWords} adviceClassName={styles.muted} />
        {twilio && (
          <>
            <p className={styles.muted}>A Restricted API key must also be allowed to send messages. Twilio cannot confirm that until texting starts.</p>
            <p className={styles.muted}>
              After you replace your Auth Token, DealerDynamo still accepts texts and delivery reports Twilio signed with the previous one for 24 hours.
              Sending uses the new keys at once.
            </p>
          </>
        )}
        {busy && (
          <p className={styles.line} role="status">
            Checking the keys with {provider}. This can take a minute or two. Keep this page open.
          </p>
        )}
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy}>
            Check and save the keys
          </Button>
          <Button
            variant="secondary"
            disabled={busy}
            onClick={() => {
              onDone("closed");
            }}
          >
            Cancel
          </Button>
        </div>
    </form>
  );
}
