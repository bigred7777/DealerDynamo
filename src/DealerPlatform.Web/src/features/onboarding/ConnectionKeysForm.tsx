import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import type { Path } from "react-hook-form";
import { ifMatch, ifMatchFromRowVersion, readEtag } from "../../api/etag";
import { ApiError, reasonCodeOf, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useAuth } from "../../app/useAuth";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, useToast } from "../../ui";
import { ProviderKeyFields, type ProviderKeyFieldWords } from "../shared/ProviderKeyFields";
import type { ProviderKeyValues } from "../shared/providerKeys";
import { useProviderKeyForm } from "../shared/useProviderKeyForm";
import { useDealerTenantId } from "../dealers/useDealer";
import { useOptionalActionStore } from "./actionStore";
import { credentialFields, storedKeyWords } from "./connectionKeys";
import styles from "./Onboarding.module.css";
import { useStepError } from "./reasonChannel";
import { ReasonLines } from "./ReasonLines";
import type { Connection } from "./types";
import { connectionsKey } from "./useOnboarding";

export interface ConnectionKeysFormProps {
  provider: "Twilio" | "SendGrid";
  /** The dealer's own connection. Its version is pinned when the form opens, and then only by the server's answers. */
  connection: Connection;
  /** Called after keys were accepted and stored, and the connections read again. */
  onSaved: () => void;
  /** Offered as "Cancel" when given (replacing keys that are already stored). */
  onCancel?: (() => void) | undefined;
  /** The wizard step the keys complete and the words it will read after a save: said by the toast, not by the rail too. */
  expect?: { key: string; words: string } | undefined;
}

/** What the write answers: never a key; the connection's new version (also on a refusal that recorded it), or the refusal. */
type SecretAnswer = { ok: true; etag: string | undefined } | { ok: false; etag: string | undefined; error: ApiError };

interface Problem {
  id: number;
  title: string;
  code?: string | undefined;
  lines?: readonly string[] | undefined;
  stale?: boolean | undefined;
}

/** The staff console's words for the shared key fields. */
const staffFieldWords: ProviderKeyFieldWords = {
  authToken: { label: "Auth Token", help: "From the dealer's Twilio console. Always needed: Twilio signs the messages it sends us with it." },
  apiKeyAdvice: "An API key is optional. Use a Standard API key, or leave both API key fields empty and give only the Auth Token.",
  apiKeySid: { label: "API key SID", help: "Optional. Not a secret." },
  apiKeySecret: { label: "API key secret", help: "Optional. Only with the API key SID." },
  apiKey: { label: "API key", help: "A SendGrid API key with the eight permissions listed on this step." },
};

/**
 * The keys of a dealer's own provider account (`opsPutConnectionSecret`, `If-Match`). Twilio: the Auth Token (required) and an optional
 * API key SID and secret; SendGrid: the API key. The provider checks them before anything is stored.
 *
 * A stored key shows only "Key ending 1234, set 9 Dec 2026 by you, verified": no key is ever returned or shown.
 *
 * The keys are never kept: the inputs are `type="password"` with `autocomplete="new-password"` (the API key SID, not a secret, is
 * plain text with `autocomplete="off"`),
 * and the secret fields are emptied after every submit, accepted or not (the API key SID stays after a refusal, for the retry). They
 * are not the mutation's variables (only the `If-Match` value is): they sit in a ref for the one request and are taken out of it as it
 * is sent, so the query cache, the mutation cache, the address and storage never hold them, and nothing logs them.
 *
 * A refusal says why in plain words (the code from `errors.credentials`, or `account-changed`) and the retry uses the version the
 * refusal carries (it recorded the refusal on the connection). 412 or 428: changed meanwhile, "Reload" pins the current version. A
 * result that cannot be confirmed says so and reads the connections again.
 */
export function ConnectionKeysForm({ provider, connection, onSaved, onCancel, expect }: ConnectionKeysFormProps) {
  const describeStepError = useStepError();
  const tenantId = useDealerTenantId();
  const queryClient = useQueryClient();
  const toast = useToast();
  const store = useOptionalActionStore();
  const { operator } = useAuth();
  const runOnce = useSingleFlight();
  const formId = useId();
  const [header, setHeader] = useState(() => ifMatchFromRowVersion(connection.rowVersion)["If-Match"]);
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const problemRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (problem !== undefined) problemRef.current?.focus();
  }, [problem]);
  // The keys for the one request in flight: put aside just before it, taken out as it is sent (`useProviderKeyForm`).
  const keys = useProviderKeyForm(provider);
  const {
    register,
    handleSubmit,
    setError,
    formState: { errors, isSubmitting },
  } = keys.form;
  const mutation = useAppMutation({
    gcTime: 0,
    mutationFn: async (ifMatchValue: string, { api }): Promise<SecretAnswer> => {
      const credentials = keys.take();
      const { error, response } = await api.PUT("/ops/tenants/{tenantId}/connections/{connectionId}/secret", {
        params: { path: { tenantId, connectionId: connection.id }, header: ifMatch(ifMatchValue) },
        body: { credentials },
      });
      return response.ok ? { ok: true, etag: readEtag(response) } : { ok: false, etag: readEtag(response), error: toApiError(response, error) };
    },
  });
  const { mutateAsync, reset: resetMutation } = mutation;
  const busy = isSubmitting || mutation.isPending;
  const show = (next: Omit<Problem, "id">) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, ...next }));
  };
  const refreshConnections = () => queryClient.invalidateQueries({ queryKey: connectionsKey(tenantId) });

  const onSubmit = (values: ProviderKeyValues) =>
    runOnce(async () => {
      setProblem(undefined);
      keys.prepare(values);
      let answer: SecretAnswer | undefined;
      let failure: unknown;
      try {
        answer = await mutateAsync(header);
      } catch (error) {
        failure = error;
      } finally {
        // Whatever happened: the keys leave the form and the mutation (the API key SID, not a secret, stays for a retry).
        keys.clearAfterSubmit(answer?.ok === true, resetMutation);
      }
      if (failure !== undefined) {
        if (isSessionEnded(failure)) return;
        void refreshConnections();
        show({
          title: "We could not confirm whether the keys were saved.",
          lines: ["The connection has been read again: check the stored key shown here before you enter the keys again."],
        });
        return;
      }
      if (answer === undefined) return;
      if (answer.ok) {
        if (expect !== undefined) store?.expectChange(expect.key, expect.words);
        await refreshConnections();
        toast.show(`The keys were checked with ${provider} and saved.`);
        onSaved();
        return;
      }
      const { error, etag } = answer;
      // A refusal that recorded itself on the connection carries the connection's new version: the retry uses it.
      if (etag !== undefined) setHeader(etag);
      void refreshConnections();
      const keyCode = error.fieldErrors?.["credentials"]?.[0];
      const fieldKeys = Object.keys(error.fieldErrors ?? {}).filter((k) => credentialFields[k.toLowerCase()] !== undefined);
      if (error.status === 412 || error.status === 428) {
        show({ title: "Someone changed this connection after you opened the form, so nothing was stored.", stale: true });
      } else if (error.status === 403) {
        show({ title: "You do not have access to change this dealer's keys. If you think you should, ask whoever manages staff accounts." });
      } else if (error.status === 404) {
        show({ title: "This connection is no longer there. Refresh the page." });
      } else if (error.status >= 500 && reasonCodeOf(error) === undefined) {
        show({
          title: "We could not confirm whether the keys were saved.",
          lines: ["The connection has been read again: check the stored key shown here before you enter the keys again."],
        });
      } else if (keyCode !== undefined) {
        show({ title: describeStepError(keyCode).title, code: keyCode, lines: ["Nothing was stored. Keys stored before stay in use."] });
      } else if (fieldKeys.length > 0) {
        for (const k of fieldKeys) {
          setError(credentialFields[k.toLowerCase()] as Path<ProviderKeyValues>, { type: "server", message: "Check this value and enter it again." });
        }
        show({ title: "Correct the fields marked with a problem, then enter the keys again." });
      } else {
        const code = reasonCodeOf(error);
        show(code === undefined ? { title: `Nothing was stored. ${error.message}` } : { title: describeStepError(code).title, code, lines: ["Nothing was stored."] });
      }
    });

  const reload = async () => {
    try {
      await queryClient.refetchQueries({ queryKey: connectionsKey(tenantId) }, { throwOnError: true });
    } catch {
      // Nothing was read: the version stays as it was, so the keys could not be stored yet.
      show({ title: "The connection could not be read again. Try Reload again in a moment.", stale: true });
      return;
    }
    const latest = queryClient.getQueryData<Connection[]>(connectionsKey(tenantId))?.find((c) => c.id === connection.id);
    if (latest === undefined) {
      show({ title: "This connection is no longer there. Refresh the page." });
      return;
    }
    setHeader(ifMatchFromRowVersion(latest.rowVersion)["If-Match"]);
    setProblem(undefined);
    toast.show("Reloaded. Enter the keys again.");
  };

  const stored = storedKeyWords(connection, operator?.id);
  return (
    <div className={styles.inputs}>
      <p className={styles.line}>{stored ?? "No keys are stored yet."}</p>
      {problem !== undefined && (
        <div ref={problemRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            key={problem.id}
            tone="bad"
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
            {problem.lines?.map((line) => (
              <p key={line} className={styles.line}>
                {line}
              </p>
            ))}
            {problem.code !== undefined && <ReasonLines code={problem.code} />}
          </Banner>
        </div>
      )}
      <form
        id={formId}
        noValidate
        autoComplete="off"
        aria-label={`${provider} keys`}
        className={styles.inputs}
        onSubmit={(event) => {
          // A submit refused here empties the secret fields too: nothing typed stays behind.
          void handleSubmit(onSubmit, keys.onInvalid)(event);
        }}
      >
        <ProviderKeyFields provider={provider} register={register} errors={errors} words={staffFieldWords} adviceClassName={styles.muted} />
        {busy && (
          <p className={styles.line} role="status">
            Checking the keys with {provider}. This can take a minute or two. Keep this page open.
          </p>
        )}
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy}>
            Check and save the keys
          </Button>
          {onCancel !== undefined && (
            <Button variant="secondary" disabled={busy} onClick={onCancel}>
              Cancel
            </Button>
          )}
        </div>
      </form>
    </div>
  );
}
