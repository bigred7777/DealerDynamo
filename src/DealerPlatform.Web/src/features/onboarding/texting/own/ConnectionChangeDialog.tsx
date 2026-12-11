import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useForm, useWatch } from "react-hook-form";
import { z } from "zod";
import type { ApiClient } from "../../../../api/client";
import { ifMatchFromRowVersion } from "../../../../api/etag";
import { ApiError, reasonCodeOf, toApiError } from "../../../../api/problem";
import { isSessionEnded } from "../../../../api/queryClient";
import { useAppMutation } from "../../../../api/useAppMutation";
import { useSingleFlight } from "../../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Dialog, Field, maxReasonLength, TextArea, useToast } from "../../../../ui";
import { useOptionalActionStore } from "../../actionStore";
import styles from "../../Onboarding.module.css";
import { useStepError } from "../../reasonChannel";
import { ReasonLines } from "../../ReasonLines";
import type { Connection } from "../../types";
import { connectionsKey } from "../../useOnboarding";

const reasonSchema = z.object({
  reason: z.string().trim().min(1, { error: "Enter a reason." }).max(500, { error: "Enter a reason of at most 500 characters." }),
});
type ReasonValues = z.input<typeof reasonSchema>;

/** What the write is handed: the reason (trimmed), the connection as pinned, and the `If-Match` header of that version. */
export interface ConnectionChange {
  reason: string;
  connection: Connection;
  header: { "If-Match": string };
}

export interface ConnectionChangeDialogProps {
  tenantId: string;
  /** The connection as it was when the dialog opened: its version is pinned then, never taken from a later read. */
  connection: Connection;
  title: string;
  confirmLabel: string;
  tone?: "primary" | "danger" | undefined;
  /** What the change means, in plain words, for the connection as pinned (shown again after a Reload). */
  explain: (connection: Connection) => ReactNode;
  reasonHelp: string;
  /**
   * Whether the change still applies to the connection as pinned: undefined when it does, else why not (shown instead of `explain`,
   * and no write is possible). Checked on the version pinned at opening, after every Reload, and again at confirm.
   */
  allowed?: ((connection: Connection) => string | undefined) | undefined;
  /** The one write, through the `api` it is handed. */
  send: (api: ApiClient, change: ConnectionChange) => Promise<{ error?: unknown; response: Response }>;
  /** The toast after a change that went through. */
  doneMessage: string;
  /** The person's own change to a step (its key and the words it will read): said by the toast, not by the rail too. */
  expect?: { key: string; words: string } | undefined;
  onClose: () => void;
  /** After a change that went through and the connections were read again. */
  onDone: () => void;
}

/**
 * A change to a dealer's own connection that needs a reason (switching it on or off, the STOP-reply setting): `If-Match` is the
 * version from when the dialog opened. 412 or 428: someone changed the connection meanwhile; nothing changed, the reason stays, and
 * "Reload" pins the current version (and shows what it now says) for another try. The server's refusals are said in plain words in
 * the dialog. A result that cannot be confirmed says so, and the connections are read again.
 */
export function ConnectionChangeDialog({
  tenantId,
  connection,
  title,
  confirmLabel,
  tone = "primary",
  explain,
  reasonHelp,
  allowed,
  send,
  doneMessage,
  expect,
  onClose,
  onDone,
}: ConnectionChangeDialogProps) {
  const describeStepError = useStepError();
  const queryClient = useQueryClient();
  const toast = useToast();
  const store = useOptionalActionStore();
  const runOnce = useSingleFlight();
  const formId = useId();
  const [pinned, setPinned] = useState(connection);
  const [problem, setProblem] = useState<{ id: number; title: string; code?: string | undefined; stale?: boolean } | undefined>(undefined);
  const [reloaded, setReloaded] = useState(false);
  const bannerRef = useRef<HTMLDivElement>(null);
  const reasonRef = useRef<HTMLParagraphElement>(null);
  const [focusReason, setFocusReason] = useState(0);
  useEffect(() => {
    if (focusReason > 0) reasonRef.current?.focus();
  }, [focusReason]);
  useEffect(() => {
    if (problem !== undefined) bannerRef.current?.focus();
  }, [problem]);
  const {
    register,
    handleSubmit,
    control,
    formState: { errors, isSubmitting },
  } = useForm<ReasonValues>({ resolver: zodResolver(reasonSchema), defaultValues: { reason: "" } });
  const reason = useWatch({ control, name: "reason" });
  const mutation = useAppMutation({
    gcTime: 0,
    mutationFn: async (change: ConnectionChange, { api }) => {
      const { error, response } = await send(api, change);
      if (!response.ok) throw toApiError(response, error);
    },
  });
  const busy = isSubmitting || mutation.isPending;
  const notAllowed = allowed?.(pinned);
  const show = (next: { title: string; code?: string | undefined; stale?: boolean }) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, ...next }));
  };
  const reload = async () => {
    try {
      await queryClient.refetchQueries({ queryKey: connectionsKey(tenantId) }, { throwOnError: true });
    } catch {
      // Nothing was read: the pinned version stays, and so does the Reload offer.
      show({ title: "The connection could not be read again. Try Reload again in a moment.", stale: true });
      return;
    }
    const latest = queryClient.getQueryData<Connection[]>(connectionsKey(tenantId))?.find((c) => c.id === pinned.id);
    if (latest === undefined) {
      show({ title: "This connection is no longer there. Close this window and check the step." });
      return;
    }
    setPinned(latest);
    setProblem(undefined);
    // The change no longer applies: the confirm button the person was heading for is gone, so focus goes to the explanation.
    const stillAllowed = allowed?.(latest) === undefined;
    setReloaded(stillAllowed);
    if (!stillAllowed) setFocusReason((n) => n + 1);
  };
  return (
    <Dialog
      title={title}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          {notAllowed === undefined && (
            <Button type="submit" form={formId} variant={tone} busy={busy}>
              {confirmLabel}
            </Button>
          )}
        </>
      }
    >
      <div className={styles.dialogText}>
        {problem !== undefined && (
          <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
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
              {problem.code !== undefined && <ReasonLines code={problem.code} />}
              {problem.stale === true && <p className={styles.line}>Your reason is still here.</p>}
            </Banner>
          </div>
        )}
        {reloaded && (
          <p className={styles.line} role="status">
            Reloaded. Check what it says now before you confirm.
          </p>
        )}
        {notAllowed === undefined ? (
          explain(pinned)
        ) : (
          <p ref={reasonRef} tabIndex={-1} className={styles.line} role="status">
            {notAllowed}
          </p>
        )}
        {notAllowed === undefined && (
        <form
          id={formId}
          noValidate
          onSubmit={(event) => {
            setProblem(undefined);
            void handleSubmit(async (values) => {
              await runOnce(async () => {
                // Checked again at confirm: the change must still apply to the version that will be sent.
                if (allowed?.(pinned) !== undefined) return;
                try {
                  await mutation.mutateAsync({ reason: values.reason.trim(), connection: pinned, header: ifMatchFromRowVersion(pinned.rowVersion) });
                } catch (error) {
                  if (isSessionEnded(error)) return;
                  if (!(error instanceof ApiError) || (error.status >= 500 && reasonCodeOf(error) === undefined)) {
                    void queryClient.invalidateQueries({ queryKey: connectionsKey(tenantId) });
                    show({ title: "We could not confirm whether this was changed. Close this window and check the step before you try again." });
                  } else if (error.status === 412 || error.status === 428) {
                    show({ title: "Someone changed this connection after you opened this window, so nothing was changed.", stale: true });
                  } else if (error.status === 403) {
                    show({ title: "You do not have access to change this dealer's setup. If you think you should, ask whoever manages staff accounts." });
                  } else {
                    const code = reasonCodeOf(error);
                    const fieldMessages = Object.values(error.fieldErrors ?? {}).flat();
                    show(
                      code !== undefined
                        ? { title: describeStepError(code).title, code }
                        : fieldMessages.length > 0
                          ? { title: `Nothing was changed. ${fieldMessages.join(" ")}` }
                          : { title: `Nothing was changed. ${error.message}` },
                    );
                  }
                  return;
                }
                if (expect !== undefined) store?.expectChange(expect.key, expect.words);
                await queryClient.invalidateQueries({ queryKey: connectionsKey(tenantId) });
                onDone();
                toast.show(doneMessage);
              });
            })(event);
          }}
        >
          <Field label="Reason" required help={reasonHelp} error={errors.reason?.message}>
            <TextArea {...register("reason")} />
          </Field>
          <CharacterCount value={reason} max={maxReasonLength} />
        </form>
        )}
      </div>
    </Dialog>
  );
}
