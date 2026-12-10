import { createContext, useCallback, useContext } from "react";
import { describeStepError, type StepErrorDescription } from "./onboardingReasons";
import type { Channel } from "./types";

/**
 * The channel whose words a wizard's codes are read in: texting by default; the email tab provides "Email", so a shared code such as
 * `test-send-no-customer` speaks of an address there and of a phone number on the texting tab.
 */
export const ReasonChannel = createContext<Channel>("Sms");

/** `describeStepError` in the words of the wizard's channel. */
export function useStepError(): (code: string) => StepErrorDescription {
  const channel = useContext(ReasonChannel);
  return useCallback((code: string) => describeStepError(code, channel), [channel]);
}
