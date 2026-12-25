import { useEffect, useId, useRef, useState, type RefObject } from "react";
import { currentSessionGeneration } from "../../../api/queryClient";
import { Banner, Button, Pill, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import type { BoardVisit, MeRooftop, UpQueueEntry } from "../crmTypes";
import { useHandOver, type HandOver, type VisitChangeRefusal } from "./handOver";
import type { OpenVisitsQuery } from "./showroomQueries";
import { sinceEarlierDay, timeInStore, whenArrived } from "./showroomTime";
import { showroomWords } from "./showroomWords";
import { useKeepFocus } from "./visitFocus";
import { refusalElsewhere, refusalWords } from "./visitChangeWords";
import { customerOf, nameOfSalesperson } from "./visitNames";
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
  /** The section, for where focus goes when the page's dialog closes. */
  partRef: RefObject<HTMLElement | null>;
}

/**
 * "In the showroom now" (design 5.2): every visit at the store that has not ended, whatever day it began, the longest first. One from an
 * earlier day shows its date and stands out, so that somebody ends it. End visit is for people with `lead.write` at the store.
 *
 * A visit from today that is not one's own can be handed over with one press (CRM return visits design 5.3): to the next person up by a
 * manager (`lead.assign`, and `lead.write`, which the server asks for), or to oneself by whoever can take customers. Until the list has been
 * read again nothing else here can be pressed, so that a second press does not hand the visit on once more; nor is one handed over while
 * another save runs at the store. It went through: a toast. It did
 * not, or nobody can tell: that is said above the list, or in a toast that names the store when this has gone meanwhile.
 */
export function OpenVisits({ store, query, queue, now, onEnd, partRef }: OpenVisitsProps) {
  const { me, can, canNow, storeZone, storeHasZone } = useCrmArea();
  const storeId = store.rooftopId;
  const toast = useToast();
  const headingId = useId();
  const keepFocus = useKeepFocus(partRef);
  const ends = can("lead.write", storeId);
  const { data } = query;

  const { handOver, busy: changing, waits: savingHere } = useHandOver(storeId);
  const [running, setRunning] = useState<{ visitId: string; to: HandOver["to"] } | undefined>(undefined);
  const underWay = useRef(false);
  const [problem, setProblem] = useState<{ customer: string; refusal: VisitChangeRefusal } | undefined>(undefined);
  const onScreen = useRef(false);
  useEffect(() => {
    onScreen.current = true;
    return () => {
      onScreen.current = false;
    };
  }, []);
  const underWayHere = changing || running !== undefined;
  /** A save of any kind at the store, also one of the queue: it can change who is next up. */
  const waits = savingHere || running !== undefined;
  const takes = ends && queue?.find((m) => same(m.userId, me.userId))?.canTakeCustomers !== false;
  const handsOn = ends && can("lead.assign", storeId);

  const hand = async (visit: BoardVisit, to: HandOver["to"]) => {
    // A second press can come before the busy state is on screen.
    if (underWay.current || waits) return;
    underWay.current = true;
    setProblem(undefined);
    setRunning({ visitId: visit.id, to });
    const session = currentSessionGeneration();
    const outcome = await handOver({ visitId: visit.id, to, expectedSalespersonId: visit.salespersonId });
    // Nothing is said to whoever signs in next.
    if (session !== currentSessionGeneration()) return;
    if (outcome.kind === "handedOver") {
      // Nobody is named to whoever may not see the store any more.
      const sees = canNow("lead.read", storeId);
      const name = outcome.salespersonName ?? nameOfSalesperson(outcome.salespersonId, { me, queue, people: undefined });
      const text = sees ? change.handedOver(visit.customerName?.trim() ? visit.customerName : undefined, name) : change.handedOver(undefined, undefined);
      toast.show(onScreen.current ? text : change.elsewhere(store.name, text));
    } else if (onScreen.current) {
      setProblem({ customer: customerOf(visit), refusal: outcome });
    } else {
      const text = refusalElsewhere(outcome, undefined, store.name);
      if (text !== undefined) toast.show(text, { tone: "bad" });
    }
    underWay.current = false;
    setRunning(undefined);
  };
  const said = problem && refusalWords(problem.refusal, undefined, query.dataUpdatedAt);

  const handButton = (visit: BoardVisit, to: "next" | "me") => {
    const pressed = running?.to === to && running.visitId === visit.id;
    return (
      <Button
        variant="secondary"
        data-control={to}
        aria-label={change.of(change[to], customerOf(visit))}
        busy={pressed}
        aria-disabled={waits ? true : undefined}
        onClick={() => void hand(visit, to)}
      >
        {change[to]}
      </Button>
    );
  };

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
            aria-disabled={underWayHere ? true : undefined}
            onClick={() => {
              setProblem(undefined);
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
      {/* Always present and empty until there is something to say, so it is announced. */}
      <div role="status" className={styles.notice}>
        {problem !== undefined && said !== undefined && (
          <Banner tone="bad" title={said.title} live={false}>
            <p dir="auto">{change.about(problem.customer)}</p>
            {said.line !== undefined && <p>{said.line}</p>}
          </Banner>
        )}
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
