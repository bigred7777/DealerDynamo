import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../api/etag";
import { ApiError, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Field, maxReasonLength, TextArea, useToast } from "../../ui";
import { limitDefinition } from "./limitCatalog";
import { cancelSchema, type CancelValues } from "./limitChangeSchema";
import { describeWriteFailure, type WriteProblem } from "./limitErrors";
import { cancelOutcome, extendedOutcome, lowerFirst, nothingBeforeOutcome, type Entitlement, type Store } from "./limitRows";
import shared from "../../ui/shared.module.css";
import styles from "./ContractLimitsPage.module.css";
import { entitlementsKey, limitsKey } from "./useContractLimits";

export interface CancelScheduledChangeProps {
  tenantId: string;
  period: Entitlement;
  /** The entitlements as the page shows them: what the cancel leaves in place is worked out from these before confirming. */
  entitlements: readonly Entitlement[];
  stores: readonly Store[];
  /** The current instant: a change that has started cannot be cancelled. */
  now: () => Date;
  /** "Keep it": discard, no prompt. Never called while saving. */
  onClose: () => void;
  /** Cancelled: the panel has done its toast and cache work; the page closes it and places focus. */
  onDone: () => void;
  /**
   * Refused because the change is no longer there to cancel (it has started, or someone else cancelled or changed it): the page closes
   * the panel, says `message` where it persists (the Scheduled changes section) and places focus there, since the item this panel sits
   * in may disappear with the next read.
   */
  onRefused: (message: string) => void;
  onBusyChange: (busy: boolean) => void;
}

/**
 * Cancelling a scheduled change: `cancelScheduledEntitlement` (with the version this page read as `If-Match`, and a required reason).
 * The server, in one step, ends the change at its own start and extends the period that ended there (if any) back over it, so what
 * was in effect before carries on. The panel says that outcome before confirming, worked out from the list ("The current value of
 * 10,000 texts for the whole group will continue after 1 Jan 2027." or "From 1 Jan 2027 the whole group stays on the default (No
 * limit)."), and the toast says what the server reports it did. A change that has started is refused here (and the list read again).
 */
const startedWords = "That change has already started, so it can no longer be cancelled. Change the limit instead.";

export function CancelScheduledChange({
  tenantId,
  period,
  entitlements,
  stores,
  now,
  onClose,
  onDone,
  onRefused,
  onBusyChange,
}: CancelScheduledChangeProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const headingId = useId();
  const outcomeId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<(WriteProblem & { id: number; focus: boolean }) | undefined>(undefined);
  const label = limitDefinition(period.key)?.label ?? period.key;
  // What the panel opened with: the version Confirm sends and the outcome it says. A background refresh after someone else changed the
  // scheduled change (or another period the outcome depends on) makes the panel say so; it sends nothing until Reload re-pins.
  const [pinned, setPinned] = useState(() => ({ rowVersion: period.rowVersion, outcome: cancelOutcome(entitlements, period, stores) }));
  // Stale when the scheduled change itself changed, or when what cancelling it does now reads differently (another period of the limit
  // changed: the outcome depends on the whole list).
  const stale = period.rowVersion !== pinned.rowVersion || cancelOutcome(entitlements, period, stores) !== pinned.outcome;
  const staleRef = useRef<HTMLDivElement>(null);
  const repin = (list: readonly Entitlement[], current: Entitlement) => {
    setPinned({ rowVersion: current.rowVersion, outcome: cancelOutcome(list, current, stores) });
  };

  useEffect(() => {
    headingRef.current?.focus();
  }, []);
  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<CancelValues>({ resolver: zodResolver(cancelSchema), defaultValues: { reason: "" } });
  const reasonTyped = useWatch({ control, name: "reason" });

  const cancel = useAppMutation({
    gcTime: 0,
    // The row version travels with the request: after a conflict and a re-read, the next confirm sends the version just read.
    mutationFn: async ({ reason, rowVersion }: { reason: string; rowVersion: string }, { api }) => {
      const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/entitlements/{entitlementId}/cancel", {
        params: { path: { tenantId, entitlementId: period.id }, header: ifMatchFromRowVersion(rowVersion) },
        body: { reason },
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: (result) => {
      // The limits, and the dealer and the lists (the account limit decides the "Own account" pill while there is no connection).
      void queryClient.invalidateQueries({ queryKey: ["tenants"] });
      const after =
        result.extended === null ? nothingBeforeOutcome(entitlements, period, stores) : extendedOutcome(result.extended, period.effectiveFrom, stores);
      toast.show(`The scheduled change to ${lowerFirst(label)} was cancelled. ${after}`);
    },
  });

  const busy = isSubmitting || cancel.isPending;
  useEffect(() => {
    onBusyChange(busy);
    // A panel that goes away while saving must not leave the page busy.
    return () => {
      onBusyChange(false);
    };
  }, [busy, onBusyChange]);

  const show = (next: WriteProblem, focus: boolean) => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus }));
  };

  const onSubmit = async (values: CancelValues) => {
    await runOnce(async () => {
      if (Date.parse(period.effectiveFrom) <= now().getTime()) {
        onRefused(startedWords);
        void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
        return;
      }
      if (stale) {
        // Changed since the panel opened: nothing is sent until Reload (a separate, deliberate action).
        staleRef.current?.focus();
        return;
      }
      try {
        await cancel.mutateAsync({ reason: values.reason.trim(), rowVersion: pinned.rowVersion });
      } catch (error) {
        if (isSessionEnded(error)) return;
        const gone =
          error instanceof ApiError &&
          (error.status === 412 || error.status === 404 || (error.status === 400 && error.fieldErrors?.["entitlementId"] !== undefined));
        if (gone) {
          // Read again and find out what happened to the change before saying anything.
          await queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
          if (queryClient.getQueryState(entitlementsKey(tenantId))?.status === "error") {
            if (!mounted.current) return;
            show(
              {
                lines: ["We could not check what happened to that change. Reload the page.", "Nothing was saved. What you typed is still here."],
                reload: false,
                unconfirmed: false,
                fields: {},
              },
              true,
            );
            return;
          }
          const latest = queryClient.getQueryData<Entitlement[]>(entitlementsKey(tenantId))?.find((e) => e.id === period.id);
          if (latest === undefined) {
            onRefused("That change is no longer there.");
            return;
          }
          if (latest.effectiveTo !== null && Date.parse(latest.effectiveTo) <= Date.parse(latest.effectiveFrom)) {
            onRefused("Someone else already cancelled that change.");
            return;
          }
          // Started by the server's clock (the state it reports), or by ours.
          if (latest.state !== "future" || Date.parse(latest.effectiveFrom) <= now().getTime()) {
            onRefused(startedWords);
            return;
          }
          // Still scheduled, but changed by someone else: keep the panel and what was typed; the preview above is from the re-read,
          // and the next confirm sends the version just read (re-pinned here).
          if (!mounted.current) return;
          repin(queryClient.getQueryData<Entitlement[]>(entitlementsKey(tenantId)) ?? entitlements, latest);
          show(
            {
              lines: [
                "Someone else changed this scheduled change while you were working.",
                "Nothing was saved. Check what cancelling it will do now (above), then confirm again. What you typed is still here.",
              ],
              reload: true,
              unconfirmed: false,
              fields: {},
            },
            true,
          );
          return;
        }
        const failure = describeWriteFailure(
          error,
          "this scheduled change",
          { reason: `Enter a reason, up to ${String(maxReasonLength)} characters.` },
          "This change has already started or was already cancelled. Reload to see the latest values.",
        );
        if (failure === undefined) return;
        if (failure.unconfirmed || failure.reload) void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
        if (!mounted.current) {
          toast.show(
            failure.unconfirmed
              ? `We could not confirm whether the scheduled change to ${lowerFirst(label)} was cancelled. Check the scheduled changes before you try again.`
              : `The scheduled change to ${lowerFirst(label)} was not cancelled.`,
            { tone: "bad" },
          );
          return;
        }
        const reasonWords = failure.fields.reason;
        if (reasonWords !== undefined) {
          setError("reason", { type: "server", message: reasonWords });
          setFocus("reason");
        }
        show(failure, reasonWords === undefined);
        return;
      }
      if (mounted.current) onDone();
    });
  };

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h4 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        Cancel this scheduled change
      </h4>
      <p id={outcomeId} className={styles.summary}>
        {`It will not take effect. ${pinned.outcome}`}
      </p>
      {/* Always present, so the notice below is announced when it appears. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {stale
          ? period.rowVersion !== pinned.rowVersion
            ? "Someone else changed this scheduled change since you opened it."
            : "Someone else changed this limit since you opened it, so cancelling now does something different."
          : ""}
      </span>
      {stale && (
        <div ref={staleRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            tone="warn"
            live={false}
            title={
              period.rowVersion !== pinned.rowVersion
                ? "Someone else changed this scheduled change since you opened it."
                : "Someone else changed this limit since you opened it, so cancelling now does something different."
            }
            action={{
              label: "Reload",
              onClick: () => {
                repin(entitlements, period);
                setProblem(undefined);
                headingRef.current?.focus();
              },
            }}
          >
            <p className={styles.line}>Reload to see what cancelling it will do now, then confirm. What you typed is kept.</p>
          </Banner>
        </div>
      )}
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            key={problem.id}
            tone="bad"
            title={problem.lines[0] ?? ""}
            action={
              problem.reload
                ? {
                    label: "Reload",
                    onClick: () => {
                      void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
                    },
                  }
                : undefined
            }
          >
            {problem.lines.slice(1).map((line, index) => (
              <p key={`${String(index)}-${line}`} className={styles.line}>
                {line}
              </p>
            ))}
          </Banner>
        </div>
      )}
      <form
        noValidate
        className={styles.form}
        onSubmit={(event) => {
          setProblem(undefined);
          void handleSubmit(onSubmit)(event);
        }}
      >
        <Field label="Reason" required help="Why the change is cancelled. It is kept in the record with your name." error={errors.reason?.message}>
          <TextArea {...register("reason")} />
        </Field>
        <CharacterCount value={reasonTyped} max={maxReasonLength} />
        <div className={styles.actions}>
          <Button type="submit" variant="danger" busy={busy} aria-describedby={outcomeId}>
            Cancel the change
          </Button>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Keep it
          </Button>
        </div>
      </form>
    </section>
  );
}
