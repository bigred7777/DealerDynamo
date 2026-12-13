import { createContext, useContext } from "react";
import { systemNow } from "../../../app/clock";
import { systemEvery, type Every } from "../chatQueries";

/** The clock of the staff console's dealer chat: the real one in the app; tests provide a fixed one through this context. */
export const StaffChatClockContext = createContext<() => Date>(systemNow);

export function useStaffChatNow(): () => Date {
  return useContext(StaffChatClockContext);
}

/** The repeating timer of the staff console's dealer chat (the inbox's re-read): the real one in the app; tests provide their own. */
export const StaffChatEveryContext = createContext<Every>(systemEvery);

export function useStaffChatEvery(): Every {
  return useContext(StaffChatEveryContext);
}
