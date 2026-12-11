import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../api/etag";
import { toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Field, maxReasonLength, TextArea, useToast } from "../../ui";
import { describeSettingFailure, type SettingProblem } from "./settingErrors";
import { reasonOnlySchema, type ReasonOnlyValues } from "./settingForm";
import { clearSentence, formatValue, lowerFirst, sourceKind, type SettingRow, type SettingView } from "./settingRows";
import shared from "../../ui/shared.module.css";
import styles from "./SettingsPage.module.css";
import { fetchSettingsList, settingsKey, settingsListKey } from "./useSettings";

interface ClearVariables {
  key: string;
  rooftopId: string;
  reason: string;
  rowVersion: string;
}

export interface ClearStoreValueProps {
  tenantId: string;
  /** The store's row (source "rooftop", with the store row's version). */
  row: SettingRow;
  rooftopId: string;
  storeName: string;
  /**
   * The same setting at the group level as the page has it (what the store will follow). The panel reads the group list again when it
   * opens and pins that answer; Confirm waits for it.
   */
  fallback: SettingView | undefined;
  onClose: () => void;
  onDone: () => void;
  /** The store's own value was already gone (404): the page closes the panel and says `message` where it persists. */
  onGone: (message: string) => void;
  onBusyChange: (busy: boolean) => void;
}

/**
 * "Clear back to the group value": removes the store's own value (`opsClearSetting`, `If-Match` of the store row, a required
 * reason), so the store follows the group value, or the default when the group has none. The panel says which value that is before
 * confirming, from a fresh read of the group list made when it opens. It pins the store row's version and value and that group value:
 * when either changes behind it, it says so and holds Confirm back until Reload re-pins. A refusal keeps the reason typed; 412 or 428
 * offers Reload; 404 means someone already removed it (the page says so).
 */
export function ClearStoreValue({ tenantId, row, rooftopId, storeName, fallback, onClose, onDone, onGone, onBusyChange }: ClearStoreValueProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const headingId = useId();
  const outcomeId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<(SettingProblem & { id: number; focus: boolean; tone: "bad" | "info" }) | undefined>(undefined);
  const name = row.known ? lowerFirst(row.definition.name) : row.definition.name;
  // A store-only setting has no group value: the store follows the default.
  const followed = row.definition.scope === "Rooftop" ? "the default" : "the group value";
  const [pinned, setPinned] = useState(() => ({ value: row.view.value, rowVersion: row.view.rowVersion }));
  // The group value the store will follow: read again when the panel opens (undefined until that read has answered or failed).
  const [pinnedFallback, setPinnedFallback] = useState<{ view: SettingView | undefined; checked: boolean } | undefined>(undefined);
  const [checkFailed, setCheckFailed] = useState(false);
  const staleRef = useRef<HTMLDivElement>(null);
  const pinnedRow: SettingRow = { ...row, view: { ...row.view, value: pinned.value, rowVersion: pinned.rowVersion } };
  const sameView = (a: SettingView | undefined, b: SettingView | undefined) => a?.value === b?.value && a?.source === b?.source;
  const stale =
    row.view.value !== pinned.value ||
    row.view.rowVersion !== pinned.rowVersion ||
    sourceKind(row.view.source) !== "store" ||
    (pinnedFallback !== undefined && fallback !== undefined && !sameView(fallback, pinnedFallback.view));

  useEffect(() => {
    const run = { cancelled: false };
    void (async () => {
      try {
        const fresh = await queryClient.query({
          queryKey: settingsListKey(tenantId, null),
          queryFn: ({ signal }) => fetchSettingsList(tenantId, null, signal),
          staleTime: 0,
        });
        if (!run.cancelled) setPinnedFallback({ view: fresh.find((v) => v.key === row.key), checked: true });
      } catch (error) {
        if (run.cancelled || isSessionEnded(error)) return;
        setCheckFailed(true);
        setPinnedFallback({ view: fallback, checked: false });
      }
    })();
    return () => {
      run.cancelled = true;
    };
    // Once, when the panel opens: later changes are compared against what was pinned.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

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
  const isMounted = () => mounted.current;

  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    formState: { errors, isSubmitting },
    control,
  } = useForm<ReasonOnlyValues>({ resolver: zodResolver(reasonOnlySchema), defaultValues: { reason: "" }, shouldFocusError: true });
  const reasonTyped = useWatch({ control, name: "reason" });

  const clear = useAppMutation({
    gcTime: 0, // the reason is free text
    mutationFn: async (variables: ClearVariables, { api }) => {
      const { error, response } = await api.DELETE("/ops/tenants/{tenantId}/settings/{key}", {
        params: {
          path: { tenantId, key: variables.key },
          query: { rooftopId: variables.rooftopId, reason: variables.reason },
          header: ifMatchFromRowVersion(variables.rowVersion),
        },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: (_data, variables) => {
      void queryClient.invalidateQueries({ queryKey: variables.key === "TimeZone" ? ["tenants"] : settingsKey(tenantId) });
      toast.show(`${storeName} no longer has its own ${name}.`);
    },
  });

  const busy = isSubmitting || clear.isPending;
  useEffect(() => {
    onBusyChange(busy);
    // A panel that goes away while saving (history navigation) must not leave the page busy.
    return () => {
      onBusyChange(false);
    };
  }, [busy, onBusyChange]);
  const checking = pinnedFallback === undefined;

  const repin = () => {
    setPinned({ value: row.view.value, rowVersion: row.view.rowVersion });
    setPinnedFallback({ view: fallback, checked: fallback !== undefined || (pinnedFallback?.checked ?? false) });
    if (fallback !== undefined) setCheckFailed(false);
  };

  const showProblem = (next: SettingProblem, focus: boolean, tone: "bad" | "info" = "bad") => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus, tone }));
  };

  const onReload = async () => {
    await queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
    if (!isMounted()) return;
    const own = queryClient.getQueryData<SettingView[]>(settingsListKey(tenantId, rooftopId))?.find((v) => v.key === row.key);
    const group = queryClient.getQueryData<SettingView[]>(settingsListKey(tenantId, null))?.find((v) => v.key === row.key);
    if (own !== undefined) setPinned({ value: own.value, rowVersion: own.rowVersion });
    if (group !== undefined) {
      setPinnedFallback({ view: group, checked: true });
      setCheckFailed(false);
    }
    showProblem({ lines: ["Reloaded. Check the values now shown, then try again."], reload: false, unconfirmed: false, gone: false, fields: {} }, true, "info");
  };

  const onSubmit = async (values: ReasonOnlyValues) => {
    await runOnce(async () => {
      const rowVersion = pinned.rowVersion;
      if (rowVersion === null || checking) return; // no own value to clear (the page does not offer Clear then), or still checking
      if (stale) {
        staleRef.current?.focus();
        return;
      }
      try {
        await clear.mutateAsync({ key: row.key, rooftopId, reason: values.reason.trim(), rowVersion });
      } catch (error) {
        if (isSessionEnded(error)) return;
        const failure = describeSettingFailure(error, "clear");
        if (failure === undefined) return;
        if (failure.unconfirmed || failure.gone) void queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
        if (!isMounted()) {
          toast.show(failure.unconfirmed ? `We could not confirm whether ${storeName}'s own value was removed.` : `${storeName}'s own value was not removed.`, {
            tone: "bad",
          });
          return;
        }
        if (failure.gone) {
          onGone(failure.lines[0] ?? "");
          return;
        }
        if (failure.fields.reason !== undefined) {
          setError("reason", { type: "server", message: failure.fields.reason });
          setFocus("reason");
          showProblem(failure, false);
          return;
        }
        showProblem(failure, true);
        return;
      }
      if (isMounted()) onDone();
    });
  };

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h4 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        {`Clear ${storeName}'s own ${name}`}
      </h4>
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
      {/* Always present, so the notices below are announced when they appear. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {stale ? "Someone else changed this setting since you opened it." : checkFailed ? `We could not check ${followed === "the default" ? "the default" : "the latest group value"}.` : ""}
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
                repin();
                setProblem(undefined);
                headingRef.current?.focus();
              },
            }}
          >
            <p className={styles.line}>
              {sourceKind(row.view.source) === "store"
                ? `The store's own value is now ${formatValue(row.definition, row.view.value)}${fallback === undefined ? "" : `, and the group value is ${formatValue(row.definition, fallback.value)}`}. Reload to see what clearing does now.`
                : "The store has no value of its own any more. Close this panel."}
            </p>
          </Banner>
        </div>
      )}
      {checkFailed && (
        <Banner
          tone="warn"
          live={false}
          title={`We could not check ${followed === "the default" ? "the default" : "the latest group value"}, so the value below may be out of date.`}
        />
      )}
      <p id={outcomeId} className={styles.summary}>
        {checking ? `Checking ${followed} this store will follow.` : clearSentence(pinnedRow, storeName, pinnedFallback.view)}
      </p>
      <form
        noValidate
        className={styles.form}
        onSubmit={(event) => {
          setProblem(undefined);
          void handleSubmit(onSubmit)(event);
        }}
      >
        <Field label="Reason" required help={`Why the store should follow ${followed}. It is kept in the record with your name.`} error={errors.reason?.message}>
          <TextArea {...register("reason")} />
        </Field>
        <CharacterCount value={reasonTyped} max={maxReasonLength} />
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy || checking} aria-describedby={outcomeId}>
            Clear back to {followed}
          </Button>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Keep the store's value
          </Button>
        </div>
      </form>
    </section>
  );
}
