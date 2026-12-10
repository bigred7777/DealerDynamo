import { createContext, useContext } from "react";

export const StepReadOnlyContext = createContext(false);

/** Inside a `StepPanel`'s inputs: true when nothing can be changed (a Closed dealer). Show values as text then. */
export function useStepReadOnly(): boolean {
  return useContext(StepReadOnlyContext);
}
