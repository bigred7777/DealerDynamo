import { createContext, useContext } from "react";
import type { AccountMode } from "./stepCatalog";
import type { OnboardingTrack, TrackView } from "./types";
import type { WizardStep } from "./WizardLayout";

export interface WizardContextValue {
  current: string;
  /** The step after `id` in the rail, if any. */
  nextOf: (id: string) => WizardStep | undefined;
  /** Select a step as the person's own choice: its heading takes focus once it is shown. */
  select: (id: string) => void;
  /** The step's number in the rail (1 and up), or undefined for one not in it. */
  numberOf: (id: string) => number | undefined;
  /** The tracks as last read (to work out which unit a step the server names belongs to). */
  tracks: readonly TrackView[];
  /** The serial of the last read (`OnboardingReady.readSerial`): an outcome recorded before a later read is told apart by it. */
  readSerial: number;
  /** Whether step `id` of the unit (`track`, `rooftopId`) can be opened: it is in the rail, or the page can show its unit. */
  canSelectStep: (track: OnboardingTrack, rooftopId: string | null, id: string) => boolean;
  /** Open step `id` of the unit as the person's own choice (its heading takes focus once shown). */
  selectStep: (track: OnboardingTrack, rooftopId: string | null, id: string) => void;
  /** How the channel is set up: a step the server names is looked up among that mode's steps. */
  mode: AccountMode;
}

export const WizardContext = createContext<WizardContextValue | undefined>(undefined);

/** Inside `WizardLayout`: the selection, for `StepPanel`'s Next. Undefined outside one. */
export function useWizard(): WizardContextValue | undefined {
  return useContext(WizardContext);
}
