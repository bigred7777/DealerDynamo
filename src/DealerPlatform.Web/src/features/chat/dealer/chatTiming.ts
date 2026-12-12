import { createContext, useContext } from "react";
import { systemNow } from "../../../app/clock";
import { systemEvery, type Every } from "../chatQueries";

/** Runs `run` once after `ms` milliseconds; returns a function that cancels it. Tests pass their own. */
export type After = (ms: number, run: () => void) => () => void;

export const systemAfter: After = (ms, run) => {
  const id = setTimeout(run, ms);
  return () => {
    clearTimeout(id);
  };
};

/**
 * The clock and timers of the dealership's chat area: the time (`now`), repeating timers (`every`) and one-off timers (`after`). The
 * app uses the real ones; tests provide their own through `ChatTimingContext`, so nothing waits in real time.
 */
export interface ChatTiming {
  now: () => Date;
  every: Every;
  after: After;
}

export const systemChatTiming: ChatTiming = { now: systemNow, every: systemEvery, after: systemAfter };

export const ChatTimingContext = createContext<ChatTiming>(systemChatTiming);

export function useChatTiming(): ChatTiming {
  return useContext(ChatTimingContext);
}

/** An `Every` that never runs: for a reader of a list whose re-reads another component already schedules. */
export const never: Every = () => () => undefined;
