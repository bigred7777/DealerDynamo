import { Outlet } from "react-router";
import { useChatCountsLive } from "../chatQueries";
import { useChatTiming } from "./chatTiming";
import { usePresenceHeartbeat } from "./usePresenceHeartbeat";

/**
 * The layout over both dealership areas, `/chat` and `/admin` (never "view as"): the user's status heartbeat and the live unread counts,
 * mounted once, so moving between the two areas neither restarts the one nor resubscribes the other. An administrator in `/admin` shows
 * as present to colleagues.
 */
export function DealershipLayout() {
  const { now, every, after } = useChatTiming();
  usePresenceHeartbeat({ now, every, after });
  useChatCountsLive();
  return <Outlet />;
}
