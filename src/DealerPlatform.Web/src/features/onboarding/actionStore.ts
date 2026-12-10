import { createContext, useContext } from "react";
import type { ActionOutcome } from "./useProvisioningAction";

/** An action's last outcome for one step, with a serial and whether it may take focus when shown (it arrived while shown). */
export interface TaggedOutcome {
  outcome: ActionOutcome<unknown>;
  serial: number;
  focus: boolean;
}

/**
 * The wizard's record of running actions and their outcomes, kept by `WizardLayout` (so it outlives a step's panel), keyed by step
 * key (`stepKey(track, rooftopId, stepId)`):
 * - `begin(key)` claims the step for one action (false while one runs for it): single-flight across remounts.
 * - `finish(key, title, outcome)` records the outcome and releases the step. On the step on screen it will take focus when shown;
 *   on another step it is announced once through the layout's announcer and shown, without focus, when the person returns.
 * - `expectChange(key, words)`: this person's own change to the step (to the status reading `words`) is said by its banner or toast,
 *   so the rail does not say it again when it lands. Called before the re-read that shows it.
 */
export interface ActionStore {
  busy: (key: string) => boolean;
  outcome: (key: string) => TaggedOutcome | undefined;
  begin: (key: string) => boolean;
  finish: (key: string, title: string, outcome: ActionOutcome<unknown> | undefined) => void;
  shown: (key: string, serial: number) => void;
  clear: (key: string) => void;
  expectChange: (key: string, words: string) => void;
}

export const ActionStoreContext = createContext<ActionStore | undefined>(undefined);

/** The wizard's action store; actions run only inside a `WizardLayout`. */
export function useActionStore(): ActionStore {
  const store = useContext(ActionStoreContext);
  if (store === undefined) throw new Error("Onboarding actions run inside a WizardLayout.");
  return store;
}

/** The store when inside a `WizardLayout`, else undefined (dialogs that also work alone). */
export function useOptionalActionStore(): ActionStore | undefined {
  return useContext(ActionStoreContext);
}
