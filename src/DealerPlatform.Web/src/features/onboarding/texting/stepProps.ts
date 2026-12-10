import type { WizardStepState } from "../onboardingModel";
import type { OnboardingReady } from "../useOnboarding";

/** What every texting step component is given by the page. */
export interface TextingStepProps {
  tenantId: string;
  /** The dealer's name ("the whole group" is said with it). */
  dealerName: string;
  step: WizardStepState;
  ready: OnboardingReady;
  onRefresh: () => Promise<unknown>;
  /** A Closed dealer: nothing can be changed. */
  readOnly: boolean;
  /** The dealer is Suspended: nothing is sent (test texts included). */
  suspended: boolean;
  /** The unit's name: the dealer's name for the group's brand, else the store's name. */
  unitName: string;
  /** The first earlier step that is not done yet (its title), when the step cannot run yet. */
  blockedBy?: string | undefined;
  /** Why the step cannot run at all now, in words (for a store: texting is not in its contract). Wins over `blockedBy`. */
  unavailable?: string | undefined;
}

/** "Finish "Register brand" first." for `blockedBy`. */
export function blockedWords(blockedBy: string | undefined): string | undefined {
  return blockedBy === undefined ? undefined : `Finish "${blockedBy}" first.`;
}
