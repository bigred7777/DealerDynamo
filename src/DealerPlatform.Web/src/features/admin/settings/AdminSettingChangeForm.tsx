import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../../api/etag";
import { toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Field, useToast } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import type { SettingProblem } from "../../shared/settingFailure";
import { SettingValueField } from "../../shared/SettingValueField";
import { controlHelp, normalizeValue, settingValueSchema, zoneHelp, type SettingValueValues } from "../../shared/settingValues";
import { timeZoneShortName } from "../../shared/timeZones";
import { changeSentence, currentWords, formatValue, isAlreadyOwnValue, lowerFirst, sourceKind, type SettingView, type Store } from "../../settings/settingRows";
import { useAdminArea } from "../area/AdminAreaContext";
import { adminKey, isAdminAreaLeft } from "../area/adminKeys";
import { useAdminMutation } from "../area/useAdminMutation";
import { sessionEndReasonOf } from "../area/sessionEnd";
import { dealerLevelWords, samePinned, type AdminSettingRow } from "./adminSettingRows";
import { describeDealerSettingFailure, sessionEndedWords, viewAsRecordedLine } from "./adminSettingWords";
import styles from "./AdminSettingsPage.module.css";
import { useSettingsAt } from "./useSettingsAt";

interface PutVariables {
  key: string;
  rooftopId: string | null;
  value: string;
  /** The row version at this level as pinned, or null when the level has no value of its own (then no If-Match is sent). */
  rowVersion: string | null;
}

export interface AdminSettingChangeFormProps {
  /** The row as the page shows it now (latest read). The form pins its value, source and version when it opens. */
  row: AdminSettingRow;
  /** The level: null for the whole group, or a store id. */
  rooftopId: string | null;
  stores: readonly Store[];
  /** The time zone (a Windows id) at this level, from the list's own Time zone row, or null when not set. */
  zone: string | null;
  /** For a sending-hours setting: the other end in use at this level, as a sentence. */
  pairLine?: string | undefined;
  onClose: () => void;
  onSaved: () => void;
  onBusyChange: (busy: boolean) => void;
}

type Shown = SettingProblem & { id: number; focus: boolean; tone: "bad" | "info" };
const plain = (lines: string[]): SettingProblem => ({ lines, reload: false, unconfirmed: false, gone: false, fields: {} });

/** The shared summary sentence, in the dealer's words for the group ("your whole group"). */
function dealerSentence(sentence: string | undefined): string | undefined {
  return sentence?.replace(" for the whole group ", " for your whole group ");
}

/**
 * The dealer's change panel (`/admin/settings`, and for staff viewing as the dealer): the same inputs and value rules as the staff
 * console's panel (`features/shared`), no reason field (the server takes none), and the sentence above Save saying exactly what will
 * change and for which stores. In view-as mode it says how the change is recorded.
 *
 * One write: `PUT /api/settings/{key}` through `useAdminMutation`, with `If-Match` from the version pinned when the panel opened, and only
 * when the level had a value of its own then. With no version to protect it, Save first reads the level again (the panel's own query) and
 * sends nothing if a value has appeared or the read fails. A changed row behind the panel (a background read) holds Save back until Reload;
 * a row that can no longer be changed here says so, with Close; the panel is never closed for a read. 412 and 428 keep what was typed
 * and offer Reload. An unchanged value is not sent. A refusal because the session ended (view-as) holds Save back for good: the area's
 * provider leaves the view.
 */
export function AdminSettingChangeForm({ row, rooftopId, stores, zone, pairLine, onClose, onSaved, onBusyChange }: AdminSettingChangeFormProps) {
  const area = useAdminArea();
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const level = useSettingsAt(rooftopId);
  const headingId = useId();
  const summaryId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const staleRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<Shown | undefined>(undefined);
  const [ended, setEnded] = useState(false);
  // Set when Save (or Confirm) found the row changed: the banner explaining it takes focus once it is on screen, which may be a render
  // later than the press (after the re-check's answer reaches the page).
  const [staleFocusPending, setStaleFocusPending] = useState(false);
  const [pinned, setPinned] = useState<Pick<SettingView, "value" | "source" | "rowVersion">>(() => ({
    value: row.view.value,
    source: row.view.source,
    rowVersion: row.view.rowVersion,
  }));
  const pinnedRow = { ...row, view: { ...row.view, ...pinned }, source: sourceKind(pinned.source) };
  const unavailable = row.offer.kind !== "change";
  const stale = !unavailable && !samePinned(row.view, pinned);
  const definition = row.definition;
  const control = definition.control;
  const where = dealerLevelWords(rooftopId, stores);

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
  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);
  const staleShown = unavailable || stale;
  useEffect(() => {
    if (!staleFocusPending || !staleShown || staleRef.current === null) return;
    staleRef.current.focus();
    setStaleFocusPending(false);
  }, [staleFocusPending, staleShown]);

  const initial = pinned.value ?? "";
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control: formControl,
    formState: { errors, isSubmitting },
  } = useForm<SettingValueValues>({ resolver: zodResolver(settingValueSchema(control)), defaultValues: { value: initial }, shouldFocusError: true });
  const typed = useWatch({ control: formControl, name: "value" });

  const save = useAdminMutation({
    mutationFn: async (variables: PutVariables, { api }) => {
      const { error, response } = await api.PUT("/api/settings/{key}", {
        params: { path: { key: variables.key }, header: variables.rowVersion === null ? {} : ifMatchFromRowVersion(variables.rowVersion) },
        body: { rooftopId: variables.rooftopId, value: variables.value },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: (_data, variables) => {
      // A 204 has no body: read both levels again rather than trusting what was sent.
      void queryClient.invalidateQueries({ queryKey: adminKey(area, "/api/settings") });
      toast.show(`${definition.name} for ${dealerLevelWords(variables.rooftopId, stores)} changed to ${formatValue(definition, variables.value)}.`);
    },
  });

  const busy = isSubmitting || save.isPending;
  useEffect(() => {
    onBusyChange(busy);
    // A panel that goes away while saving must not leave the page busy.
    return () => {
      onBusyChange(false);
    };
  }, [busy, onBusyChange]);

  const showProblem = (next: SettingProblem, focus: boolean, tone: "bad" | "info" = "bad") => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus, tone }));
  };
  const sessionEnded = () => {
    setEnded(true);
    showProblem(plain([sessionEndedWords(area.mode)]), true);
  };
  const repin = (view: SettingView) => {
    setPinned({ value: view.value, source: view.source, rowVersion: view.rowVersion });
  };

  const onReload = async () => {
    const fresh = await level.refetch();
    if (!isMounted()) return;
    if (fresh.status === "error" && sessionEndReasonOf(fresh.error) !== undefined) {
      sessionEnded();
      return;
    }
    const latest = fresh.status === "error" ? undefined : fresh.data?.find((v) => v.key === row.key);
    if (latest === undefined) {
      showProblem({ ...plain(["The latest value could not be loaded. What you typed is still here. Try Reload again."]), reload: true }, true);
      return;
    }
    repin(latest);
    showProblem(plain(["Reloaded. Check the value now shown, then save again."]), true, "info");
  };

  const onSubmit = async (values: SettingValueValues) => {
    await runOnce(async () => {
      const value = normalizeValue(control, values.value);
      if (value === undefined) return; // the schema has already refused it
      if (ended) {
        sessionEnded();
        return;
      }
      if (unavailable || stale) {
        // Nothing is sent until Reload (or Close): a separate, deliberate action.
        setStaleFocusPending(true);
        return;
      }
      if (isAlreadyOwnValue(pinnedRow, rooftopId, value)) {
        showProblem(plain(["This is already the value. Nothing was sent."]), true, "info");
        return;
      }
      if (pinned.rowVersion === null) {
        // No version protects this write: read the level again first, and send nothing if a value has appeared meanwhile.
        const fresh = await level.refetch();
        if (!isMounted()) return;
        if (fresh.status === "error") {
          if (sessionEndReasonOf(fresh.error) !== undefined) {
            sessionEnded();
            return;
          }
          showProblem(plain(["We could not check the latest value, so nothing was sent.", "What you typed is still here. Try again."]), true);
          return;
        }
        const latest = fresh.data?.find((v) => v.key === row.key);
        if (latest === undefined || !samePinned(latest, pinned)) {
          setStaleFocusPending(true);
          return;
        }
      }
      try {
        await save.mutateAsync({ key: row.key, rooftopId, value, rowVersion: pinned.rowVersion });
      } catch (error) {
        if (isSessionEnded(error) || isAdminAreaLeft(error)) return;
        if (!isMounted()) {
          toast.show(`${definition.name} was not changed.`, { tone: "bad" });
          return;
        }
        if (sessionEndReasonOf(error) !== undefined) {
          sessionEnded();
          return;
        }
        const failure = describeDealerSettingFailure(error, "change");
        if (failure === undefined) return;
        if (failure.unconfirmed) void queryClient.invalidateQueries({ queryKey: adminKey(area, "/api/settings") });
        const words = failure.fields.value;
        if (words !== undefined) {
          setError("value", { type: "server", message: words });
          setFocus("value");
        }
        showProblem(failure, words === undefined);
        return;
      }
      if (isMounted()) onSaved();
    });
  };

  const typedValue = normalizeValue(control, typed);
  const zoneName = rooftopId === null || zone === null || zone === "" ? undefined : timeZoneShortName(zone);
  const summary = dealerSentence(changeSentence(pinnedRow, rooftopId, stores, typedValue, zoneName));
  const valueHelp = [
    `Now: ${currentWords(pinnedRow, rooftopId)}.`,
    pairLine,
    ...controlHelp(control),
    control.type === "time" ? zoneHelp(rooftopId === null ? "group" : "store", zone) : undefined,
  ]
    .filter((line) => line !== undefined)
    .join(" ");
  const notice = unavailable ? "This setting can no longer be changed here." : stale ? "Someone else changed this setting since you opened it." : "";

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        {`Change ${lowerFirst(definition.name)} for ${where}`}
      </h3>
      {area.mode === "viewAs" && <p className={styles.line}>{viewAsRecordedLine}</p>}
      {/* Always present, so the notices below are announced when they appear. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {notice}
      </span>
      {(unavailable || stale) && (
        <div ref={staleRef} tabIndex={-1} className={styles.bannerWrap}>
          {unavailable ? (
            <Banner tone="warn" live={false} title={notice} action={{ label: "Close", onClick: onClose }}>
              <p className={styles.line}>{`It is now ${currentWords(row, rooftopId)}. ${row.offer.kind === "note" ? row.offer.text : ""}`}</p>
            </Banner>
          ) : (
            <Banner
              tone="warn"
              live={false}
              title={notice}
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
          )}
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
          <SettingValueField control={control} field={register("value")} initial={initial} classNames={styles} />
        </Field>
        {control.type === "text" && <CharacterCount value={typed} max={control.maxLength} />}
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
