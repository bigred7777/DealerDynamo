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
import { describeSettingFailure, type SettingProblem } from "./settingErrors";
import { reasonOnlySchema, type ReasonOnlyValues } from "./settingForm";
import { clearSentence, lowerFirst, type SettingRow, type SettingView } from "./settingRows";
import styles from "./SettingsPage.module.css";
import { settingsKey } from "./useSettings";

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
  /** The same setting at the group level: what the store will follow. Undefined while it cannot be read. */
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
 * confirming. A refusal keeps the reason typed; 412 or 428 offers Reload; 404 means someone already removed it (the page says so).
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
  } = useForm<ReasonOnlyValues>({ resolver: zodResolver(reasonOnlySchema), defaultValues: { reason: "" }, shouldFocusError: true });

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
  }, [busy, onBusyChange]);

  const showProblem = (next: SettingProblem, focus: boolean, tone: "bad" | "info" = "bad") => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1, focus, tone }));
  };

  const onReload = async () => {
    await queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
    if (isMounted()) showProblem({ lines: ["Reloaded. Check the values now shown, then try again."], reload: false, unconfirmed: false, gone: false, fields: {} }, true, "info");
  };

  const onSubmit = async (values: ReasonOnlyValues) => {
    await runOnce(async () => {
      const rowVersion = row.view.rowVersion;
      if (rowVersion === null) return; // no own value to clear: the page does not offer Clear then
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
      <p id={outcomeId} className={styles.summary}>
        {clearSentence(row, storeName, fallback)}
      </p>
      <form
        noValidate
        className={styles.form}
        onSubmit={(event) => {
          setProblem(undefined);
          void handleSubmit(onSubmit)(event);
        }}
      >
        <Field label="Reason" required help="Why the store should follow the group value. It is kept in the record with your name." error={errors.reason?.message}>
          <TextArea {...register("reason")} />
        </Field>
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy} aria-describedby={outcomeId}>
            Clear back to the group value
          </Button>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Keep the store's value
          </Button>
        </div>
      </form>
    </section>
  );
}
