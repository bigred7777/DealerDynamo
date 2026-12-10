import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../api/etag";
import { toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, Field, TextArea, useToast } from "../../ui";
import { limitDefinition } from "./limitCatalog";
import { cancelSchema, type CancelValues } from "./limitChangeForm";
import { describeWriteFailure, type WriteProblem } from "./limitErrors";
import { lowerFirst, type Entitlement } from "./limitRows";
import styles from "./ContractLimitsPage.module.css";
import { limitsKey } from "./useContractLimits";

export interface CancelScheduledChangeProps {
  tenantId: string;
  period: Entitlement;
  /** "Keep it": discard, no prompt. Never called while saving. */
  onClose: () => void;
  /** Cancelled: the panel has done its toast and cache work; the page closes it and places focus. */
  onDone: () => void;
  onBusyChange: (busy: boolean) => void;
}

/**
 * Cancelling a scheduled change: ends that future period at its own start (`endEntitlement`, `{ endAt: effectiveFrom, reason }`,
 * with the version this page read as `If-Match`), so it never applies. The reason is required (the server requires it and keeps it
 * in the record). Refusals keep the panel open with the reason typed; a 412 offers Reload.
 */
export function CancelScheduledChange({ tenantId, period, onClose, onDone, onBusyChange }: CancelScheduledChangeProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const headingId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<(WriteProblem & { id: number; focus: boolean }) | undefined>(undefined);
  const label = limitDefinition(period.key)?.label ?? period.key;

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
    formState: { errors, isSubmitting },
  } = useForm<CancelValues>({ resolver: zodResolver(cancelSchema), defaultValues: { reason: "" } });

  const end = useAppMutation({
    gcTime: 0,
    mutationFn: async (reason: string, { api }) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/entitlements/{entitlementId}/end", {
        params: { path: { tenantId, entitlementId: period.id }, header: ifMatchFromRowVersion(period.rowVersion) },
        body: { endAt: period.effectiveFrom, reason },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
      toast.show(`The scheduled change to ${lowerFirst(label)} was cancelled.`);
    },
  });

  const busy = isSubmitting || end.isPending;
  useEffect(() => {
    onBusyChange(busy);
  }, [busy, onBusyChange]);

  const onSubmit = async (values: CancelValues) => {
    await runOnce(async () => {
      try {
        await end.mutateAsync(values.reason.trim());
      } catch (error) {
        if (isSessionEnded(error)) return;
        const failure = describeWriteFailure(error, "this scheduled change", { reason: "Enter a reason, up to 500 characters." });
        if (failure === undefined) return;
        if (failure.unconfirmed) void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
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
        setProblem((previous) => ({ ...failure, id: (previous?.id ?? 0) + 1, focus: reasonWords === undefined }));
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
      <p className={styles.line}>It will not take effect. The value in effect before it stays.</p>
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
        <div className={styles.actions}>
          <Button type="submit" variant="danger" busy={busy}>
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
