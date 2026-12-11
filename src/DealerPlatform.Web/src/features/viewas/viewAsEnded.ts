import { sessionEndReasons, type SessionEndReason } from "../admin/area/sessionEnd";

/** Router state for the dealer's page after a view was stopped by the server or the clock: the reason code only, nothing else. */
export interface ViewAsEndedState {
  viewAsEnded: SessionEndReason;
}

export function viewAsEndedState(reason: SessionEndReason): ViewAsEndedState {
  return { viewAsEnded: reason };
}

/** The reason in `state`, if it is a `ViewAsEndedState` with one of the four codes; anything else is ignored. */
export function readViewAsEnded(state: unknown): SessionEndReason | undefined {
  if (typeof state !== "object" || state === null || !("viewAsEnded" in state)) return undefined;
  const value: unknown = state.viewAsEnded;
  return sessionEndReasons.find((reason) => reason === value);
}
