import { useState } from "react";
import { Banner, Button, Dialog, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import type { UpQueueEntry } from "../crmTypes";
import { crmWords } from "../crmWords";
import type { QueueChanges, QueueRefusal } from "./queueWrites";
import type { UpQueueQuery } from "./showroomQueries";
import { showroomWords } from "./showroomWords";

const words = showroomWords.removeDialog;

export interface RemoveFromQueueDialogProps {
  storeId: string;
  /** The person as the row showed them when Remove was pressed. */
  member: Pick<UpQueueEntry, "userId" | "displayName">;
  query: UpQueueQuery;
  changes: QueueChanges;
  onClose: () => void;
  returnFocusTo: () => HTMLElement | null | undefined;
}

/**
 * Asks before a manager removes someone from the up queue, by name. A refusal is said here; when the person is no longer in the queue, or
 * the manager may no longer do this, only Close is left. It never closes by itself except after the removal went through.
 */
export function RemoveFromQueueDialog({ storeId, member, query, changes, onClose, returnFocusTo }: RemoveFromQueueDialogProps) {
  const toast = useToast();
  const { can } = useCrmArea();
  const [refusal, setRefusal] = useState<QueueRefusal | undefined>(undefined);
  const { busy } = changes;
  /** Another save at the store, from before this dialog was opened. */
  const waits = !busy && changes.waits;
  // The queue could not be read again then, and has been since: the words and the queue are the newer ones.
  const later = refusal?.notRead !== undefined && query.dataUpdatedAt > refusal.notRead.since ? refusal.notRead.then : undefined;
  const queue = later === undefined ? refusal?.queue : query.data;
  const gone = queue !== undefined && !queue.some((m) => m.userId.toLowerCase() === member.userId.toLowerCase());
  const lost = refusal?.lostAccess === true || (!busy && !can("lead.assign", storeId));
  const final = lost || gone;
  const said = lost ? { title: crmWords.problems.forbidden, line: undefined } : (later ?? refusal);

  const remove = async () => {
    if (waits) return;
    setRefusal(undefined);
    const outcome = await changes.run({ kind: "remove", userId: member.userId });
    if (outcome.kind === "refused") setRefusal(outcome);
    if (outcome.kind === "saved") {
      onClose();
      toast.show(showroomWords.done.removed(member.displayName));
    }
  };

  return (
    <Dialog
      title={words.title(member.displayName)}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        final ? null : (
          <>
            <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
              {words.cancel}
            </Button>
            <Button variant="danger" busy={busy} aria-disabled={waits ? true : undefined} onClick={() => void remove()}>
              {words.remove}
            </Button>
          </>
        )
      }
    >
      {said !== undefined && (
        <Banner tone="bad" title={said.title}>
          {said.line !== undefined && <p>{said.line}</p>}
        </Banner>
      )}
      <div role="status">{waits && !final && <p>{showroomWords.stillSaving}</p>}</div>
      {!final && <p>{words.body}</p>}
    </Dialog>
  );
}
