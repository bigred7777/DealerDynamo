import { useId, useRef, useState } from "react";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { formatDay, storeToday } from "../crmTime";
import type { UpQueueEntry } from "../crmTypes";
import { crmWords } from "../crmWords";
import { focusTarget, type QueuePlace } from "./queueFocus";
import { useQueueChange, type QueueChange } from "./queueWrites";
import { RemoveFromQueueDialog } from "./RemoveFromQueueDialog";
import { useUpQueue } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import { UpQueuePanel, type QueueNotice } from "./UpQueuePanel";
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

/** The floor of one store: made again for another store, so no notice, dialog or change under way carries over. */
function Floor({ storeId }: { storeId: string }) {
  const { me } = useCrmArea();
  const queue = useUpQueue(storeId);
  const changes = useQueueChange(storeId);
  const [notice, setNotice] = useState<QueueNotice | undefined>(undefined);
  const [removing, setRemoving] = useState<{ member: UpQueueEntry; place: QueuePlace } | undefined>(undefined);
  const panelRef = useRef<HTMLElement>(null);
  const boardId = useId();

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
      {/* CRM showroom Task 5 fills this. */}
      <section aria-labelledby={boardId} className={styles.panel}>
        <h2 id={boardId} className={styles.heading}>
          {words.board}
        </h2>
      </section>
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
 * the showroom. It follows the store selector. The header names the store and its day; a store with no time zone has no day.
 */
export function ShowroomPage() {
  const { store, storeZone, storeHasZone, now } = useCrmArea();
  return (
    <div className={styles.page}>
      {/* No time is shown yet, so no line says whose time zone it would be in: Task 5 turns it on with the arrival times. */}
      <CrmPageHeader title={words.title} showZoneLine={false}>
        <p className={styles.subline}>{storeHasZone ? crmWords.myDay.storeAndDay(store.name, formatDay(storeToday(now(), storeZone))) : store.name}</p>
      </CrmPageHeader>
      <Floor key={store.rooftopId.toLowerCase()} storeId={store.rooftopId} />
    </div>
  );
}
