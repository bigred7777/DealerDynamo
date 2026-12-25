import { useId, type RefObject } from "react";
import { Button, Pill } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import type { BoardVisit, MeRooftop, UpQueueEntry } from "../crmTypes";
import type { HandOver } from "./handOver";
import type { OpenVisitsQuery } from "./showroomQueries";
import { sinceEarlierDay, timeInStore, whenArrived } from "./showroomTime";
import { showroomWords } from "./showroomWords";
import { useKeepFocus } from "./visitFocus";
import { customerOf } from "./visitNames";
import { VisitListState, VisitWho } from "./VisitParts";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.open;
const change = showroomWords.visitChange;
const same = (a: string | null, b: string) => a?.toLowerCase() === b.toLowerCase();

export interface OpenVisitsProps {
  store: MeRooftop;
  query: OpenVisitsQuery;
  /** The store's up queue; undefined while it has not been read. */
  queue: readonly UpQueueEntry[] | undefined;
  /** The page's time. */
  now: Date;
  /** Opens the End visit dialog (the page holds it, so it outlives the row). */
  onEnd: (visit: BoardVisit) => void;
  /** Opens the dialog that asks before the visit is handed over or taken (the page holds it too). */
  onHand: (visit: BoardVisit, to: HandOver["to"]) => void;
  /** The section, for where focus goes when the page's dialog closes. */
  partRef: RefObject<HTMLElement | null>;
}

/**
 * "In the showroom now" (design 5.2): every visit at the store that has not ended, whatever day it began, the longest first. One from an
 * earlier day shows its date and stands out, so that somebody ends it. End visit is for people with `lead.write` at the store.
 *
 * A visit from today that is not one's own can be handed over (CRM return visits design 5.3): to the next person up by a manager
 * (`lead.assign`, and `lead.write`, which the server asks for), or to oneself by whoever can take customers. The buttons only open the
 * dialog that asks (`HandOverDialog`): rows move when the list is read again, so no press here writes anything.
 */
export function OpenVisits({ store, query, queue, now, onEnd, onHand, partRef }: OpenVisitsProps) {
  const { me, can, storeZone, storeHasZone } = useCrmArea();
  const storeId = store.rooftopId;
  const headingId = useId();
  const keepFocus = useKeepFocus(partRef);
  const ends = can("lead.write", storeId);
  const { data } = query;

  const takes = ends && queue?.find((m) => same(m.userId, me.userId))?.canTakeCustomers !== false;
  const handsOn = ends && can("lead.assign", storeId);

  const handButton = (visit: BoardVisit, to: HandOver["to"]) => (
    <Button
      variant="secondary"
      data-control={to}
      aria-label={change.of(change[to], customerOf(visit))}
      onClick={() => {
        onHand(visit, to);
      }}
    >
      {change[to]}
    </Button>
  );

  const row = (visit: BoardVisit) => {
    const since = sinceEarlierDay(visit.arrivedAt, now, storeZone);
    // From an earlier day the customer has most likely gone: it is to be ended. With no time zone the store has no day to go by.
    const canHand = !(storeHasZone && since !== undefined) && !same(visit.salespersonId, me.userId);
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
              onEnd(visit);
            }}
          >
            {words.end}
          </Button>
        )}
        {canHand && (handsOn || takes) && (
          <div className={styles.visitActions}>
            {handsOn && handButton(visit, "next")}
            {takes && handButton(visit, "me")}
          </div>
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
