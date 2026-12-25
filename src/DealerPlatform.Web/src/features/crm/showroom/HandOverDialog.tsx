import { useEffect, useId, useRef, useState } from "react";
import { currentSessionGeneration } from "../../../api/queryClient";
import { Banner, Button, Dialog, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import type { BoardVisit, MeRooftop } from "../crmTypes";
import { crmWords } from "../crmWords";
import { useHandOver, type HandOver, type VisitChangeRefusal } from "./handOver";
import type { OpenVisitsQuery, UpQueueQuery } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import { refusalElsewhere, refusalWords, type RefusalWords } from "./visitChangeWords";
import { customerOf, nameOfSalesperson, salespersonOf } from "./visitNames";
import { hasLeft, nextUp } from "./walkInRules";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.handOverDialog;
const change = showroomWords.visitChange;
const same = (a: string | null, b: string | null) => a?.toLowerCase() === b?.toLowerCase();

export interface HandOverDialogProps {
  store: MeRooftop;
  /** The visit as its row showed it when the button was pressed. */
  visit: BoardVisit;
  to: HandOver["to"];
  /** The open visits on screen: they say when the visit changes meanwhile. */
  open: OpenVisitsQuery;
  /** The store's up queue: who is next up now. */
  queue: UpQueueQuery;
  onClose: () => void;
  returnFocusTo: () => HTMLElement | null | undefined;
}

/**
 * Asks before a visit in the list is handed to the next person up, or taken (CRM return visits design 5.3 and 9): it cannot be undone, as
 * the turn is used, people are told and the customer's history says so. It names the customer, who has them and, for the next person up,
 * who that is as the queue shows it now; the server decides. What is sent names the salesperson the dialog shows. The page holds it, so it
 * stays about the same visit however the rows move. When the visit ends or gets somebody else meanwhile, it says so and only Close is left.
 *
 * How it went is said here, or in a toast once it went through; in a toast that names the store when the dialog has gone meanwhile.
 */
export function HandOverDialog({ store, visit, to, open, queue, onClose, returnFocusTo }: HandOverDialogProps) {
  const { me, can, canNow } = useCrmArea();
  const storeId = store.rooftopId;
  const toast = useToast();
  const nextId = useId();
  const { handOver, waits: savingHere } = useHandOver(storeId);
  const [saving, setSaving] = useState(false);
  const underWay = useRef(false);
  const [refusal, setRefusal] = useState<VisitChangeRefusal | undefined>(undefined);
  const onScreen = useRef(false);
  useEffect(() => {
    onScreen.current = true;
    return () => {
      onScreen.current = false;
    };
  }, []);

  // During the save the list may show what this very save did.
  const listed = saving ? undefined : open.data?.visits.find((v) => same(v.id, visit.id));
  /** Whoever has the visit here is whom the save names: with anybody else in the list, nothing can be sent any more. */
  const shown = listed ?? visit;
  const lost = !saving && (refusal?.kind === "lostAccess" || !can("lead.write", storeId) || (to === "next" && !can("lead.assign", storeId)));
  const ended = !saving && hasLeft(open.data, visit);
  const changed = listed !== undefined && !same(listed.salespersonId, visit.salespersonId);
  const refusedForGood = refusal !== undefined && refusal.kind !== "nobodyAvailable" && refusal.kind !== "notDone";
  const final = lost || ended || changed || refusedForGood;
  /** Another save at the store, from before this dialog was opened. */
  const waiting = !saving && savingHere;

  const taker = queue.data && nextUp(queue.data.filter((m) => !same(m.userId, visit.salespersonId)));
  const nextLine = queue.data === undefined || queue.isError ? change.nextUnknown : taker === undefined ? change.nobodyElse : showroomWords.queue.nextUp(taker.displayName);

  let said: RefusalWords | undefined;
  if (lost) said = { title: crmWords.problems.forbidden };
  else if (refusedForGood) said = refusalWords(refusal, undefined, open.dataUpdatedAt);
  else if (ended) said = { title: showroomWords.endDialog.hasEnded };
  else if (changed) said = { title: change.changed, line: change.readAgain };
  else if (refusal !== undefined) said = refusalWords(refusal, undefined, open.dataUpdatedAt);

  const confirm = async () => {
    // A second press can come before the busy state is on screen.
    if (underWay.current || waiting || final) return;
    underWay.current = true;
    setRefusal(undefined);
    setSaving(true);
    const session = currentSessionGeneration();
    const outcome = await handOver({ visitId: visit.id, to, expectedSalespersonId: visit.salespersonId });
    underWay.current = false;
    // Nothing is said to whoever signs in next.
    if (session !== currentSessionGeneration()) return;
    if (outcome.kind === "handedOver") {
      // Nobody is named to whoever may not see the store any more.
      const sees = canNow("lead.read", storeId);
      const name = outcome.salespersonName ?? nameOfSalesperson(outcome.salespersonId, { me, queue: queue.data, people: undefined });
      const text = sees ? change.handedOver(visit.customerName?.trim() ? visit.customerName : undefined, name) : change.handedOver(undefined, undefined);
      if (onScreen.current) {
        onClose();
        toast.show(text);
      } else toast.show(change.elsewhere(store.name, text));
      return;
    }
    if (onScreen.current) {
      setSaving(false);
      if (outcome.kind !== "ignored") setRefusal(outcome);
      return;
    }
    const text = refusalElsewhere(outcome, undefined, store.name);
    if (text !== undefined) toast.show(text, { tone: "bad" });
  };

  return (
    <Dialog
      title={change[to]}
      description={showroomWords.endDialog.who(customerOf(shown), salespersonOf(shown))}
      onClose={onClose}
      busy={saving}
      returnFocusTo={returnFocusTo}
      footer={
        final ? null : (
          <>
            <Button variant="secondary" onClick={onClose} aria-disabled={saving ? true : undefined}>
              {words.cancel}
            </Button>
            <Button
              variant="primary"
              busy={saving}
              aria-disabled={waiting ? true : undefined}
              aria-describedby={to === "next" ? nextId : undefined}
              onClick={(event) => {
                // The second click of a double click on the row's button can land here, before anybody has read this. The keyboard's is 0.
                if (event.detail > 1) return;
                void confirm();
              }}
            >
              {words.confirm[to]}
            </Button>
          </>
        )
      }
    >
      {/* Always present, so what happened to the visit is announced also when nobody pressed anything. */}
      <div role="status" className={styles.notice}>
        {said !== undefined && (
          <Banner tone="bad" title={said.title} live={false}>
            {said.line !== undefined && <p>{said.line}</p>}
          </Banner>
        )}
        {waiting && !final && <p className={styles.line}>{showroomWords.stillSaving}</p>}
      </div>
      {to === "next" && !final && (
        <p id={nextId} className={styles.line}>
          {nextLine}
        </p>
      )}
    </Dialog>
  );
}
