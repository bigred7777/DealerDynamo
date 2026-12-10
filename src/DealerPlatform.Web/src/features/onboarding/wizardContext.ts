import { createContext, useContext } from "react";
import type { WizardStep } from "./WizardLayout";

export interface WizardContextValue {
  current: string;
  /** The step after `id` in the rail, if any. */
  nextOf: (id: string) => WizardStep | undefined;
  /** Select a step as the person's own choice: its heading takes focus once it is shown. */
  select: (id: string) => void;
  /** The step's number in the rail (1 and up), or undefined for one not in it. */
  numberOf: (id: string) => number | undefined;
}

export const WizardContext = createContext<WizardContextValue | undefined>(undefined);

/** Inside `WizardLayout`: the selection, for `StepPanel`'s Next. Undefined outside one. */
export function useWizard(): WizardContextValue | undefined {
  return useContext(WizardContext);
}
