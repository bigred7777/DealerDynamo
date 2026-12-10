import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ApiError, reasonCodeOf, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { describeReason } from "../../api/reasonCodes";
import { useAppMutation } from "../../api/useAppMutation";
import type { components } from "../../api/schema";
import { formatUtcDate, localTomorrowInput, utcDayOf, utcDayToInstant } from "../../app/dates";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, Checkbox, Dialog, Field, TextArea, TextInput, useToast } from "../../ui";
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
  /** The viewer's local today (the layout's, kept current): the trial end must be a later day. */
  today: Date;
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

const reasonHelp =
  "Why you are making this change. It is kept in the dealer's history with your name. The dealer's own history shows the change " +
  "as made by “DealerDynamo staff”.";

/** "on Trial", "Active", ...: how a status reads after "is". */
function statusWords(status: TenantStatus): string {
  return status === "Trial" ? "on Trial" : status;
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
 * refreshes the dealer, so the page behind becomes read-only. No answer or a 5xx: nothing was confirmed, the dealer is read again,
 * and nothing is retried. The reason is free text: the mutation keeps nothing once finished (`gcTime: 0`).
 *
 * The dealer is read again on opening; a changed status needs the notice's checkbox ticked before anything is sent. Once the dealer
 * is Closed (found so, or refused as `tenant-closed`) the dialog is final: no confirm button, read-only fields, and the submit
 * handler sends nothing. Notices are said through the dialog's own polite announcer.
 */
export function StatusDialog({ tenant, target, today, onClose, onChanged }: StatusDialogProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const formId = useId();
  const countId = useId();
  const bannerRef = useRef<HTMLDivElement>(null);
  const ackRef = useRef<HTMLInputElement>(null);
  const ackErrorId = useId();
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const text = statusChangeText(tenant.status, target);

  // The dialog may open on cached data, and the server has no version check: read the dealer again now. Until that answer is in,
  // the confirm button waits; if the read fails, a warning says the latest status could not be checked (the person may go on).
  // The status the dialog opened for is kept: while the dealer's status is different, a notice says so and nothing is sent until
  // the person ticks "I have checked..." in it, a control of its own, so no double press or repeated Enter can both acknowledge
  // and send. The tick holds for the status it was given for (`ackFor`): a new, different status needs a new tick; back on the
  // status the dialog opened for, none is needed.
  const [openedFor] = useState(tenant.status);
  const [ackFor, setAckFor] = useState<TenantStatus | undefined>(undefined);
  const [ackError, setAckError] = useState(false);
  const [checking, setChecking] = useState(true);
  const [checkFailed, setCheckFailed] = useState(false);
  useEffect(() => {
    const key = dealerKey(tenant.id);
    void queryClient.invalidateQueries({ queryKey: key }).finally(() => {
      setChecking(false);
      setCheckFailed(queryClient.getQueryState(key)?.status === "error");
    });
  }, [queryClient, tenant.id]);

  // A Closed dealer's status cannot change: found closed (by the refresh, or by a refused change), only Cancel is left.
  const [refusedClosed, setRefusedClosed] = useState(false);
  const final = refusedClosed || tenant.status === "Closed";

  // A save that ends after the dialog is gone (the page was left) reports through a toast.
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const currentTrialEnd = tenant.status === "Trial" && tenant.trialEndsAt !== null ? tenant.trialEndsAt : undefined;

  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<StatusFormValues>({
    resolver: zodResolver(statusFormSchema({ target, dealerName: tenant.name, today: () => today })),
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
      const from = queryClient.getQueryData<TenantDetail>(dealerKey(tenant.id))?.status ?? tenant.status;
      const trialEndsAt = body.status === "Trial" ? (body.trialEndsAt ?? null) : null;
      queryClient.setQueryData<TenantDetail>(dealerKey(tenant.id), (old) =>
        old === undefined ? old : { ...old, status: target, trialEndsAt },
      );
      void queryClient.invalidateQueries({ queryKey: ["tenants"] });
      onChanged(target);
      toast.show(statusChangedMessage(tenant.name, from, target, trialEndsAt === null ? undefined : formatUtcDate(trialEndsAt)));
    },
  });

  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  const showProblem = (lines: string[], focus: boolean) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines, focus }));
  };

  const showFailure = (error: unknown) => {
    const unconfirmed = !(error instanceof ApiError) || error.status >= 500;
    if (unconfirmed) void queryClient.invalidateQueries({ queryKey: dealerKey(tenant.id) });
    if (!mounted.current) {
      if (error instanceof ApiError && error.status === 401) return;
      toast.show(
        unconfirmed
          ? `We could not confirm whether the status of ${tenant.name} changed. Check the dealer's status before you try again.`
          : `The status of ${tenant.name} was not changed.`,
        { tone: "bad" },
      );
      if (error instanceof ApiError && reasonCodeOf(error) === "tenant-closed") {
        void queryClient.invalidateQueries({ queryKey: dealerKey(tenant.id) });
      }
      return;
    }
    if (unconfirmed) {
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
    const code = reasonCodeOf(error);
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
    if (code === "tenant-closed") {
      setRefusedClosed(true);
      void queryClient.invalidateQueries({ queryKey: dealerKey(tenant.id) });
    }
    showProblem(lines, !fieldFocused);
  };

  const onSubmit = async (values: StatusFormValues) => {
    await runOnce(async () => {
      // Nothing can be sent for a Closed dealer (Enter in a field still submits the form when the button is gone).
      const latest = queryClient.getQueryData<TenantDetail>(dealerKey(tenant.id))?.status ?? tenant.status;
      if (final || latest === "Closed") return;
      // The status as last read differs from the one the dialog opened for and has not been ticked as checked: wait for the tick.
      if (latest !== openedFor && ackFor !== latest) {
        setAckError(true);
        ackRef.current?.focus();
        return;
      }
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
  const changedSinceOpen = !final && tenant.status !== openedFor;
  const acknowledged = ackFor === tenant.status;
  const announcement = changedSinceOpen
    ? `${tenant.name} is now ${statusWords(tenant.status)}. Check that this change is still right.`
    : checkFailed && !final
      ? "We could not check the dealer's latest status."
      : "";

  return (
    <Dialog
      title={text.title}
      description={`${tenant.name} is ${statusWords(tenant.status)} now.`}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          {!final && (
            <Button
              type="submit"
              form={formId}
              variant={target === "Suspended" || target === "Closed" ? "danger" : "primary"}
              busy={busy || checking}
              disabled={!nameMatches}
            >
              {text.confirm}
            </Button>
          )}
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
      {tenant.status === "Closed" && !refusedClosed && (
        <Banner tone="warn" title={`${tenant.name} is now Closed, so its status can no longer change.`}>
          <p className={styles.line}>It was closed after you opened this window. Closing cannot be undone.</p>
        </Banner>
      )}
      {/* Always present, so the notices below are announced when they appear (a status Banner mounted with its words often is not). */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="status-dialog-announcer">
        {announcement}
      </span>
      {checkFailed && !final && (
        <Banner tone="warn" title="We could not check the dealer's latest status.">
          <p className={styles.line}>You can still continue. The dealer's status shown here may be out of date.</p>
        </Banner>
      )}
      {changedSinceOpen && (
        <Banner tone="warn" title={`${tenant.name} is now ${statusWords(tenant.status)}.`}>
          <p className={styles.line}>Its status changed after you opened this window. Check that this change is still right.</p>
          <Checkbox
            ref={ackRef}
            label="I have checked that this change is still right"
            checked={acknowledged}
            aria-invalid={ackError && !acknowledged ? true : undefined}
            aria-describedby={ackError && !acknowledged ? ackErrorId : undefined}
            onChange={(event) => {
              setAckFor(event.target.checked ? tenant.status : undefined);
            }}
          />
          {ackError && !acknowledged && (
            <p id={ackErrorId} className={styles.ackError}>
              Tick the box to confirm this change is still right.
            </p>
          )}
        </Banner>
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
          if (final) {
            event.preventDefault();
            return;
          }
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
            <TextInput type="date" min={localTomorrowInput(today)} readOnly={final} className={styles.date} {...register("trialEnd")} />
          </Field>
        )}
        <Field
          label="Reason"
          required
          help={reasonHelp}
          error={errors.reason?.message}
        >
          <TextArea aria-describedby={countId} readOnly={final} {...register("reason")} />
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
            <TextInput autoComplete="off" spellCheck={false} readOnly={final} {...register("confirmName")} />
          </Field>
        )}
      </form>
    </Dialog>
  );
}
