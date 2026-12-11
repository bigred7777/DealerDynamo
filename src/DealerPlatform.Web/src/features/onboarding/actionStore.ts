import { createContext, useContext } from "react";
import type { ActionOutcome } from "./useProvisioningAction";

/**
 * An action's last outcome for one step: a serial; whether it may take focus when shown (it arrived while its step was shown);
 * `signature`, the step's status and last change as read right after the action (`status|updatedAt`; undefined when that re-read did
 * not land in time), so the outcome is no longer shown once the step has moved on for another reason; and `unread`, when the re-read
 * after the action did not land in time.
 */
export interface TaggedOutcome {
  outcome: ActionOutcome<unknown>;
  serial: number;
  focus: boolean;
  signature?: string | undefined;
  unread?: boolean | undefined;
  /** With `unread`: the serial of the last read when the outcome was recorded; a later read (a higher serial) hides the unread line. */
  unreadAfter?: number | undefined;
}

/** What a mounted `WizardLayout` lends the store: which step is on screen, its announcer, and the rail's "expected change" list. */
export interface WizardHost {
  currentKey: () => string | undefined;
  announce: (text: string) => void;
  expectChange: (key: string, words: string) => void;
}

/**
 * The record of a dealer's running onboarding actions and their outcomes, kept per dealer by `OnboardingActionsProvider` (inside the
 * dealer's page, so it outlives a step's panel and the person moving between the dealer's tabs; it is gone when the dealer changes or
 * the session ends, and never persisted), keyed by step key (`stepKey(track, rooftopId, stepId)`):
 * - `begin(key)` claims the step for one action (false while one runs for it): single-flight across remounts and tab changes.
 * - `finish(key, title, outcome, extra)` records the outcome and releases the step. On the step on screen it takes focus when shown;
 *   on another step, or with no wizard on screen, it is announced once by a mounted wizard (if any) and shown, without focus, when the
 *   person returns.
 * - `expectChange(key, words)`: this person's own change to the step (to the status reading `words`) is said by its banner or toast,
 *   so the rail does not say it again when it lands. Called before the re-read that shows it.
 * - `attach(host)`: a mounted `WizardLayout` lends its current step, announcer and rail; returns the detach function.
 */
export interface ActionStore {
  busy: (key: string) => boolean;
  outcome: (key: string) => TaggedOutcome | undefined;
  begin: (key: string) => boolean;
  finish: (key: string, title: string, outcome: ActionOutcome<unknown> | undefined, extra?: { signature?: string | undefined; unread?: boolean; unreadAfter?: number | undefined }) => void;
  shown: (key: string, serial: number) => void;
  clear: (key: string) => void;
  expectChange: (key: string, words: string) => void;
  attach: (host: WizardHost) => () => void;
  /**
   * Own-domain checks this person made in this session. `noteCheckedDomain(key, domain)` once the server has run a check of `domain` on
   * the verify step `key`, whatever it found; `checkedDomain(key, domain)` asks. The server does not stamp a check that leaves the step's
   * row as it was, so the row alone cannot tell a check of the domain requested now from an earlier domain's check that ended the same way.
   * A note belongs to one request of the domain: `forgetCheckedDomains(key)` drops every note of the verify step `key` once a domain is
   * requested again for its unit (the same domain requested again needs a new first check).
   */
  checkedDomain: (key: string, domain: string) => boolean;
  noteCheckedDomain: (key: string, domain: string) => void;
  forgetCheckedDomains: (key: string) => void;
}

export const ActionStoreContext = createContext<ActionStore | undefined>(undefined);

/** The dealer's action store; actions run only inside an `OnboardingActionsProvider` (the dealer's page). */
export function useActionStore(): ActionStore {
  const store = useContext(ActionStoreContext);
  if (store === undefined) throw new Error("Onboarding actions run inside an OnboardingActionsProvider.");
  return store;
}

/** The store when inside the dealer's page, else undefined (dialogs that also work alone). */
export function useOptionalActionStore(): ActionStore | undefined {
  return useContext(ActionStoreContext);
}
