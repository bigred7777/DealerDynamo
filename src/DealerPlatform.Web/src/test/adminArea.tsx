import { useMemo, type ReactNode } from "react";
import { dealerArea, viewAsArea } from "../features/admin/area/AdminAreaContext";
import { AdminAreaProvider } from "../features/admin/area/AdminAreaProvider";
import type { SessionEndReason } from "../features/admin/area/sessionEnd";

const fakeViewerEmail = "staff.person@example.com";

export interface ViewAsTestAreaProps {
  tenantId: string;
  sessionId: string;
  viewerName?: string | null;
  /** Default: does nothing. Pass `recordSessionLosses().onSessionLost` to see what the area reported. */
  onSessionLost?: (reason: SessionEndReason) => void;
  children: ReactNode;
}

const ignore = () => undefined;

/**
 * For tests: the area in view-as mode, as Task 10's `ViewAsProvider` will provide it, without starting a session. Pair it with
 * `fakeAdminServer({ caller: "operator", sessions: [...] })` for a session the fake accepts.
 */
export function ViewAsTestArea({ tenantId, sessionId, viewerName = fakeViewerEmail, onSessionLost = ignore, children }: ViewAsTestAreaProps) {
  const value = useMemo(() => viewAsArea({ tenantId, sessionId, viewerName, onSessionLost }), [tenantId, sessionId, viewerName, onSessionLost]);
  return <AdminAreaProvider value={value}>{children}</AdminAreaProvider>;
}

/** For tests of area screens that need no sign-in: the area in dealer mode for `tenantId` (the app uses `DealerAdminProvider`). */
export function DealerTestArea({ tenantId, viewerName = "Dana Example", children }: { tenantId: string; viewerName?: string | null; children: ReactNode }) {
  const value = useMemo(() => dealerArea({ tenantId, viewerName }), [tenantId, viewerName]);
  return <AdminAreaProvider value={value}>{children}</AdminAreaProvider>;
}
