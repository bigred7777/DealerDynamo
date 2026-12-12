import { Banner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { reconnectingLine, useReconnecting } from "./reconnecting";

/**
 * The line a chat shell shows while the live connection is lost (the pages keep working by re-reading, and on reconnecting every chat
 * query is read again): nothing while connected. Mount it, only while `useReconnecting()` is true, in the shell's banner region named
 * `reconnectingRegionLabel`. It is not a live region: `ReconnectingAnnouncer` says the line, so it is not read twice.
 */
export function ReconnectingBanner() {
  if (!useReconnecting()) return null;
  return <Banner tone="info" title={reconnectingLine} live={false} />;
}

/**
 * The words of `ReconnectingBanner` for screen readers: a visually hidden polite node, mounted at all times by the shell (so it is
 * announced when the line is put in; a live node mounted with its text often is not), empty while connected.
 */
export function ReconnectingAnnouncer() {
  const reconnecting = useReconnecting();
  return (
    <p aria-live="polite" className={shared.visuallyHidden} data-testid="reconnecting-announcer">
      {reconnecting ? reconnectingLine : ""}
    </p>
  );
}
