import { createContext } from "react";

/**
 * The code for support the step panel shows under the step's status right now (undefined when it shows none), for the outcome
 * rendered inside it: the outcome leaves its own codes out only when they are this one, so a code is never hidden in both places.
 */
export const StepCodeContext = createContext<string | undefined>(undefined);
