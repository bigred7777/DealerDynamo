import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../api/etag";
import { toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import type { components } from "../../api/schema";
import { useAppMutation } from "../../api/useAppMutation";
import { earliestScheduledStartDay, formatUtcDate, utcDayStartInstant } from "../../app/dates";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, Field, Select, TextArea, TextInput, useToast } from "../../ui";
import type { LimitDefinition } from "./limitCatalog";
import { fieldOrder, limitChangeSchema, normalizeCount, type LimitChangeValues } from "./limitChangeForm";
import { describeWriteFailure, type WriteProblem } from "./limitErrors";
import { formatValue, lowerFirst, planChange, type Entitlement, type Store } from "./limitRows";
import styles from "./ContractLimitsPage.module.css";
import { entitlementsKey, limitsKey } from "./useContractLimits";

type GrantRequest = components["schemas"]["OpsGrantEntitlementRequest"];
type ReplaceRequest = components["schemas"]["OpsReplaceEntitlementRequest"];

/** One change is one write: a grant where no period covers the start, else a replace of the period that does. */
type ChangeVariables = { kind: "grant"; body: GrantRequest } | { kind: "replace"; entitlementId: string; rowVersion: string; body: ReplaceRequest };

export interface LimitChangeFormProps {
  tenantId: string;
  limitKey: string;
  definition: LimitDefinition;
  /** The level the panel opens on: null for the whole group, or a store id. */
  rooftopId: string | null;
  stores: readonly Store[];
  /** The value in effect at that level now, as the API writes it (for the "Now:" help). */
  currentValue: string;
  /** The viewer's local today (the layout's), for the earliest scheduled day. */
  today: Date;
  /** The current instant, read when saving ("Today" starts now). */
  now: () => Date;
  /** Cancel: discard everything typed, no prompt. Never called while saving. */
  onClose: () => void;
  /** Saved: the panel has done its toast and cache work; the page closes it and places focus. */
  onSaved: () => void;
  /** Saving started or ended (the page keeps other Change buttons from replacing the panel meanwhile). */
  onBusyChange: (busy: boolean) => void;
}

/**
 * The change panel of the contract limits tab (a panel on the page, as in the mockup, not a dialog). New value (a choice in words
 * for a yes/no limit, a whole number for a count), Applies to (the whole group or a store; hidden for a group-only limit), Starts
 * (today, which starts now, or a later day, which starts at the beginning of that day in UTC), a contract reference and a reason
 * (both required, as the server requires them). Opening it focuses its heading.
 *
 * Saving makes exactly one write, chosen from the latest list at that moment (`planChange`): `grantEntitlement` where no period of
 * this limit at this level covers the start, otherwise `replaceEntitlement` on the period that does, with the version this page
 * read (`If-Match`). The server then ends the old period and starts the new one in one step, so a change is never half done. A
 * refusal or failure keeps the panel open with everything typed and says why in a Banner in the panel; a 412 offers Reload (which
 * reads the list again; the next save sends the new version); no answer or a 5xx says nothing was confirmed and to check the
 * table, and is never retried. The reason is free text: the mutation keeps nothing once finished (`gcTime: 0`).
 */
export function LimitChangeForm({
  tenantId,
  limitKey,
  definition,
  rooftopId,
  stores,
  currentValue,
  today,
  now,
  onClose,
  onSaved,
  onBusyChange,
}: LimitChangeFormProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const headingId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<(WriteProblem & { id: number; focus: boolean }) | undefined>(undefined);
  const title = `Change ${lowerFirst(definition.label)}`;
  const earliest = earliestScheduledStartDay(today);

  useEffect(() => {
    headingRef.current?.focus();
  }, []);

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
  } = useForm<LimitChangeValues>({
    resolver: zodResolver(limitChangeSchema({ kind: definition.kind, today: () => today })),
    defaultValues: { value: "", appliesTo: rooftopId ?? "", starts: "today", startDate: "", contractRef: "", reason: "" },
    shouldFocusError: true,
  });
  const starts = useWatch({ control, name: "starts" });

  const change = useAppMutation({
    // The reason and contract reference are free text: keep nothing once the run is over.
    gcTime: 0,
    mutationFn: async (variables: ChangeVariables, { api }) => {
      if (variables.kind === "replace") {
        const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/entitlements/{entitlementId}/replace", {
          params: { path: { tenantId, entitlementId: variables.entitlementId }, header: ifMatchFromRowVersion(variables.rowVersion) },
          body: variables.body,
        });
        if (data === undefined || !response.ok) throw toApiError(response, error);
        return data;
      }
      const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/entitlements", { params: { path: { tenantId } }, body: variables.body });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: (saved: Entitlement) => {
      void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
      const level = saved.rooftopId === null ? "the whole group" : (stores.find((s) => s.id.toLowerCase() === saved.rooftopId?.toLowerCase())?.name ?? "the store");
      const from = saved.state === "future" ? ` from ${formatUtcDate(saved.effectiveFrom)}` : "";
      toast.show(`${definition.label} changed for ${level}${from}.`);
    },
  });

  const busy = isSubmitting || change.isPending;
  useEffect(() => {
    onBusyChange(busy);
  }, [busy, onBusyChange]);

  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  const showProblem = (next: WriteProblem, focus: boolean) => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus }));
  };

  const fieldWords = {
    value: definition.kind === "count" ? "The server did not accept this number. Enter a whole number, 0 or more." : "Choose a value.",
    effectiveFrom: "The server did not accept this start. Choose today or a later date.",
    contractRef: "Enter the contract reference, up to 100 characters.",
    reason: "Enter a reason, up to 500 characters.",
  };

  const onSubmit = async (values: LimitChangeValues) => {
    await runOnce(async () => {
      const start = values.starts === "today" ? now().toISOString() : utcDayStartInstant(values.startDate);
      if (start === undefined) return; // the schema has already refused it
      const level = definition.groupOnly === true || values.appliesTo === "" ? null : values.appliesTo;
      const value = definition.kind === "count" ? (normalizeCount(values.value) ?? values.value) : values.value;
      const contractRef = values.contractRef.trim();
      const reason = values.reason.trim();
      const latest = queryClient.getQueryData<Entitlement[]>(entitlementsKey(tenantId)) ?? [];
      const plan = planChange(latest, limitKey, level, start);
      if (plan.kind === "startsThen") {
        showProblem(
          {
            lines: [
              "Nothing was saved.",
              `A scheduled change to this limit already starts on ${formatUtcDate(plan.period.effectiveFrom)}. Cancel it under Scheduled changes first, or choose another date.`,
            ],
            reload: false,
            unconfirmed: false,
            fields: {},
          },
          true,
        );
        return;
      }
      const variables: ChangeVariables =
        plan.kind === "replace"
          ? { kind: "replace", entitlementId: plan.period.id, rowVersion: plan.period.rowVersion, body: { value, effectiveFrom: start, contractRef, reason } }
          : { kind: "grant", body: { key: limitKey, rooftopId: level, value, effectiveFrom: start, effectiveTo: plan.effectiveTo, contractRef, reason } };
      try {
        await change.mutateAsync(variables);
      } catch (error) {
        if (isSessionEnded(error)) return;
        const failure = describeWriteFailure(error, "this limit", fieldWords);
        if (failure === undefined) return;
        if (failure.unconfirmed) void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
        if (!mounted.current) {
          toast.show(
            failure.unconfirmed
              ? `We could not confirm whether ${lowerFirst(definition.label)} changed. Check the contract limits before you try again.`
              : `${definition.label} was not changed.`,
            { tone: "bad" },
          );
          return;
        }
        let focused = false;
        for (const name of fieldOrder) {
          const requestName = name === "startDate" ? "effectiveFrom" : name;
          const words = requestName === "value" || requestName === "effectiveFrom" || requestName === "contractRef" || requestName === "reason"
            ? failure.fields[requestName]
            : undefined;
          if (words === undefined) continue;
          if (name === "startDate" && values.starts !== "later") continue;
          setError(name, { type: "server", message: words });
          if (!focused) setFocus(name);
          focused = true;
        }
        showProblem(failure, !focused);
        return;
      }
      if (mounted.current) onSaved();
    });
  };

  const valueHelp = `Now: ${formatValue(definition, currentValue)}.${definition.allowance !== undefined ? " 0 means no limit." : ""}`;
  const unit = definition.allowance?.unit;

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        {title}
      </h3>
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
        <Field label="New value" required help={valueHelp} error={errors.value?.message}>
          {definition.kind === "yesNo" ? (
            <Select {...register("value")}>
              <option value="">Choose a value</option>
              <option value="true">{definition.yes ?? "Yes"}</option>
              <option value="false">{definition.no ?? "No"}</option>
            </Select>
          ) : (
            <TextInput inputMode="numeric" autoComplete="off" className={styles.number} {...register("value")} />
          )}
        </Field>
        {definition.groupOnly !== true && (
          <Field label="Applies to" help="A store's own value replaces the whole group's value at that store." error={errors.appliesTo?.message}>
            <Select {...register("appliesTo")}>
              <option value="">Whole group</option>
              {stores.map((store) => (
                <option key={store.id} value={store.id}>
                  {store.name}
                </option>
              ))}
            </Select>
          </Field>
        )}
        <Field label="Starts" error={errors.starts?.message}>
          <Select {...register("starts")}>
            <option value="today">Today</option>
            <option value="later">On a later date</option>
          </Select>
        </Field>
        {starts === "later" && (
          <Field
            label="Start date"
            required
            help={`The change starts at the beginning of that day in UTC (Coordinated Universal Time), which can be the evening before where you are. The earliest date is ${formatUtcDate(`${earliest}T00:00:00Z`)}.`}
            error={errors.startDate?.message}
          >
            <TextInput type="date" min={earliest} className={styles.date} {...register("startDate")} />
          </Field>
        )}
        <Field
          label="Contract reference"
          required
          help="The contract or order form this change comes from, for example MSA-2027-014."
          error={errors.contractRef?.message}
        >
          <TextInput autoComplete="off" className={styles.reference} {...register("contractRef")} />
        </Field>
        <Field label="Reason" required help="Why you are making this change. It is kept in the record with your name." error={errors.reason?.message}>
          <TextArea {...register("reason")} />
        </Field>
        {unit !== undefined && starts === "today" && (
          <p className={styles.note}>
            {`Raising the allowance takes effect at once. Paused automated ${unit} resume, and the dealer gets a fresh warning at 80% of the new figure.`}
          </p>
        )}
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy}>
            Save change
          </Button>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
        </div>
      </form>
    </section>
  );
}
