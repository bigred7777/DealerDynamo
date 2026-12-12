import { createContext, useContext } from "react";
import { systemNow } from "../../../app/clock";

/** The clock of the staff console's dealer chat: the real one in the app; tests provide a fixed one through this context. */
export const StaffChatClockContext = createContext<() => Date>(systemNow);

export function useStaffChatNow(): () => Date {
  return useContext(StaffChatClockContext);
}
