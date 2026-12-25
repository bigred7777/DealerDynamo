import { useId, type RefObject } from "react";
import { Button, Pill } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import type { BoardVisit } from "../crmTypes";
import type { OpenVisitsQuery } from "./showroomQueries";
import { sinceEarlierDay, timeInStore, whenArrived } from "./showroomTime";
import { showroomWords } from "./showroomWords";
import { useKeepFocus } from "./visitFocus";
import { customerOf } from "./visitNames";
import { VisitListState, VisitWho } from "./VisitParts";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.open;

export interface OpenVisitsProps {
  storeId: string;
  query: OpenVisitsQuery;
  /** The page's time. */
  now: Date;
  /** Opens the End visit dialog (the page holds it, so it outlives the row), for the visit in place `index`. */
  onEnd: (visit: BoardVisit, index: number) => void;
  /** The section, for where focus goes when the page's dialog closes. */
  partRef: RefObject<HTMLElement | null>;
}

/**
 * "In the showroom now" (design 5.2): every visit at the store that has not ended, whatever day it began, the longest first. One from an
 * earlier day shows its date and stands out, so that somebody ends it. End visit is for people with `lead.write` at the store.
 */
export function OpenVisits({ storeId, query, now, onEnd, partRef }: OpenVisitsProps) {
  const { can, storeZone } = useCrmArea();
  const headingId = useId();
  const keepFocus = useKeepFocus(partRef);
  const ends = can("lead.write", storeId);
  const { data } = query;

  const row = (visit: BoardVisit, index: number) => {
    const since = sinceEarlierDay(visit.arrivedAt, now, storeZone);
    return (
      <li key={visit.id} className={styles.visit} data-row={visit.id}>
        <div className={styles.visitFacts}>
          <VisitWho visit={visit} />
          <p className={styles.facts}>
            <span>{whenArrived(visit.arrivedAt, now, storeZone)}</span>
            {since === undefined ? <span>{timeInStore(visit.arrivedAt, now.toISOString())}</span> : <Pill tone="warn">{since}</Pill>}
          </p>
        </div>
        {ends && (
          <Button
            variant="secondary"
            data-control="end"
            aria-label={words.endOf(customerOf(visit))}
            onClick={() => {
              onEnd(visit, index);
            }}
          >
            {words.end}
          </Button>
        )}
      </li>
    );
  };

  return (
    <section aria-labelledby={headingId} className={styles.panel} ref={partRef} {...keepFocus}>
      <div className={styles.headingRow}>
        <h2 id={headingId} tabIndex={-1} className={styles.heading}>
          {words.heading}
        </h2>
        {data !== undefined && !data.more && <span className={styles.count}>{showroomWords.visits.count(data.visits.length)}</span>}
      </div>
      <VisitListState query={query} words={words}>
        {({ visits, more }) => (
          <>
            {more && <p className={styles.line}>{words.more}</p>}
            {visits.length === 0 ? (
              <p className={styles.line}>{words.empty}</p>
            ) : (
              <ul aria-label={words.list} className={styles.members}>
                {visits.map(row)}
              </ul>
            )}
          </>
        )}
      </VisitListState>
    </section>
  );
}
