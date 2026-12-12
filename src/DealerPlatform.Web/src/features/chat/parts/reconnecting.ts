import { useRealtimeState } from "../../../app/useRealtime";

/** The name of the region a shell keeps the reconnecting line in (`ConsoleFrame`'s banner, mounted at all times). */
export const reconnectingRegionLabel = "Connection";
export const reconnectingLine = "Reconnecting. New messages may be delayed.";

/** Whether the realtime connection is trying to come back (after a drop, or a first attempt that failed). */
export function useReconnecting(): boolean {
  return useRealtimeState() === "reconnecting";
}
