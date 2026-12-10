import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useForm, useWatch } from "react-hook-form";
import { z } from "zod";
import { ifMatchFromRowVersion } from "../../api/etag";
import { ApiError, reasonCodeOf, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import type { components } from "../../api/schema";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, Dialog, Field, TextArea, useToast } from "../../ui";
import { CharacterCount } from "../settings/CharacterCount";
import styles from "./Onboarding.module.css";
import { useOptionalActionStore } from "./actionStore";
import { serverStep, stepKey, trackSegment, unitOf } from "./onboardingModel";
import { useStepError } from "./reasonChannel";
import { serverStepStatus, stateWords, wordsForServerStatus } from "./onboardingStatus";
import { ReasonLines } from "./ReasonLines";
import { findStep, onboardingTabs } from "./stepCatalog";
import { useWizard } from "./wizardContext";
import type { OnboardingTrack, StepView } from "./types";
import { onboardingKey, type OnboardingData } from "./useOnboarding";

type SetStepRequest = components["schemas"]["OpsSetStepRequest"];
/** The statuses staff may give a step completed by hand. */
export type ManualStatus = NonNullable<SetStepRequest["status"]>;

export const maxStepReasonLength = 500;

const schema = z.object({
  reason: z
    .string()
    .trim()
    .min(1, { error: "Enter a reason." })
    .max(maxStepReasonLength, { error: `Enter a reason of at most ${String(maxStepReasonLength)} characters.` }),
});
type Values = z.input<typeof schema>;

export interface SetStepDialogProps {
  tenantId: string;
  track: OnboardingTrack;
  /** The step's unit: null for the whole group, else the store. */
  rooftopId: string | null;
  /** The server's step name (`carrier-optout`, `live`). */
  step: string;
  /** The step as it was when the dialog opened: its row version is the one sent (`If-Match`), pinned until Reload. */
  openedWith: StepView | undefined;
  /** The status to give it. */
  target: ManualStatus;
  /** The dialog's title ("Mark carrier opt-out as done?"). */
  title: string;
  /** What this means, in plain words (shown above the reason). */
  children: ReactNode;
  confirmLabel: string;
  /** Help under the reason field. */
  reasonHelp?: string | undefined;
  /** Said in a toast once the change is saved and the dialog has closed. */
  doneMessage: string;
  /** `danger` for a change that stops something. Default `primary`. */
  tone?: "primary" | "danger" | undefined;
  onClose: () => void;
  /** Saved: the caller closes the dialog and places focus (the button that opened it may be gone). */
  onDone: () => void;
}

interface Problem {
  id: number;
  title: string;
  lines: ReactNode[];
  reload: boolean;
}

/**
 * Sets a step completed by hand (`setOnboardingStep`, `POST /ops/tenants/{id}/onboarding/{track}/{step}`,
 * `{rooftopId?, status, reason}`): "Mark as done", and later "Take this store out of live". A reason of 1 to 500 characters is
 * required (it is kept in the dealer's history). `If-Match` carries the step's row version from when the dialog opened, and only
 * when the step had a row then (the server refuses a version for a step with no row). 412 or 428: someone changed the step meanwhile;
 * the reason stays, and Reload reads the step again and pins its new version, saying its status now. 409 out of order names the step
 * to finish first. No answer or a 5xx: nothing was confirmed, the onboarding is read again, nothing is retried. The reason is free
 * text: the mutation keeps nothing once finished (`gcTime: 0`).
 *
 * Only a step completed by hand may be set Done here: for any other step (by its catalog definition) the dialog throws in
 * development and renders nothing in production; if such a request ever reached the server, its refusal
 * (`onboarding-step-provisioned`) is shown with its words.
 */
export function SetStepDialog(props: SetStepDialogProps) {
  const definition = findStep([props.track], props.step);
  if (props.target === "Done" && definition?.manual !== true) {
    if (import.meta.env.DEV) throw new Error(`${props.track}/${props.step} is not completed by hand: it cannot be marked done.`);
    return null;
  }
  return <SetStepForm {...props} />;
}

function SetStepForm({
  tenantId,
  track,
  rooftopId,
  step,
  openedWith,
  target,
  title,
  children,
  confirmLabel,
  reasonHelp,
  doneMessage,
  tone = "primary",
  onClose,
  onDone,
}: SetStepDialogProps) {
  const describeStepError = useStepError();
  const queryClient = useQueryClient();
  const store = useOptionalActionStore();
  const wizard = useWizard();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const formId = useId();
  const bannerRef = useRef<HTMLDivElement>(null);
  const [pinned, setPinned] = useState<string | null>(openedWith?.rowVersion ?? null);
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const [notice, setNotice] = useState("");
  const [reloading, setReloading] = useState(false);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  useEffect(() => {
    if (problem !== undefined) bannerRef.current?.focus();
  }, [problem]);

  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<Values>({ resolver: zodResolver(schema), defaultValues: { reason: "" } });
  const reason = useWatch({ control, name: "reason" });

  const change = useAppMutation({
    gcTime: 0,
    mutationFn: async ({ body, version }: { body: SetStepRequest; version: string | null }, { api }) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/onboarding/{track}/{step}", {
        params: {
          path: { tenantId, track: trackSegment(track), step },
          ...(version === null ? {} : { header: ifMatchFromRowVersion(version) }),
        },
        body,
      });
      if (!response.ok) throw toApiError(response, error);
    },
  });

  const show = (next: Omit<Problem, "id">) => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1 }));
  };

  const reload = async () => {
    setReloading(true);
    try {
      await queryClient.refetchQueries({ queryKey: onboardingKey(tenantId) }, { throwOnError: true });
      const data = queryClient.getQueryData<OnboardingData>(onboardingKey(tenantId));
      const latest = serverStep(unitOf(data?.tracks ?? [], track, rooftopId), step);
      const definition = findStep([track], step);
      const words =
        latest === undefined || definition === undefined || data === undefined
          ? stateWords.notStarted
          : serverStepStatus(latest, { definition, now: new Date(data.readAt + data.offsetMs) }).words;
      setPinned(latest?.rowVersion ?? null);
      setProblem(undefined);
      setNotice(`This step is now: ${words}. Check that this change is still right.`);
    } catch {
      show({ title: "The step could not be read again.", lines: ["Try again in a moment. What you typed is still here."], reload: true });
    } finally {
      setReloading(false);
    }
  };

  const failed = (error: unknown) => {
    if (!(error instanceof ApiError) || error.status >= 500) {
      void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
      if (!mounted.current) {
        toast.show("We could not confirm whether the step changed. Check its status before you try again.", { tone: "bad" });
        return;
      }
      show({
        title: "We could not confirm whether the step changed.",
        lines: ["Its status has been read again. Close this window and check it before you try again."],
        reload: false,
      });
      return;
    }
    if (error.status === 401) return;
    if (!mounted.current) {
      toast.show("The step was not changed.", { tone: "bad" });
      return;
    }
    if (error.status === 412 || error.status === 428) {
      show({ title: "Someone else changed this step after you opened this window, so nothing was changed.", lines: ["What you typed is still here."], reload: true });
      return;
    }
    if (error.status === 400 && error.fieldErrors?.["reason"] !== undefined) {
      setError("reason", { type: "server", message: `Enter a reason of 1 to ${String(maxStepReasonLength)} characters.` });
      setFocus("reason");
      return;
    }
    if (error.status === 403) {
      show({ title: "You do not have access to change this dealer's setup.", lines: ["If you think you should, ask whoever manages staff accounts."], reload: false });
      return;
    }
    const code = reasonCodeOf(error);
    const tabTracks = onboardingTabs.texting.includes(track) ? onboardingTabs.texting : onboardingTabs.email;
    const blocking = error.blockingStep === undefined ? undefined : findStep([track, ...tabTracks], error.blockingStep, wizard?.mode);
    show({
      title: code === undefined ? "The step was not changed." : describeStepError(code).title,
      lines: [
        ...(blocking === undefined ? [] : [`Finish "${blocking.title}" first.`]),
        ...(code === undefined ? [error.message] : [<ReasonLines key="reason" code={code} />]),
      ],
      reload: false,
    });
  };

  const onSubmit = async (values: Values) => {
    await runOnce(async () => {
      try {
        await change.mutateAsync({ body: { rooftopId, status: target, reason: values.reason.trim() }, version: pinned });
      } catch (error) {
        if (isSessionEnded(error)) return;
        failed(error);
        return;
      }
      // The toast says it: the rail does not say the step's new status again.
      const definition = findStep([track], step);
      const words = wordsForServerStatus(target);
      if (definition !== undefined && words !== undefined) store?.expectChange(stepKey(track, rooftopId, definition.id), words);
      void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
      onDone();
      toast.show(doneMessage);
    });
  };

  const busy = isSubmitting || change.isPending;
  return (
    <Dialog
      title={title}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          <Button type="submit" form={formId} variant={tone} busy={busy || reloading}>
            {confirmLabel}
          </Button>
        </>
      }
    >
      <div className={styles.dialogText}>
        {problem !== undefined && (
          <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
            <Banner
              key={problem.id}
              tone="bad"
              title={problem.title}
              action={
                problem.reload
                  ? {
                      label: "Reload",
                      onClick: () => {
                        void reload();
                      },
                    }
                  : undefined
              }
            >
              {problem.lines.map((line, index) => (
                <div key={index} className={styles.line}>
                  {line}
                </div>
              ))}
            </Banner>
          </div>
        )}
        <span aria-live="polite" aria-atomic="true" className={styles.muted}>
          {notice}
        </span>
        {children}
        <form
          id={formId}
          noValidate
          onSubmit={(event) => {
            setProblem(undefined);
            void handleSubmit(onSubmit)(event);
          }}
        >
          <Field label="Reason" required help={reasonHelp ?? "Why you are making this change. It is kept in the dealer's history with your name."} error={errors.reason?.message}>
            <TextArea {...register("reason")} />
          </Field>
          <CharacterCount value={reason} max={maxStepReasonLength} />
        </form>
      </div>
    </Dialog>
  );
}
