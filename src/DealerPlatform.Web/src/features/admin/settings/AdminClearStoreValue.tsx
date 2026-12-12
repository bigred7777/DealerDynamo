import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { ifMatchFromRowVersion } from "../../../api/etag";
import { toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, useToast } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { channelIncluded } from "../../shared/contract";
import type { SettingProblem } from "../../shared/settingFailure";
import { clearSentence, formatValue, lowerFirst, sourceKind, type SettingView } from "../../settings/settingRows";
import { useAdminArea } from "../area/AdminAreaContext";
import { adminKey, isAdminAreaLeft } from "../area/adminKeys";
import { useAdminMutation } from "../area/useAdminMutation";
import { useAdminQuery } from "../area/useAdminQuery";
import { sessionEndReasonOf } from "../area/sessionEnd";
import { switchChannel, type AdminSettingRow } from "./adminSettingRows";
import { describeDealerSettingFailure, sessionEndedWords } from "./adminSettingWords";
import styles from "./AdminSettingsPage.module.css";
import { useSettingsAt } from "./useSettingsAt";

interface ClearVariables {
  key: string;
  rooftopId: string;
  rowVersion: string;
}

export interface AdminClearStoreValueProps {
  /** The store's row (its own value, with the store row's version), as the page shows it now. */
  row: AdminSettingRow;
  rooftopId: string;
  storeName: string;
  /** The clock for which contract periods are in effect. */
  now: () => Date;
  onClose: () => void;
  onDone: () => void;
  /** The store's own value was already gone (404): the page closes the panel and says `message`. */
  onGone: (message: string) => void;
  onBusyChange: (busy: boolean) => void;
}

type Shown = SettingProblem & { id: number; focus: boolean; tone: "bad" | "info" };
const plain = (lines: string[]): SettingProblem => ({ lines, reload: false, unconfirmed: false, gone: false, fields: {} });

/**
 * "Use the group's value again" ("Use the default again" for a store-only setting): removes the store's own value (`DELETE
 * /api/settings/{key}`, `If-Match` of the store row pinned when the panel opened), so the store follows the group's value, or the
 * default. The dealer only: the area refuses it in view-as mode and the page does not offer it there. Before confirming, the panel says
 * which value applies afterwards: for a setting with a group value, from a read of the group list made when it opens (pinned); for a
 * store-only setting, the default; for the texting and email switches, "stays off" when the store's contract does not include the
 * channel. A changed row behind it holds Confirm back until Reload; 412 or 428 offers Reload; 404 means it was already removed.
 */
export function AdminClearStoreValue({ row, rooftopId, storeName, now, onClose, onDone, onGone, onBusyChange }: AdminClearStoreValueProps) {
  const area = useAdminArea();
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const headingId = useId();
  const outcomeId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const staleRef = useRef<HTMLDivElement>(null);
  const storeOnly = row.definition.scope === "Rooftop";
  const channel = switchChannel(row.key);
  const name = lowerFirst(row.definition.name);
  // The store's list is the page's (same key, so no read of its own); the group's is read when the panel opens.
  const level = useSettingsAt(rooftopId);
  const group = useSettingsAt(null, !storeOnly);
  // Per visit in dealer mode (each opening reads the contract); view-as keeps the area's five minutes (each read is audited).
  const entitlements = useAdminQuery("/api/admin/entitlements", {}, { enabled: channel !== undefined, ...(area.mode === "dealer" ? { gcTime: 0 } : {}) });
  const [problem, setProblem] = useState<Shown | undefined>(undefined);
  const [ended, setEnded] = useState(false);
  // Set when Save (or Confirm) found the row changed: the banner explaining it takes focus once it is on screen, which may be a render
  // later than the press (after the re-check's answer reaches the page).
  const [staleFocusPending, setStaleFocusPending] = useState(false);
  const [pinned, setPinned] = useState(() => ({ value: row.view.value, rowVersion: row.view.rowVersion }));
  // What giving up the value is, as the row offered it when the panel opened ("remove": a value hidden behind the contract).
  const [kind] = useState(row.offer.clear);
  const removing = kind === "remove";
  // What the store will follow: the catalog default for a store-only setting, else the group's row as read when the panel opened.
  const defaultView: SettingView = { ...row.view, value: row.definition.defaultValue, source: "default", rowVersion: null };
  const [pinnedFallback, setPinnedFallback] = useState<{ view: SettingView | undefined; checked: boolean } | undefined>(() =>
    storeOnly ? { view: defaultView, checked: true } : undefined,
  );
  const liveFallback = storeOnly ? defaultView : group.data?.find((v) => v.key === row.key);
  const sameView = (a: SettingView | undefined, b: SettingView | undefined) => a?.value === b?.value && a?.source === b?.source;
  const stale =
    row.view.value !== pinned.value ||
    row.view.rowVersion !== pinned.rowVersion ||
    row.offer.clear !== kind ||
    (pinnedFallback !== undefined && liveFallback !== undefined && !sameView(liveFallback, pinnedFallback.view));

  useEffect(() => {
    if (storeOnly) return;
    const run = { cancelled: false };
    void group.refetch().then((fresh) => {
      if (run.cancelled) return;
      if (fresh.status === "error") {
        if (sessionEndReasonOf(fresh.error) !== undefined) return;
        setPinnedFallback({ view: fresh.data?.find((v) => v.key === row.key), checked: false });
        return;
      }
      setPinnedFallback({ view: fresh.data?.find((v) => v.key === row.key), checked: true });
    });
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
  const staleShown = stale;
  useEffect(() => {
    if (!staleFocusPending || !staleShown || staleRef.current === null) return;
    staleRef.current.focus();
    setStaleFocusPending(false);
  }, [staleFocusPending, staleShown]);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const isMounted = () => mounted.current;

  const clear = useAdminMutation({
    mutationFn: async (variables: ClearVariables, { api }) => {
      const { error, response } = await api.DELETE("/api/settings/{key}", {
        params: { path: { key: variables.key }, query: { rooftopId: variables.rooftopId }, header: ifMatchFromRowVersion(variables.rowVersion) },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: adminKey(area, "/api/settings") });
      toast.show(removing ? `${storeName} no longer has its own setting for ${name}.` : `${storeName} now uses ${followed} for ${name}.`);
    },
  });

  const [submitting, setSubmitting] = useState(false);
  const busy = submitting || clear.isPending;
  useEffect(() => {
    onBusyChange(busy);
    return () => {
      onBusyChange(false);
    };
  }, [busy, onBusyChange]);
  const checking = pinnedFallback === undefined || (channel !== undefined && entitlements.isPending);
  // What the store follows afterwards, in words, from the value pinned at opening (the group's, or the default when the group has none).
  const followsGroup = !storeOnly && pinnedFallback !== undefined && sourceKind(pinnedFallback.view?.source ?? "default") === "group";
  const followed = followsGroup ? "your group's value" : "the default";

  const showProblem = (next: SettingProblem, focus: boolean, tone: "bad" | "info" = "bad") => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus, tone }));
  };
  const repin = () => {
    setPinned({ value: row.view.value, rowVersion: row.view.rowVersion });
    if (liveFallback !== undefined) setPinnedFallback({ view: liveFallback, checked: true });
  };

  const onReload = async () => {
    const [fresh, fallback] = await Promise.all([level.refetch(), storeOnly ? Promise.resolve(undefined) : group.refetch()]);
    if (!isMounted()) return;
    if (fresh.status === "error" && sessionEndReasonOf(fresh.error) !== undefined) {
      setEnded(true);
      showProblem(plain([sessionEndedWords(area.mode)]), true);
      return;
    }
    // Re-pinned from the fresh read, as the change form does: one Reload is enough, and the outcome names the value now stored.
    const latest = fresh.status === "error" ? undefined : fresh.data?.find((v) => v.key === row.key);
    if (latest === undefined) {
      showProblem({ ...plain(["The latest value could not be loaded. Try Reload again."]), reload: true }, true);
      return;
    }
    setPinned({ value: latest.value, rowVersion: latest.rowVersion });
    if (fallback?.status === "success") setPinnedFallback({ view: fallback.data.find((v) => v.key === row.key), checked: true });
    showProblem(plain(["Reloaded. Check the values now shown, then try again."]), true, "info");
  };

  const confirm = async () => {
    await runOnce(async () => {
      const rowVersion = pinned.rowVersion;
      if (rowVersion === null || checking) return;
      if (ended) {
        setEnded(true);
        showProblem(plain([sessionEndedWords(area.mode)]), true);
        return;
      }
      if (stale) {
        setStaleFocusPending(true);
        return;
      }
      setProblem(undefined);
      setSubmitting(true);
      try {
        await clear.mutateAsync({ key: row.key, rooftopId, rowVersion });
      } catch (error) {
        if (isSessionEnded(error) || isAdminAreaLeft(error)) return;
        if (!isMounted()) {
          toast.show(`${storeName}'s own value was not removed.`, { tone: "bad" });
          return;
        }
        if (sessionEndReasonOf(error) !== undefined) {
          setEnded(true);
          showProblem(plain([sessionEndedWords(area.mode)]), true);
          return;
        }
        const failure = describeDealerSettingFailure(error, "clear");
        if (failure === undefined) return;
        if (failure.unconfirmed || failure.gone) void queryClient.invalidateQueries({ queryKey: adminKey(area, "/api/settings") });
        if (failure.gone) {
          onGone(failure.lines[0] ?? "");
          return;
        }
        showProblem(failure, true);
        return;
      } finally {
        if (isMounted()) setSubmitting(false);
      }
      if (isMounted()) onDone();
    });
  };

  const pinnedRow = { ...row, view: { ...row.view, value: pinned.value, rowVersion: pinned.rowVersion } };
  const outcome = (): string => {
    if (checking) return `Checking what ${storeName} will follow.`;
    if (removing && channel !== undefined) {
      const words = channel.words.charAt(0).toUpperCase() + channel.words.slice(1);
      return `${storeName}'s own setting for ${channel.words} is removed. ${words} stays off at ${storeName}, because your contract does not include ${channel.words} there.`;
    }
    if (channel !== undefined && entitlements.data !== undefined && !channelIncluded(channel.channel, entitlements.data, rooftopId, now())) {
      const own = formatValue(row.definition, pinned.value);
      const words = channel.words.charAt(0).toUpperCase() + channel.words.slice(1);
      return `${storeName}'s own value (${own}) is removed. ${words} stays off at ${storeName}, because your contract does not include ${channel.words} there.`;
    }
    const sentence = clearSentence(pinnedRow, storeName, pinnedFallback.view);
    return channel !== undefined && entitlements.isError
      ? `${sentence} We could not check your contract just now: if it does not include ${channel.words} at this store, ${channel.words} stays off.`
      : sentence;
  };
  const checkFailed = pinnedFallback?.checked === false;

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        {removing ? `Remove ${storeName}'s own setting for ${name}` : `Stop using ${storeName}'s own value for ${name}`}
      </h3>
      {/* Always present, so the notices below are announced when they appear. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {stale ? "Someone else changed this setting since you opened it." : checkFailed ? "We could not check your group's latest value." : ""}
      </span>
      {stale && (
        <div ref={staleRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            tone="warn"
            live={false}
            title="Someone else changed this setting since you opened it."
            action={
              row.offer.clear !== null
                ? {
                    label: "Reload",
                    onClick: () => {
                      repin();
                      setProblem(undefined);
                      headingRef.current?.focus();
                    },
                  }
                : { label: "Close", onClick: onClose }
            }
          >
            <p className={styles.line}>
              {row.offer.clear !== null
                ? `The store's own value is now ${formatValue(row.definition, row.view.value)}. Reload to see what this does now.`
                : "The store has no value of its own any more."}
            </p>
          </Banner>
        </div>
      )}
      {checkFailed && <Banner tone="warn" live={false} title="We could not check your group's latest value, so the value below may be out of date." />}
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
      <p id={outcomeId} className={styles.summary}>
        {outcome()}
      </p>
      <div className={styles.actions}>
        <Button
          variant="primary"
          busy={busy || checking}
          aria-describedby={outcomeId}
          onClick={() => {
            void confirm();
          }}
        >
          {removing ? "Remove this store's own setting" : followsGroup ? "Use the group's value" : "Use the default"}
        </Button>
        <Button variant="secondary" disabled={busy} onClick={onClose}>
          {removing ? "Keep it" : "Keep the store's own value"}
        </Button>
      </div>
    </section>
  );
}
