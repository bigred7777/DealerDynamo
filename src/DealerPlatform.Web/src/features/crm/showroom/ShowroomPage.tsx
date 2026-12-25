import { useEffect, useRef, useState, type RefObject } from "react";
import { Button } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { formatDay, storeDayAndTime, storeToday } from "../crmTime";
import type { BoardVisit, MeRooftop, UpQueueEntry } from "../crmTypes";
import { crmWords } from "../crmWords";
import { EndVisitDialog } from "./EndVisitDialog";
import type { HandOver } from "./handOver";
import { HandOverDialog } from "./HandOverDialog";
import { LeftOnDay } from "./LeftOnDay";
import { LogWalkInDialog } from "./LogWalkInDialog";
import { OpenVisits } from "./OpenVisits";
import { focusTarget, type QueuePlace } from "./queueFocus";
import { useQueueChange, type QueueChange } from "./queueWrites";
import { RemoveFromQueueDialog } from "./RemoveFromQueueDialog";
import { arrivalDay, dayShown, dayToKeep } from "./showroomDay";
import { useAccessCheck, useOpenVisits, useUpQueue } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import { UpQueuePanel, type QueueNotice } from "./UpQueuePanel";
import { useTickingNow } from "./useTickingNow";
import { visitTarget } from "./visitFocus";
import { useEndVisit } from "./visitWrites";
import styles from "./ShowroomPage.module.css";

const words = showroomWords;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/** What a change that went through says, from the queue it answered. */
function doneWords(change: QueueChange, queue: UpQueueEntry[], myId: string): string | undefined {
  const find = (userId: string) => queue.find((m) => same(m.userId, userId));
  switch (change.kind) {
    case "join":
      return words.done.joined(find(myId)?.position ?? queue.length);
    case "leave":
      return words.done.left;
    case "away":
      return words.done.away;
    case "back":
      return words.done.back;
    case "move": {
      const moved = find(change.userId);
      return moved === undefined ? undefined : words.done.moved(moved.displayName, moved.position);
    }
    case "remove":
      return undefined; // Said in a toast once the dialog has closed.
  }
}

interface FloorProps {
  store: MeRooftop;
  now: Date;
  /** The Log a walk-in dialog is open (its button is in the page's header). */
  logging: boolean;
  onLoggingDone: () => void;
  logButton: RefObject<HTMLButtonElement | null>;
}

/** The floor of one store: made again for another store, so no notice, dialog or change under way carries over. */
function Floor({ store, now, logging, onLoggingDone, logButton }: FloorProps) {
  const storeId = store.rooftopId;
  const { me, storeZone, storeHasZone, showroomDay } = useCrmArea();
  const onRead = useAccessCheck();
  const queue = useUpQueue(storeId, onRead);
  const open = useOpenVisits(storeId, onRead);
  const changes = useQueueChange(storeId);
  const [notice, setNotice] = useState<QueueNotice | undefined>(undefined);
  const [removing, setRemoving] = useState<{ member: UpQueueEntry; place: QueuePlace } | undefined>(undefined);
  const panelRef = useRef<HTMLElement>(null);

  // The day of "Left on": the store's today until another is chosen; kept in the area's memory with the store.
  const today = storeToday(now, storeZone);
  const [chosenDay, setChosenDay] = useState(() => arrivalDay(showroomDay.read(), storeId));
  const day = dayShown(chosenDay, today);
  useEffect(() => {
    showroomDay.keep({ storeId, filters: { day: chosenDay } });
  }, [chosenDay, showroomDay, storeId]);

  const ending = useEndVisit(storeId);
  const [endingVisit, setEndingVisit] = useState<BoardVisit | undefined>(undefined);
  const [handing, setHanding] = useState<{ visit: BoardVisit; to: HandOver["to"] } | undefined>(undefined);
  const openRef = useRef<HTMLElement>(null);
  /** An ended visit is listed under the day it began, which need not be the day on screen. */
  const savedWords = (visit: BoardVisit) => {
    const began = storeHasZone ? storeDayAndTime(visit.arrivedAt, storeZone)?.day : undefined;
    return began === undefined || began === day ? words.endDialog.saved : words.endDialog.savedOnDay(formatDay(began));
  };

  const change = async (next: QueueChange) => {
    // Emptied first, so the same words are heard again.
    setNotice(undefined);
    const outcome = await changes.run(next);
    if (outcome.kind === "refused") setNotice(outcome);
    if (outcome.kind === "saved") {
      const text = doneWords(next, outcome.queue, me.userId);
      if (text !== undefined) setNotice({ kind: "done", text, queue: outcome.queue });
    }
  };

  return (
    <div className={styles.floor}>
      <UpQueuePanel
        storeId={storeId}
        query={queue}
        changes={changes}
        notice={notice}
        onChange={(next) => void change(next)}
        onRemove={(member) => {
          setNotice(undefined);
          setRemoving({ member, place: { control: "remove", row: { userId: member.userId, index: member.position - 1 } } });
        }}
        panelRef={panelRef}
      />
      <div className={styles.visits}>
        <OpenVisits
          store={store}
          query={open}
          queue={queue.data}
          now={now}
          partRef={openRef}
          onEnd={setEndingVisit}
          onHand={(visit, to) => {
            setHanding({ visit, to });
          }}
        />
        <LeftOnDay
          storeId={storeId}
          day={day}
          today={today}
          onRead={onRead}
          onDay={(next) => {
            setChosenDay(dayToKeep(next, today));
          }}
        />
      </div>
      {logging && (
        <LogWalkInDialog
          store={store}
          onClose={onLoggingDone}
          returnFocusTo={(how) => {
            if (openRef.current === null) return null;
            if (how.kind === "shown" || how.kind === "handedOver") return visitTarget(openRef.current, { row: how.visitId, control: "end" });
            // The button goes with the right to log one.
            return (how.kind === "cancelled" ? logButton.current : null) ?? visitTarget(openRef.current, { row: undefined, control: undefined });
          }}
        />
      )}
      {endingVisit !== undefined && (
        <EndVisitDialog
          store={store}
          visit={endingVisit}
          open={open}
          ending={ending}
          savedWords={savedWords(endingVisit)}
          onClose={() => {
            setEndingVisit(undefined);
          }}
          returnFocusTo={(saved) =>
            openRef.current === null
              ? null
              : visitTarget(openRef.current, saved ? { row: undefined, control: undefined } : { row: endingVisit.id, control: "end" })
          }
        />
      )}
      {handing !== undefined && (
        <HandOverDialog
          // Another visit or action is another dialog: nothing of this one, nor its save, carries over.
          key={`${handing.visit.id}:${handing.to}`}
          store={store}
          visit={handing.visit}
          to={handing.to}
          open={open}
          queue={queue}
          onClose={() => {
            setHanding(undefined);
          }}
          // The heading, however it went: never a button that hands over or takes.
          returnFocusTo={() => (openRef.current === null ? null : visitTarget(openRef.current, { row: undefined, control: undefined }))}
        />
      )}
      {removing !== undefined && (
        <RemoveFromQueueDialog
          storeId={storeId}
          member={removing.member}
          query={queue}
          changes={changes}
          onClose={() => {
            setRemoving(undefined);
          }}
          returnFocusTo={() => (panelRef.current === null ? null : focusTarget(panelRef.current, removing.place))}
        />
      )}
    </div>
  );
}

/**
 * The Showroom page (CRM showroom design 5.1 and 5.2, `/crm/showroom`, `lead.read` at the selected store): the up queue beside who is in
 * the showroom and who left on a day. It follows the store selector. The header names the store and its day; a store with no time zone has
 * no day. The whole page goes by one reading of the clock, which moves on while it is open.
 */
export function ShowroomPage() {
  const { store, storeZone, storeHasZone, now: clock, can } = useCrmArea();
  const now = useTickingNow(clock);
  const key = store.rooftopId.toLowerCase();
  // The store the Log a walk-in dialog is open for: another store closes it, and coming back does not open it again.
  const [loggingAt, setLoggingAt] = useState<string | undefined>(undefined);
  if (loggingAt !== undefined && loggingAt !== key) setLoggingAt(undefined);
  const logButton = useRef<HTMLButtonElement>(null);
  return (
    <div className={styles.page}>
      <CrmPageHeader
        title={words.title}
        actions={
          can("lead.write") ? (
            <Button
              variant="primary"
              ref={logButton}
              onClick={() => {
                setLoggingAt(key);
              }}
            >
              {words.walkIn.title}
            </Button>
          ) : undefined
        }
      >
        <p className={styles.subline}>{storeHasZone ? crmWords.myDay.storeAndDay(store.name, formatDay(storeToday(now, storeZone))) : store.name}</p>
      </CrmPageHeader>
      <Floor
        key={key}
        store={store}
        now={now}
        logging={loggingAt === key}
        onLoggingDone={() => {
          setLoggingAt(undefined);
        }}
        logButton={logButton}
      />
    </div>
  );
}
