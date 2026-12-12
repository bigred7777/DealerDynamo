import { Banner } from "../../../ui";
import { reconnectingLine, useReconnecting } from "./reconnecting";

/**
 * The one line a chat shell shows while the live connection is lost (the pages keep working by re-reading, and on reconnecting every chat
 * query is read again). The polite status node is always mounted, empty while connected, and the line is put into it when the connection
 * is lost, so screen readers announce it (a status mounted with its text already inside often is not). For the dealership area's shell and
 * the staff console's: mount it at all times, in the shell's banner region named `reconnectingRegionLabel`.
 */
export function ReconnectingBanner() {
  const reconnecting = useReconnecting();
  return <div role="status">{reconnecting && <Banner tone="info" title={reconnectingLine} live={false} />}</div>;
}
