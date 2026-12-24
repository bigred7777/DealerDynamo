import { useId, useRef, useState } from "react";
import { DateInput, Field } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { formatDay, formatDayLong } from "../crmTime";
import type { BoardVisit } from "../crmTypes";
import { dayTyped } from "./showroomDay";
import { isNoTimeZone, useShowroomBoard, type OnReadFailure } from "./showroomQueries";
import { stayedFrom, timeInStore } from "./showroomTime";
import { showroomWords } from "./showroomWords";
import { useKeepFocus } from "./visitFocus";
import { VisitListState, VisitWho } from "./VisitParts";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.left;
type EndedVisit = BoardVisit & { departedAt: string };
const hasEnded = (visit: BoardVisit): visit is EndedVisit => visit.departedAt !== null;

export interface LeftOnDayProps {
  storeId: string;
  /** The day shown and the store's today ("yyyy-MM-dd"). */
  day: string;
  today: string;
  onDay: (day: string) => void;
  onReadFailure: OnReadFailure;
}

/**
 * "Left on {day}" (design 5.2): the visits that began on one store day and have ended, newest first. The day is the store's, up to its
 * today: one after it is refused here and nothing is asked. A store with no time zone has no days, so it is told so and nothing is read.
 */
export function LeftOnDay({ storeId, day, today, onDay, onReadFailure }: LeftOnDayProps) {
  const { storeZone, storeHasZone } = useCrmArea();
  const partRef = useRef<HTMLElement>(null);
  const keepFocus = useKeepFocus(partRef);
  const headingId = useId();
  const query = useShowroomBoard(storeId, storeHasZone ? day : undefined, day === today, onReadFailure);

  // The field holds what is typed; the list changes only for a whole day that has come.
  const [typed, setTyped] = useState(day);
  const [typedFor, setTypedFor] = useState(day);
  if (typedFor !== day) {
    setTypedFor(day);
    setTyped(day);
  }

  const noZone = !storeHasZone || isNoTimeZone(query.error);
  const ended = query.data?.filter(hasEnded);
  const shownDay = formatDay(day);

  const row = (visit: EndedVisit) => (
    <li key={visit.id} className={styles.visit} data-row={visit.id}>
      <div className={styles.visitFacts}>
        <VisitWho visit={visit} />
        <p className={styles.facts}>
          <span>{stayedFrom(visit.arrivedAt, visit.departedAt, storeZone)}</span>
          <span>{timeInStore(visit.arrivedAt, visit.departedAt)}</span>
        </p>
        {visit.outcome !== null && (
          <p className={styles.outcome} dir="auto">
            {visit.outcome}
          </p>
        )}
      </div>
    </li>
  );

  return (
    <section aria-labelledby={headingId} className={styles.panel} ref={partRef} {...keepFocus}>
      <div className={styles.headingRow}>
        <h2 id={headingId} tabIndex={-1} className={styles.heading}>
          {noZone ? words.noZoneHeading : words.heading(shownDay)}
        </h2>
        {!noZone && ended !== undefined && <span className={styles.count}>{showroomWords.visits.count(ended.length)}</span>}
      </div>
      {noZone ? (
        <p className={styles.line}>{words.noZone}</p>
      ) : (
        <>
          <p className={styles.line}>{words.means}</p>
          <div className={styles.dayField}>
            <Field label={words.day} error={dayTyped(typed, today) === "future" ? words.future : undefined}>
              <DateInput
                value={typed}
                max={today}
                echo={formatDayLong(typed)}
                onChange={(event) => {
                  const { value } = event.target;
                  setTyped(value);
                  if (dayTyped(value, today) === "ok") onDay(value);
                }}
                onBlur={() => {
                  if (dayTyped(typed, today) === "unfinished") setTyped(day);
                }}
              />
            </Field>
          </div>
          <VisitListState query={{ ...query, data: ended }} words={words}>
            {(visits) =>
              visits.length === 0 ? (
                <p className={styles.line}>{words.empty}</p>
              ) : (
                <ul aria-label={words.list(shownDay)} className={styles.members}>
                  {visits.map(row)}
                </ul>
              )
            }
          </VisitListState>
        </>
      )}
    </section>
  );
}
