import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../api/etag";
import { toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, Field, Select, TextArea, TextInput, useToast } from "../../ui";
import { timeZoneLabel, timeZoneOptions, timeZoneShortName } from "../dealers/timeZones";
import { CharacterCount } from "./CharacterCount";
import { maxReasonLength } from "./settingCatalog";
import { describeSettingFailure, type SettingProblem } from "./settingErrors";
import { normalizeValue, settingChangeSchema, timeBoundsMessage, type SettingChangeValues } from "./settingForm";
import { changeSentence, currentWords, formatValue, isAlreadyOwnValue, levelWords, lowerFirst, sourceKind, type SettingRow, type SettingView, type Store } from "./settingRows";
import shared from "../../ui/shared.module.css";
import styles from "./SettingsPage.module.css";
import { settingsKey, settingsListKey } from "./useSettings";

interface PutVariables {
  key: string;
  rooftopId: string | null;
  value: string;
  reason: string;
  /** The row version at this level as read, or null when there is no value at this level yet (then no If-Match is sent). */
  rowVersion: string | null;
}

export interface SettingChangeFormProps {
  tenantId: string;
  /**
   * The row as the page shows it now (latest read). The panel pins its value, source and row version when it opens and sends the pinned
   * version; when the live row differs, it says so and holds Save back until Reload re-pins.
   */
  row: SettingRow;
  /** The level: null for the whole group, or a store id. */
  rooftopId: string | null;
  stores: readonly Store[];
  /** The group's time zone (a Windows id), for the help of a time of day at the group level. */
  groupTimeZone: string | null;
  onClose: () => void;
  onSaved: () => void;
  onBusyChange: (busy: boolean) => void;
}

/**
 * The change panel of the settings tab (a panel on the page, below the table its row is in). The control matches the setting's type
 * (a choice in words for yes/no, a whole number within its limits, a choice, text with its length, a time of day with the time zone
 * it is read in, a time zone from the list), plus a required reason (every staff change is recorded with one). A sentence above
 * Save says exactly what will change. Values are checked before sending.
 *
 * One write: `opsPutSetting` at this level, with `If-Match` from the row version this page read when there is one (none when the
 * level has no value of its own yet: the server creates it). A 204 has no body: the list is read again. 412 or 428 (someone else
 * changed or created the value) keeps what was typed and offers Reload. A Time zone change also refreshes the dealer (its stores'
 * zones). The reason is free text: the mutation keeps nothing once finished (`gcTime: 0`).
 */
export function SettingChangeForm({ tenantId, row, rooftopId, stores, groupTimeZone, onClose, onSaved, onBusyChange }: SettingChangeFormProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const headingId = useId();
  const summaryId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<(SettingProblem & { id: number; focus: boolean; tone: "bad" | "info" }) | undefined>(undefined);
  const [pinned, setPinned] = useState<Pick<SettingView, "value" | "source" | "rowVersion">>(() => ({
    value: row.view.value,
    source: row.view.source,
    rowVersion: row.view.rowVersion,
  }));
  const pinnedRow: SettingRow = { ...row, view: { ...row.view, ...pinned }, source: sourceKind(pinned.source) };
  const stale = row.view.value !== pinned.value || row.view.source !== pinned.source || row.view.rowVersion !== pinned.rowVersion;
  const staleRef = useRef<HTMLDivElement>(null);
  const definition = row.definition;
  const control = definition.control;
  const level = levelWords(rooftopId, stores);
  const title = `Change ${row.known ? lowerFirst(definition.name) : definition.name} for ${level}`;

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
  const isMounted = () => mounted.current;

  const initial = pinned.value ?? "";
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control: formControl,
    formState: { errors, isSubmitting },
  } = useForm<SettingChangeValues>({
    resolver: zodResolver(settingChangeSchema(control)),
    defaultValues: { value: initial, reason: "" },
    shouldFocusError: true,
  });
  const [typed, reasonTyped] = useWatch({ control: formControl, name: ["value", "reason"] });

  const save = useAppMutation({
    // The reason (and a postal address) are free text: keep nothing once the run is over.
    gcTime: 0,
    mutationFn: async (variables: PutVariables, { api }) => {
      const { error, response } = await api.PUT("/ops/tenants/{tenantId}/settings/{key}", {
        params: {
          path: { tenantId, key: variables.key },
          header: variables.rowVersion === null ? {} : ifMatchFromRowVersion(variables.rowVersion),
        },
        body: { rooftopId: variables.rooftopId, value: variables.value, reason: variables.reason },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: (_data, variables) => {
      // A 204 has no body: read the lists again rather than trusting what was sent. The time zone also shows in the dealer's header
      // data (its stores' zones), so that is refreshed too.
      void queryClient.invalidateQueries({ queryKey: variables.key === "TimeZone" ? ["tenants"] : settingsKey(tenantId) });
      toast.show(`${definition.name} for ${levelWords(variables.rooftopId, stores)} changed to ${formatValue(definition, variables.value)}.`);
    },
  });

  const busy = isSubmitting || save.isPending;
  useEffect(() => {
    onBusyChange(busy);
    // A panel that goes away while saving (history navigation) must not leave the page busy.
    return () => {
      onBusyChange(false);
    };
  }, [busy, onBusyChange]);
  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  const showProblem = (next: SettingProblem, focus: boolean, tone: "bad" | "info" = "bad") => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus, tone }));
  };

  /** Takes the live row as the one the change is made against. */
  const repin = (view: SettingView) => {
    setPinned({ value: view.value, source: view.source, rowVersion: view.rowVersion });
  };

  const onReload = async () => {
    await queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
    if (!isMounted()) return;
    const fresh = queryClient.getQueryState(settingsListKey(tenantId, rooftopId));
    const latest = queryClient.getQueryData<SettingView[]>(settingsListKey(tenantId, rooftopId))?.find((v) => v.key === row.key);
    if (fresh?.status === "error" || latest === undefined) {
      showProblem(
        { lines: ["The latest value could not be loaded. What you typed is still here. Try Reload again."], reload: true, unconfirmed: false, gone: false, fields: {} },
        true,
      );
      return;
    }
    repin(latest);
    showProblem({ lines: ["Reloaded. Check the value now shown, then save again."], reload: false, unconfirmed: false, gone: false, fields: {} }, true, "info");
  };

  const onSubmit = async (values: SettingChangeValues) => {
    await runOnce(async () => {
      const value = normalizeValue(control, values.value);
      if (value === undefined) return; // the schema has already refused it
      if (stale) {
        // Someone else changed it since the panel opened: nothing is sent until Reload (a separate, deliberate action).
        staleRef.current?.focus();
        return;
      }
      if (isAlreadyOwnValue(pinnedRow, rooftopId, value)) {
        showProblem({ lines: ["This is already the value. Nothing was sent."], reload: false, unconfirmed: false, gone: false, fields: {} }, true, "info");
        return;
      }
      try {
        await save.mutateAsync({ key: row.key, rooftopId, value, reason: values.reason.trim(), rowVersion: pinned.rowVersion });
      } catch (error) {
        if (isSessionEnded(error)) return;
        const failure = describeSettingFailure(error, "change");
        if (failure === undefined) return;
        if (failure.unconfirmed) void queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
        if (!isMounted()) {
          toast.show(
            failure.unconfirmed
              ? `We could not confirm whether ${lowerFirst(definition.name)} changed. Check the settings before you try again.`
              : `${definition.name} was not changed.`,
            { tone: "bad" },
          );
          return;
        }
        let focused = false;
        for (const name of ["value", "reason"] as const) {
          const words = failure.fields[name];
          if (words === undefined) continue;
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

  const typedValue = normalizeValue(control, typed);
  const storeZone = rooftopId === null ? undefined : (stores.find((s) => s.id === rooftopId)?.timeZone ?? undefined);
  const zoneName = storeZone === undefined || storeZone === "" ? undefined : timeZoneShortName(storeZone);
  const summary = changeSentence(pinnedRow, rooftopId, stores, typedValue, zoneName);
  const now = `Now: ${currentWords(pinnedRow, rooftopId)}.`;
  const zoneHelp =
    control.type !== "time"
      ? undefined
      : rooftopId === null
        ? `Each store applies it in its own time zone.${groupTimeZone === null ? "" : ` The group's time zone is ${timeZoneLabel(groupTimeZone)}.`}`
        : (() => {
            const zone = stores.find((s) => s.id === rooftopId)?.timeZone;
            return zone === undefined || zone === null || zone === "" ? "In the store's time zone, which is not set." : `In the store's time zone: ${timeZoneLabel(zone)}.`;
          })();

  const staleWords = `Someone else changed this setting since you opened it. It is now ${currentWords(row, rooftopId)}.`;

  const valueField = () => {
    switch (control.type) {
      case "yesNo":
        return (
          <Select {...register("value")}>
            <option value="">Choose a value</option>
            <option value="true">{control.yes}</option>
            <option value="false">{control.no}</option>
          </Select>
        );
      case "choice":
        return (
          <Select {...register("value")}>
            <option value="">Choose a value</option>
            {control.options.map((option) => (
              <option key={option.value} value={option.value}>
                {option.label}
              </option>
            ))}
          </Select>
        );
      case "timeZone": {
        const listed = timeZoneOptions.some((o) => o.windowsId === initial);
        return (
          <Select {...register("value")}>
            <option value="">Choose a time zone</option>
            {!listed && initial !== "" && <option value={initial}>{initial}</option>}
            {timeZoneOptions.map((option) => (
              <option key={option.windowsId} value={option.windowsId}>
                {option.label}
              </option>
            ))}
          </Select>
        );
      }
      case "number":
        return <TextInput inputMode="numeric" autoComplete="off" className={styles.number} {...register("value")} />;
      case "time":
        return <TextInput type="time" className={styles.time} {...register("value")} />;
      case "text":
        return control.multiline ? (
          <TextArea {...register("value")} />
        ) : (
          <TextInput autoComplete="off" className={styles.text} {...register("value")} />
        );
      default:
        // A read-only setting never opens this panel.
        return <TextInput readOnly {...register("value")} />;
    }
  };

  const valueHelp = [
    now,
    control.type === "number" ? `A whole number from ${control.min.toLocaleString("en-US")} to ${control.max.toLocaleString("en-US")}${control.unit === "" ? "" : ` (${control.unit})`}.` : undefined,
    control.type === "text" ? `Up to ${control.maxLength.toLocaleString("en-US")} characters.` : undefined,
    control.type === "time" && control.role !== "any" ? timeBoundsMessage(control).replace(/^Choose a time /, "A time ") : undefined,
    zoneHelp,
  ]
    .filter((line) => line !== undefined)
    .join(" ");

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h4 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        {title}
      </h4>
      {/* Always present, so the notice below is announced when it appears. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {stale ? staleWords : ""}
      </span>
      {stale && (
        <div ref={staleRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            tone="warn"
            live={false}
            title="Someone else changed this setting since you opened it."
            action={{
              label: "Reload",
              onClick: () => {
                repin(row.view);
                setProblem(undefined);
                headingRef.current?.focus();
              },
            }}
          >
            <p className={styles.line}>{`It is now ${currentWords(row, rooftopId)}. Reload to make your change against that, then save. What you typed is kept.`}</p>
          </Banner>
        </div>
      )}
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            key={problem.id}
            tone={problem.tone}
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
          {valueField()}
        </Field>
        {control.type === "text" && <CharacterCount value={typed} max={control.maxLength} />}
        <Field label="Reason" required help="Why you are making this change. It is kept in the record with your name." error={errors.reason?.message}>
          <TextArea {...register("reason")} />
        </Field>
        <CharacterCount value={reasonTyped} max={maxReasonLength} />
        <p id={summaryId} className={styles.summary}>
          {summary ?? "Enter a valid new value to see exactly what will be saved."}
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
