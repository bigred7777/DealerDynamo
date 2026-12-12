import { createContext, useContext, useEffect } from "react";

/** The conversation on screen: a direct thread's id (lower case), "support", or none. */
export type OpenConversation = string | undefined;

export interface ChatShellContextValue {
  /** The id of the notice the page's h1 is described by (the administrator right lost on arrival), if one is shown. */
  noticeId: string | undefined;
  setOpen: (open: OpenConversation) => void;
}

export const ChatShellContext = createContext<ChatShellContextValue>({ noticeId: undefined, setOpen: () => undefined });

/**
 * Tells the shell which conversation is on screen (it announces that one's arrivals itself, and its unread messages are being read), so
 * the menu's counts and the shell's announcements leave it out. Cleared when the page goes.
 */
export function useOpenConversation(open: OpenConversation): void {
  const { setOpen } = useContext(ChatShellContext);
  useEffect(() => {
    setOpen(open);
    return () => {
      setOpen(undefined);
    };
  }, [open, setOpen]);
}
