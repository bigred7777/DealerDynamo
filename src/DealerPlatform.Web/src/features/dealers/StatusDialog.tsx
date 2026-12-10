import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ApiError, problemType, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { describeReason } from "../../api/reasonCodes";
import { useAppMutation } from "../../api/useAppMutation";
import type { components } from "../../api/schema";
import { formatUtcDate, utcDayOf, utcDayToInstant } from "../../app/dates";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, Dialog, Field, TextArea, TextInput, useToast } from "../../ui";
import shared from "../../ui/shared.module.css";
import {
  maxReasonLength,
  statusChangedMessage,
  statusChangeText,
  statusFormSchema,
  trialEndMessage,
  type StatusFormValues,
  type TenantStatus,
} from "./statusChanges";
import styles from "./StatusDialog.module.css";
import { dealerKey, type TenantDetail } from "./useDealer";

type StatusRequest = components["schemas"]["OpsStatusRequest"];

export interface StatusDialogProps {
  tenant: TenantDetail;
  /** The status to give the dealer. */
  target: TenantStatus;
  /** The current time, for the trial end rule. Tests pass a fixed one; the app leaves it out (read when the form is checked). */
  now?: Date | undefined;
  /** Cancel, Close or Escape (never while saving). */
  onClose: () => void;
  /** The change was saved; the dialog has done its toast and cache work, and the caller closes it and places focus. */
  onChanged: (target: TenantStatus) => void;
}

interface Problem {
  id: number;
  lines: string[];
  /** Move focus to the banner (when no field has an error to take it). */
  focus: boolean;
}

/** Characters left at which the count is announced (politely, once per step, not on every keystroke). */
function countStep(left: number): number | undefined {
  if (left < 0) return -1;
  if (left === 0) return 0;
  if (left <= 10) return 10;
  if (left <= 25) return 25;
  if (left <= 50) return 50;
  return undefined;
}

function emptyingRemoves(trialEnd: string): string {
  return `Emptying it removes the current end date, ${formatUtcDate(trialEnd)}.`;
}

function countAnnouncement(left: number): string {
  if (left < 0) return `${String(-left)} characters too many`;
  return left === 1 ? "1 character left" : `${String(left)} characters left`;
}

/**
 * Changing a dealer's account status (`setTenantStatus`, POST /ops/tenants/{tenantId}/status: `{ status, reason, trialEndsAt? }`,
 * 204, no `If-Match`). One dialog for every target status: it says in plain words what will happen (staff guide sections 1 and 2),
 * asks for a reason (1 to 500 characters after trimming, with a count announced politely when 50 or fewer remain), for Trial an
 * optional end date (a day after today; empty removes the date; pre-filled with the current one), and for Close the dealer's name
 * typed exactly before the button is enabled.
 *
 * Saved: the dealer's cache entry takes the new status at once, every `["tenants"]` query is invalidated (the dealer and the
 * lists), a toast names what changed, and `onChanged` lets the caller close the dialog and place focus. Refused: the dialog stays
 * open with everything typed and says why in a Banner inside it (field refusals on their fields); a 409 `tenant-closed` also
 * refreshes the dealer, so the page behind becomes read-only. No answer or a 5xx: nothing was confirmed, and nothing is retried.
 * The reason is free text: the mutation keeps nothing once finished (`gcTime: 0`).
 */
export function StatusDialog({ tenant, target, now, onClose, onChanged }: StatusDialogProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const formId = useId();
  const countId = useId();
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const text = statusChangeText(tenant.status, target);
  const currentTrialEnd = tenant.status === "Trial" && tenant.trialEndsAt !== null ? tenant.trialEndsAt : undefined;

  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<StatusFormValues>({
    resolver: zodResolver(statusFormSchema({ target, dealerName: tenant.name, now: () => now ?? new Date() })),
    defaultValues: { reason: "", trialEnd: currentTrialEnd === undefined ? "" : utcDayOf(currentTrialEnd), confirmName: "" },
  });

  const change = useAppMutation({
    // The reason is free text: keep nothing once the run is over.
    gcTime: 0,
    mutationFn: async (body: StatusRequest, { api }) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId: tenant.id } }, body });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: (_data, body) => {
      const trialEndsAt = body.status === "Trial" ? (body.trialEndsAt ?? null) : null;
      queryClient.setQueryData<TenantDetail>(dealerKey(tenant.id), (old) =>
        old === undefined ? old : { ...old, status: target, trialEndsAt },
      );
      void queryClient.invalidateQueries({ queryKey: ["tenants"] });
      onChanged(target);
      toast.show(statusChangedMessage(tenant.name, target, trialEndsAt === null ? undefined : formatUtcDate(trialEndsAt)));
    },
  });

  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  const showProblem = (lines: string[], focus: boolean) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines, focus }));
  };

  const showFailure = (error: unknown) => {
    if (!(error instanceof ApiError) || error.status >= 500) {
      showProblem(
        [
          "We could not confirm whether the status changed.",
          "What you typed is still here. Close this window and check the dealer's status before you try again.",
        ],
        true,
      );
      return;
    }
    if (error.status === 401) return; // the sign-in layer takes over
    const lines = ["The status was not changed."];
    let fieldFocused = false;
    const code = error.reasonCode ?? (error.type === problemType("tenant-closed") ? "tenant-closed" : undefined);
    if (error.status === 400 && error.fieldErrors !== undefined) {
      // The server's own sentences are not shown: each field it names gets this dialog's words.
      const fields = error.fieldErrors;
      const reasonRefused = fields["reason"] !== undefined;
      const trialEndRefused = fields["trialEndsAt"] !== undefined;
      if (reasonRefused) setError("reason", { type: "server", message: `Enter a reason of 1 to ${String(maxReasonLength)} characters.` });
      if (trialEndRefused) setError("trialEnd", { type: "server", message: trialEndMessage });
      if (reasonRefused) setFocus("reason");
      else if (trialEndRefused) setFocus("trialEnd");
      fieldFocused = reasonRefused || trialEndRefused;
      if (fieldFocused) lines.push("Correct the fields marked with a problem, then try again.");
      if (fields["status"] !== undefined) lines.push("The server did not accept the new status. Report it to engineering.");
      if (!fieldFocused && fields["status"] === undefined) lines.push(error.message);
    } else if (error.status === 403) {
      lines.push("You do not have access to change this dealer's status. If you think you should, ask whoever manages staff accounts.");
    } else if (error.status === 404) {
      lines.push("This dealer no longer exists.");
    } else if (code === undefined) {
      lines.push(error.message);
    }
    if (code !== undefined) {
      const reason = describeReason(code);
      lines.push(reason.title, reason.remedy, `Code for support: ${code}`);
    }
    if (code === "tenant-closed") void queryClient.invalidateQueries({ queryKey: dealerKey(tenant.id) });
    showProblem(lines, !fieldFocused);
  };

  const onSubmit = async (values: StatusFormValues) => {
    await runOnce(async () => {
      const body: StatusRequest = { status: target, reason: values.reason };
      if (target === "Trial") body.trialEndsAt = utcDayToInstant(values.trialEnd) ?? null;
      try {
        await change.mutateAsync(body);
      } catch (error) {
        if (isSessionEnded(error)) return;
        showFailure(error);
      }
    });
  };

  // The count, measured as the server measures: after trimming.
  const reasonLength = useWatch({ control, name: "reason" }).trim().length;
  const left = maxReasonLength - reasonLength;
  const step = countStep(left);
  const [announced, setAnnounced] = useState<{ step: number | undefined; words: string }>({ step: undefined, words: "" });
  if (announced.step !== step) {
    setAnnounced({ step, words: step === undefined ? "" : countAnnouncement(left) });
  }

  const typedName = useWatch({ control, name: "confirmName" });
  const nameMatches = target !== "Closed" || typedName.trim() === tenant.name.trim();
  const busy = isSubmitting || change.isPending;

  return (
    <Dialog
      title={text.title}
      description={`${tenant.name} is ${tenant.status === "Trial" ? "on Trial" : tenant.status} now.`}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          <Button
            type="submit"
            form={formId}
            variant={target === "Suspended" || target === "Closed" ? "danger" : "primary"}
            busy={busy}
            disabled={!nameMatches}
          >
            {text.confirm}
          </Button>
        </>
      }
    >
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.banner}>
          <Banner key={problem.id} tone="bad" title={problem.lines[0] ?? ""}>
            {problem.lines.slice(1).map((line, index) => (
              <p key={`${String(index)}-${line}`} className={styles.line}>
                {line}
              </p>
            ))}
          </Banner>
        </div>
      )}
      <p className={styles.lead}>What happens:</p>
      <ul className={styles.effects}>
        {text.effects.map((effect) => (
          <li key={effect}>{effect}</li>
        ))}
      </ul>
      <form
        id={formId}
        noValidate
        className={styles.form}
        onSubmit={(event) => {
          setProblem(undefined);
          void handleSubmit(onSubmit)(event);
        }}
      >
        {target === "Trial" && (
          <Field
            label="Trial end date"
            help={
              currentTrialEnd === undefined
                ? "A day after today. Leave it empty for no end date."
                : `A day after today. Leave it empty for no end date. ${emptyingRemoves(currentTrialEnd)}`
            }
            error={errors.trialEnd?.message}
          >
            <TextInput type="date" className={styles.date} {...register("trialEnd")} />
          </Field>
        )}
        <Field
          label="Reason"
          required
          help="Why you are making this change. It is kept in the dealer's history with your name."
          error={errors.reason?.message}
        >
          <TextArea aria-describedby={countId} {...register("reason")} />
        </Field>
        <p id={countId} className={left < 0 ? styles.countOver : styles.count}>
          {`${String(reasonLength)} of ${String(maxReasonLength)} characters`}
        </p>
        <span aria-live="polite" className={shared.visuallyHidden} data-testid="reason-count-announcer">
          {announced.words}
        </span>
        {target === "Closed" && (
          <Field
            label="Type the dealer's name to confirm"
            required
            help={`Type ${tenant.name} exactly as shown, with the same capital letters.`}
            error={errors.confirmName?.message}
          >
            <TextInput autoComplete="off" spellCheck={false} {...register("confirmName")} />
          </Field>
        )}
      </form>
    </Dialog>
  );
}
