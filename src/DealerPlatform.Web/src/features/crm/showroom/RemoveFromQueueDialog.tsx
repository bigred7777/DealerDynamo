import { useState } from "react";
import { Banner, Button, Dialog, useToast } from "../../../ui";
import type { UpQueueEntry } from "../crmTypes";
import type { QueueChanges, QueueOutcome } from "./queueWrites";
import { showroomWords } from "./showroomWords";

const words = showroomWords.removeDialog;

export interface RemoveFromQueueDialogProps {
  /** The person as the row showed them when Remove was pressed. */
  member: Pick<UpQueueEntry, "userId" | "displayName">;
  changes: QueueChanges;
  onClose: () => void;
  returnFocusTo: () => HTMLElement | null | undefined;
}

/**
 * Asks before a manager removes someone from the up queue, by name. A refusal is said here; when the person is no longer in the queue, or
 * the manager may no longer do this, only Close is left. It never closes by itself except after the removal went through.
 */
export function RemoveFromQueueDialog({ member, changes, onClose, returnFocusTo }: RemoveFromQueueDialogProps) {
  const toast = useToast();
  const [refusal, setRefusal] = useState<Extract<QueueOutcome, { kind: "refused" }> | undefined>(undefined);
  const busy = changes.running !== undefined;
  const gone = refusal?.queue !== undefined && !refusal.queue.some((m) => m.userId.toLowerCase() === member.userId.toLowerCase());
  const final = refusal?.lostAccess === true || gone;

  const remove = async () => {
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
            <Button variant="danger" busy={busy} onClick={() => void remove()}>
              {words.remove}
            </Button>
          </>
        )
      }
    >
      {refusal !== undefined && (
        <Banner tone="bad" title={refusal.title}>
          {refusal.line !== undefined && <p>{refusal.line}</p>}
        </Banner>
      )}
      {!final && <p>{words.body}</p>}
    </Dialog>
  );
}
