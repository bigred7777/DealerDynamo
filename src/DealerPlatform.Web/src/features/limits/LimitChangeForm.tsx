import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../api/etag";
import { toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import type { components } from "../../api/schema";
import { useAppMutation } from "../../api/useAppMutation";
import { earliestScheduledStartDay, formatUtcDate, isSchedulableStartDay, utcDayStartInstant } from "../../app/dates";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Field, maxReasonLength, Select, TextArea, TextInput, useToast } from "../../ui";
import { maxCount, type LimitDefinition } from "./limitCatalog";
import { fieldOrder, limitChangeSchema, normalizeCount, type LimitChangeValues } from "./limitChangeSchema";
import { describeWriteFailure, type WriteProblem } from "./limitErrors";
import { describeChange, formatValue, levelWords, lowerFirst, valueAt, type Entitlement, type Store } from "./limitRows";
import styles from "./ContractLimitsPage.module.css";
import { entitlementsKey, fetchEntitlements, limitsKey } from "./useContractLimits";

type GrantRequest = components["schemas"]["OpsGrantEntitlementRequest"];
type ReplaceRequest = components["schemas"]["OpsReplaceEntitlementRequest"];

/** One change is one write: a grant where no period covers the start, else a replace of the period that does. */
type ChangeVariables = { kind: "grant"; body: GrantRequest } | { kind: "replace"; entitlementId: string; rowVersion: string; body: ReplaceRequest };

export interface LimitChangeFormProps {
  tenantId: string;
  /** The dealer's name, for the summary of what Save will do. */
  dealerName: string;
  limitKey: string;
  definition: LimitDefinition;
  /** The level the panel opens on: null for the whole group, or a store id. */
  rooftopId: string | null;
  stores: readonly Store[];
  /** The entitlements as the page shows them: the summary and "Now:" are computed from these, and Save checks them against a fresh read. */
  entitlements: readonly Entitlement[];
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
  dealerName,
  limitKey,
  definition,
  rooftopId,
  stores,
  entitlements,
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
  const [problem, setProblem] = useState<(WriteProblem & { id: number; focus: boolean; tone?: "bad" | "warn" | "info" }) | undefined>(undefined);
  // The instant the summary and "Now:" are worked out for: kept fresh while the panel is open (see the effect below), and set to the
  // save's own instant when Save checks the sentence.
  const [clockNow, setClockNow] = useState(() => now());
  const summaryId = useId();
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
  // Read through a function: the page can go away during any await, which narrowing on `mounted.current` would hide.
  const isMounted = () => mounted.current;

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
  const [starts, typedValue, appliesTo, startDate, reasonTyped] = useWatch({ control, name: ["starts", "value", "appliesTo", "startDate", "reason"] });
  const level = definition.groupOnly === true || appliesTo === "" ? null : appliesTo;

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
      // The limits, and the dealer and the lists (the account limit decides the "Own account" pill while there is no connection).
      void queryClient.invalidateQueries({ queryKey: ["tenants"] });
      const from = saved.state === "future" ? ` from ${formatUtcDate(saved.effectiveFrom)}` : "";
      toast.show(`${definition.label} changed to ${formatValue(definition, saved.value)} for ${levelWords(saved.rooftopId, stores)}${from}.`);
    },
  });

  const busy = isSubmitting || change.isPending;
  useEffect(() => {
    onBusyChange(busy);
    // A panel that goes away while saving must not leave the page busy.
    return () => {
      onBusyChange(false);
    };
  }, [busy, onBusyChange]);

  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  const showProblem = (next: WriteProblem, focus: boolean, tone: "bad" | "warn" | "info" = "bad") => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus, tone }));
  };

  const fieldWords = {
    value: definition.kind === "count" ? "The server did not accept this number. Enter a whole number, 0 or more." : "Choose a value.",
    effectiveFrom: "The server did not accept this start. Choose today or a later date.",
    contractRef: "Enter the contract reference, up to 100 characters.",
    reason: `Enter a reason, up to ${String(maxReasonLength)} characters.`,
  };

  const onReload = async () => {
    await queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
    if (queryClient.getQueryState(entitlementsKey(tenantId))?.status === "error") {
      showProblem(
        { lines: ["The latest values could not be loaded. What you typed is still here. Try Reload again."], reload: true, unconfirmed: false, fields: {} },
        true,
      );
      return;
    }
    const fresh = queryClient.getQueryData<Entitlement[]>(entitlementsKey(tenantId)) ?? [];
    showProblem(
      {
        lines: [`Reloaded. The value is now ${formatValue(definition, valueAt(fresh, limitKey, level, now().toISOString()))}. Check your change and save again.`],
        reload: false,
        unconfirmed: false,
        fields: {},
      },
      true,
      "info",
    );
  };

  const onSubmit = async (values: LimitChangeValues) => {
    await runOnce(async () => {
      const at = now();
      const start = values.starts === "today" ? at.toISOString() : utcDayStartInstant(values.startDate);
      if (start === undefined) return; // the schema has already refused it
      const value = definition.kind === "count" ? (normalizeCount(values.value) ?? values.value) : values.value;
      const contractRef = values.contractRef.trim();
      const reason = values.reason.trim();
      // The sentence on screen, checked against the same sentence worked out again from a fresh read at the real instant: a grant
      // has no version check, and the summary can go out of date by time alone. Only a write the shown sentence describes is sent.
      const shownText = described?.text;
      let fresh: Entitlement[];
      try {
        // Read directly, not through the page's query: a failure here must not put the page into its error state (the panel would go).
        fresh = await fetchEntitlements(tenantId);
      } catch (error) {
        if (isSessionEnded(error) || !isMounted()) return;
        showProblem(
          {
            lines: ["Nothing was sent, because the latest values of this limit could not be checked.", "What you typed is still here. Try again."],
            reload: false,
            unconfirmed: false,
            fields: {},
          },
          true,
        );
        return;
      }
      if (!isMounted()) return;
      queryClient.setQueryData(entitlementsKey(tenantId), fresh);
      setClockNow(at);
      const recomputed = describeChange({
        entitlements: fresh,
        key: limitKey,
        definition,
        dealerName,
        stores,
        rooftopId: level,
        value,
        start,
        startsToday: values.starts === "today",
      });
      if (recomputed === undefined) return;
      if (recomputed.text !== shownText) {
        showProblem(
          {
            lines: ["What will be saved has changed. Check it, then save again.", recomputed.text, "Nothing was sent. What you typed is still here."],
            reload: false,
            unconfirmed: false,
            fields: {},
          },
          true,
          "warn",
        );
        return;
      }
      const plan = recomputed.plan;
      if (!recomputed.sendable || plan.kind === "startsThen") {
        showProblem({ lines: ["Nothing was saved.", recomputed.text], reload: false, unconfirmed: false, fields: {} }, true);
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
        if (failure.unconfirmed || failure.reload) void queryClient.invalidateQueries({ queryKey: limitsKey(tenantId) });
        if (!isMounted()) {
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
          const requestName = name === "starts" || name === "startDate" ? "effectiveFrom" : name;
          const words =
            requestName === "value" || requestName === "effectiveFrom" || requestName === "contractRef" || requestName === "reason"
              ? failure.fields[requestName]
              : undefined;
          if (words === undefined) continue;
          // A refused start goes on the control in use: the date for a later day, Starts for "Today".
          if (name === "startDate" && values.starts !== "later") continue;
          if (name === "starts" && values.starts !== "today") continue;
          setError(name, { type: "server", message: words });
          if (!focused) setFocus(name);
          focused = true;
        }
        showProblem(failure, !focused);
        return;
      }
      if (isMounted()) onSaved();
    });
  };

  // The summary of what Save will do, from what is typed, the list as shown and the panel's clock.
  const summaryValue =
    definition.kind === "yesNo"
      ? typedValue === "true" || typedValue === "false"
        ? typedValue
        : undefined
      : (() => {
          const count = normalizeCount(typedValue);
          return count !== undefined && Number(count) <= maxCount ? count : undefined;
        })();
  const startAt = (at: Date) =>
    starts === "today" ? at.toISOString() : isSchedulableStartDay(startDate, today) ? utcDayStartInstant(startDate) : undefined;
  const describeAt = (at: Date) =>
    describeChange({
      entitlements,
      key: limitKey,
      definition,
      dealerName,
      stores,
      rooftopId: level,
      value: summaryValue,
      start: startAt(at),
      startsToday: starts === "today",
    });
  const nowLineAt = (at: Date) =>
    `Now: ${formatValue(definition, valueAt(entitlements, limitKey, level, at.toISOString()))} for ${levelWords(level, stores)}.${
      definition.allowance !== undefined ? " 0 means no limit." : ""
    }`;
  const described = describeAt(clockNow);
  const summary = described?.text;

  // Keep the clock fresh while the panel is open (every 15 seconds, and when the window gets focus), re-rendering only when the
  // sentence or "Now:" would read differently.
  const wordsAt = useRef<(at: Date) => string>(() => "");
  useEffect(() => {
    wordsAt.current = (at) => `${describeAt(at)?.text ?? ""}|${nowLineAt(at)}`;
  });
  // While a save is in flight the sentence must not move under it; the refresh waits until the save has settled.
  const saving = useRef(false);
  useEffect(() => {
    saving.current = busy;
  }, [busy]);
  const shownAt = useRef(clockNow);
  useEffect(() => {
    shownAt.current = clockNow;
  }, [clockNow]);
  const refreshClock = useCallback(() => {
    if (saving.current) return;
    const at = now();
    // No state update at all when the words would not change, so nothing re-renders.
    if (wordsAt.current(at) !== wordsAt.current(shownAt.current)) setClockNow(at);
  }, [now]);
  useEffect(() => {
    if (!busy) refreshClock();
  }, [busy, refreshClock]);
  useEffect(() => {
    const refresh = refreshClock;
    const timer = setInterval(refresh, 15_000);
    window.addEventListener("focus", refresh);
    return () => {
      clearInterval(timer);
      window.removeEventListener("focus", refresh);
    };
  }, [refreshClock]);

  const valueHelp = nowLineAt(clockNow);
  const unit = definition.allowance?.unit;

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h4 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        {title}
      </h4>
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            key={problem.id}
            tone={problem.tone ?? "bad"}
            title={problem.lines[0] ?? ""}
            action={
              problem.reload
                ? {
                    label: "Reload",
                    onClick: () => {
                      void onReload();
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
        <CharacterCount value={reasonTyped} max={maxReasonLength} />
        {unit !== undefined && starts === "today" && (
          <p className={styles.note}>
            {`Raising the allowance takes effect at once. Paused automated ${unit} resume, and the dealer gets a fresh warning at 80% of the new figure.`}
          </p>
        )}
        <p id={summaryId} className={styles.summary}>
          {summary ?? "Enter the new value and when it starts to see exactly what will be saved."}
        </p>
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy} aria-describedby={summaryId}>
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
