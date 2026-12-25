import { useEffect, useId, useRef, useState } from "react";
import { currentSessionGeneration } from "../../../api/queryClient";
import type { OpenVisitRef } from "../../../api/problem";
import { Banner, Button, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { formatStoreTime } from "../crmTime";
import type { MeRooftop, UpQueueEntry } from "../crmTypes";
import { crmWords } from "../crmWords";
import styles from "./AlreadyHere.module.css";
import { useCallSalesperson, useHandOver, type HandOver, type VisitChangeRefusal } from "./handOver";
import { CALL_INTERVAL_MS, HAND_OVER_WAIT_MS } from "./showroomTiming";
import { showroomWords } from "./showroomWords";
import { useVisitCall, type VisitCall } from "./visitCalls";
import { whoHasThem } from "./visitNames";
import { nextUp, sameName } from "./walkInRules";

const words = showroomWords.alreadyHere;
const same = (a: string | null, b: string | null) => a !== null && b !== null && a.toLowerCase() === b.toLowerCase();
const minute = 60_000;

/** The visit the customer is here for, with the names the open visits give, when they list it. */
export interface HereNow extends OpenVisitRef {
  customerName?: string | undefined;
  salespersonName?: string | undefined;
}

type Action = "tell" | HandOver["to"];

export interface AlreadyHereProps {
  /** The visit's store. */
  store: MeRooftop;
  /** Undefined: nobody is here already. Then nothing shows, but the live region stays, so that what comes into it is announced. */
  visit: HereNow | undefined;
  /** As chosen, or as typed. */
  customerName: string;
  /** The customer was typed as a new person. */
  typed: boolean;
  now: Date;
  zone: string;
  /** The store's up queue; undefined while it could not be read. */
  queue: readonly UpQueueEntry[] | undefined;
  /** When the open visits on screen were read. */
  listReadAt: number;
  nameOf: (userId: string) => string | undefined;
  /** `lead.write` at the store: whoever has it can take customers, as the server judges it. */
  canTake: boolean;
  /** `lead.assign` at the store: a manager hands over without telling first. */
  canAssign: boolean;
  /** A call or a handover starts or ends: the dialog is busy meanwhile. */
  onBusy: (busy: boolean) => void;
  onShowVisit: (visitId: string) => void;
  /** The visit was handed over: the dialog closes. */
  onDone: (visitId: string) => void;
}

/**
 * The customer is in the showroom today, so no second visit is logged (CRM return visits design 5.1). It says who has them since when, and
 * offers to tell that salesperson, to hand the visit to the next person up, to take it oneself, and to look at it. Somebody who is not a
 * manager hands over only once the salesperson was told and `HAND_OVER_WAIT_MS` have passed, or at once when there is nobody to wait for:
 * the visit has no salesperson, or theirs is away, not in the queue or unable to take customers. One's own visit can only be looked at.
 *
 * How it went is said here; in a toast that names the store when the dialog has gone meanwhile.
 */
export function AlreadyHere(props: AlreadyHereProps) {
  const { store, visit, customerName, typed, now, zone, queue, listReadAt, nameOf, canTake, canAssign, onBusy, onShowVisit, onDone } = props;
  const { me, now: clock } = useCrmArea();
  const toast = useToast();
  const nextId = useId();
  const calling = useCallSalesperson(store.rooftopId);
  const handing = useHandOver(store.rooftopId);
  const { told, note } = useVisitCall(visit?.visitId ?? "", visit?.salespersonId ?? null);

  const [running, setRunning] = useState<Action | undefined>(undefined);
  const underWay = useRef(false);
  const [problem, setProblem] = useState<{ action: Action; visitId: string; name: string; refusal: VisitChangeRefusal } | undefined>(undefined);
  const onScreen = useRef(false);
  useEffect(() => {
    onScreen.current = true;
    return () => {
      onScreen.current = false;
    };
  }, []);

  // The handover opens at its moment, not at the page's next tick (every 30 seconds).
  const opensAt = told === undefined ? undefined : told.first + HAND_OVER_WAIT_MS;
  const [reached, setReached] = useState(0);
  const at = Math.max(now.getTime(), reached);
  useEffect(() => {
    if (opensAt === undefined || at >= opensAt) return undefined;
    const timer = setTimeout(
      () => {
        setReached(clock().getTime());
      },
      Math.max(opensAt - clock().getTime(), 0),
    );
    return () => {
      clearTimeout(timer);
    };
  }, [opensAt, at, clock]);

  const salespersonId = visit?.salespersonId ?? null;
  const name = visit?.salespersonName ?? (salespersonId === null ? undefined : nameOf(salespersonId)) ?? words.theirSalesperson;
  const own = same(salespersonId, me.userId);
  const inQueue = (userId: string | null) => queue?.find((m) => same(m.userId, userId));
  const theirs = inQueue(salespersonId);
  /** Somebody who may still come back: until the queue has been read, that is not known, so they are told first. */
  const mayCome = salespersonId !== null && (queue === undefined || (theirs !== undefined && theirs.status !== "Away" && theirs.canTakeCustomers));
  const waited = opensAt !== undefined && at >= opensAt;
  const can = {
    tell: visit !== undefined && salespersonId !== null && !own,
    next: visit !== undefined && !own && (canAssign || !mayCome || waited),
    me: visit !== undefined && !own && canTake && inQueue(me.userId)?.canTakeCustomers !== false,
  };
  const taker = queue && nextUp(queue.filter((m) => !same(m.userId, salespersonId)));
  const nextLine = taker === undefined ? words.nobodyElse : showroomWords.queue.nextUp(taker.displayName);

  /** What a refusal says: `line` as it stands now (a list that could not be read may have been since). */
  const refusalWords = (action: Action, who: string, refusal: VisitChangeRefusal): { title: string; line?: string | undefined } | undefined => {
    const notDone = action === "tell" ? words.notTold(who) : words.notHandedOver;
    const read = (since: number | undefined) => (since !== undefined && listReadAt <= since ? words.notRead : words.readAgain);
    switch (refusal.kind) {
      case "ignored":
        return undefined;
      case "changed":
        return { title: words.changed, line: read(refusal.readSince) };
      case "unclear":
        return { title: action === "tell" ? words.unclearTold(who) : words.unclearHandOver, line: read(refusal.readSince) };
      case "nobodyAvailable":
        return { title: notDone, line: words.nobodyElse };
      case "cannotTake":
        return { title: notDone, line: words.cannotTake };
      case "lostAccess":
        return { title: crmWords.problems.forbidden };
      case "notDone":
        return { title: notDone, line: refusal.line };
    }
  };

  /** Runs one action for the visit on screen and says how it went. */
  const act = async (action: Action) => {
    if (visit === undefined || underWay.current || calling.busy || handing.busy) return;
    const { visitId } = visit;
    const pressedAt = clock().getTime();
    // They were told a moment ago: what is on screen says so, and the server would send nothing.
    if (action === "tell" && told !== undefined && pressedAt - told.last < CALL_INTERVAL_MS) return;
    underWay.current = true;
    setProblem(undefined);
    setRunning(action);
    onBusy(true);
    const session = currentSessionGeneration();
    const outcome =
      action === "tell" && salespersonId !== null
        ? await calling.call(visitId, salespersonId)
        : await handing.handOver({ visitId, to: action === "me" ? "me" : "next", expectedSalespersonId: salespersonId });
    underWay.current = false;
    // Nothing is said to whoever signs in next.
    if (session !== currentSessionGeneration()) return;
    setRunning(undefined);
    onBusy(false);
    const elsewhere = (text: string, bad = false) => toast.show(words.elsewhere(store.name, text), bad ? { tone: "bad" } : undefined);

    if (outcome.kind === "called") {
      const answeredAt = clock().getTime();
      note(answeredAt, outcome.byAnother);
      if (!onScreen.current) elsewhere(outcome.byAnother ? words.toldByAnother(name) : words.told(name, formatStoreTime(new Date(answeredAt).toISOString(), zone)));
      return;
    }
    if (outcome.kind === "handedOver") {
      const text = words.handedOver(visit.customerName ?? customerName, nameOf(outcome.salespersonId) ?? showroomWords.visits.nameUnavailable);
      if (!onScreen.current) {
        elsewhere(text);
        return;
      }
      onDone(visitId);
      toast.show(text);
      return;
    }
    if (onScreen.current) {
      setProblem({ action, visitId, name, refusal: outcome });
      return;
    }
    const said = refusalWords(action, name, outcome);
    if (said !== undefined) elsewhere(outcome.kind === "nobodyAvailable" || outcome.kind === "cannotTake" || outcome.kind === "notDone" ? `${said.title} ${said.line ?? ""}`.trim() : said.title, true);
  };

  /** Another change at the store is under way, from before this was on screen: a press would be ignored. */
  const waiting = running === undefined && (calling.busy || handing.busy);
  const said = visit !== undefined && problem !== undefined && same(problem.visitId, visit.visitId) ? refusalWords(problem.action, problem.name, problem.refusal) : undefined;
  // A list whose names cannot be read, or a customer with none, tells nobody anything.
  const matched = typed && visit?.customerName !== undefined && visit.customerName.trim() !== "" && !sameName(visit.customerName, customerName) ? visit.customerName : undefined;
  const time = (ms: number) => formatStoreTime(new Date(ms).toISOString(), zone);
  const toldLine = ({ last, byAnother }: VisitCall) => {
    if (!byAnother) return words.told(name, time(last));
    return at - last < CALL_INTERVAL_MS ? words.toldByAnother(name) : words.toldBefore(name, time(last));
  };
  /** One of the buttons: the others wait while it works. */
  const doing = (action: Action) => ({
    busy: running === action,
    "aria-disabled": waiting || (running !== undefined && running !== action) ? true : undefined,
  });

  return (
    <>
      <div role="status" className={styles.said}>
        {said !== undefined && (
          <Banner tone="bad" title={said.title} live={false}>
            {said.line !== undefined && <p>{said.line}</p>}
          </Banner>
        )}
        {visit !== undefined && (
          <Banner tone="warn" title={whoHasThem(visit, me.userId, nameOf, now, zone)} live={false}>
            <div className={styles.lines}>
              {matched !== undefined && <p dir="auto">{words.matched(matched)}</p>}
              {can.tell && told !== undefined && <p>{toldLine(told)}</p>}
              {/* Never earlier than it is: up to the next whole minute. */}
              {can.tell && !can.next && opensAt !== undefined && <p>{words.opensAt(time(Math.ceil(opensAt / minute) * minute))}</p>}
              {can.next && queue !== undefined && <p id={nextId}>{nextLine}</p>}
              {waiting && <p>{words.underWay}</p>}
            </div>
          </Banner>
        )}
      </div>
      {/* Beside the live region, not in it: there the buttons would be read out again with every change of its words. */}
      {visit !== undefined && (
        <div className={styles.actions} data-stop>
          {can.tell && (
            <Button variant={told === undefined ? "primary" : "secondary"} {...doing("tell")} onClick={() => void act("tell")}>
              {words.tell(name)}
            </Button>
          )}
          {can.next && (
            <Button variant={can.tell && told === undefined ? "secondary" : "primary"} aria-describedby={queue === undefined ? undefined : nextId} {...doing("next")} onClick={() => void act("next")}>
              {words.next}
            </Button>
          )}
          {can.me && (
            <Button variant="secondary" {...doing("me")} onClick={() => void act("me")}>
              {words.me}
            </Button>
          )}
          <Button
            variant="secondary"
            aria-disabled={running === undefined ? undefined : true}
            onClick={() => {
              onShowVisit(visit.visitId);
            }}
          >
            {words.show}
          </Button>
        </div>
      )}
    </>
  );
}
