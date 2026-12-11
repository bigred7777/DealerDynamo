import { useEffect, useRef, useState } from "react";
import { useLocation, useNavigate } from "react-router";
import { navigationFocusAttribute } from "../../app/ConsoleFrame";
import { Banner } from "../../ui";
import styles from "./ViewAsRoute.module.css";
import { readViewAsEnded } from "./viewAsEnded";
import { endedNotice, notSentLine } from "./viewAsWords";

/**
 * On the dealer's page after a view as the dealer was stopped by the server or by the clock: why, in plain words, and that nothing
 * unsaved was sent. Read once from the router state (`viewAsEnded`), which is then cleared, so a reload does not show it again. It
 * takes focus (the person did not choose to leave the view).
 */
export function ViewAsEndedNotice({ tenantName }: { tenantName: string }) {
  const location = useLocation();
  const navigate = useNavigate();
  const [reason] = useState(() => readViewAsEnded(location.state));
  const ref = useRef<HTMLDivElement>(null);

  const present = readViewAsEnded(location.state) !== undefined;
  useEffect(() => {
    if (present) {
      void navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace: true, state: null });
    }
  }, [present, location.pathname, location.search, location.hash, navigate]);

  useEffect(() => {
    if (reason !== undefined) ref.current?.focus();
  }, [reason]);

  if (reason === undefined) return null;
  return (
    <div ref={ref} tabIndex={-1} className={styles.notice} {...{ [navigationFocusAttribute]: "" }}>
      <Banner tone="warn" title={endedNotice(reason, tenantName)}>
        <p className={styles.line}>{notSentLine}</p>
      </Banner>
    </div>
  );
}
