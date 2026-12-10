import type { QueryKey } from "@tanstack/react-query";
import { useCallback, useState } from "react";
import type { ApiClient } from "../../../api/client";
import { stepKey, type WizardStepState } from "../onboardingModel";
import type { TrackView } from "../types";
import { useProvisioningAction, type ActionOutcome, type SendResult } from "../useProvisioningAction";

export interface StepRunOptions<TValues, TData> {
  tenantId: string;
  step: WizardStepState;
  send: (api: ApiClient, values: TValues) => Promise<SendResult<TData>>;
  alsoRefresh?: readonly QueryKey[] | undefined;
  /** For a step that is not a server step: whether it is already done, read fresh just before a first run. */
  alreadyDone?: (() => Promise<boolean | "unread">) | undefined;
  /** The server's answer, as soon as it is known (see `useProvisioningAction`). */
  onAnswer?: ((outcome: ActionOutcome<TData>) => void) | undefined;
}

/** Whether the step is already waiting or done in freshly read tracks (someone else got there first). */
function underWay(step: WizardStepState) {
  const name = step.definition.serverStep;
  return (tracks: readonly TrackView[]) => {
    const latest = tracks
      .find((t) => t.track === step.definition.track)
      ?.units.find((u) => u.rooftopId === step.rooftopId)
      ?.steps.find((s) => s.step === name);
    return latest?.status === "WaitingOnProvider" || latest?.status === "Done";
  };
}

/**
 * A step's action behind its confirmation: `ask(values)` opens the confirmation for these values; `confirm({ rerun })` runs it
 * once (a first run checks, by a fresh read, that nobody got there first; a deliberate re-run does not), then closes it. One per
 * step component (the action belongs to `step`).
 */
export function useStepRun<TValues, TData>({ tenantId, step, send, alsoRefresh, alreadyDone, onAnswer }: StepRunOptions<TValues, TData>) {
  const action = useProvisioningAction({
    tenantId,
    owner: {
      key: stepKey(step.definition.track, step.rooftopId, step.definition.id),
      title: step.definition.title,
      track: step.definition.track,
      rooftopId: step.rooftopId,
      serverStep: step.definition.source === "step" ? step.definition.serverStep : null,
    },
    send,
    alsoRefresh,
    onAnswer,
  });
  const [pending, setPending] = useState<{ values: TValues; rerun: boolean } | undefined>(undefined);
  const { run } = action;
  const confirm = useCallback(async () => {
    if (pending === undefined) return;
    const fresh = step.definition.source === "step" && !pending.rerun ? underWay(step) : undefined;
    await run(pending.values, { alreadyUnderWay: fresh, alreadyDone: pending.rerun ? undefined : alreadyDone });
    setPending(undefined);
  }, [pending, run, step, alreadyDone]);
  return {
    action,
    pending,
    ask: (values: TValues, rerun = false) => {
      setPending({ values, rerun });
    },
    cancel: () => {
      setPending(undefined);
    },
    confirm,
  };
}
