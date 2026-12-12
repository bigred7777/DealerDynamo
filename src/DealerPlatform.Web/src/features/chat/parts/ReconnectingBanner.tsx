import { Banner } from "../../../ui";
import { reconnectingLine, useReconnecting } from "./reconnecting";

/**
 * The one line a chat shell shows while the live connection is lost: the pages keep working by re-reading, and on reconnecting every
 * chat query is read again. Nothing while connected. For the dealership area's shell and the staff console's, in their banner region
 * (named `reconnectingRegionLabel`; mount the region only while `useReconnecting()` is true).
 */
export function ReconnectingBanner() {
  if (!useReconnecting()) return null;
  return <Banner tone="info" title={reconnectingLine} />;
}
