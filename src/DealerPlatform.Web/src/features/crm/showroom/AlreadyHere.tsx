import { useEffect, useId, useRef, useState } from "react";
import { currentSessionGeneration } from "../../../api/queryClient";
import type { OpenVisitRef } from "../../../api/problem";
import { Banner, Button, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { formatStoreTime } from "../crmTime";
import type { MeRooftop, UpQueueEntry } from "../crmTypes";
import styles from "./AlreadyHere.module.css";
import { useCallSalesperson, useHandOver, type HandOver, type VisitChangeRefusal } from "./handOver";
import { CALL_INTERVAL_MS, HAND_OVER_WAIT_MS } from "./showroomTiming";
import { showroomWords } from "./showroomWords";
import { refusalElsewhere, refusalWords } from "./visitChangeWords";
import { useVisitCall, type VisitCall } from "./visitCalls";
import { whoHasThem } from "./visitNames";
import { nextUp, sameName } from "./walkInRules";

const words = showroomWords.alreadyHere;
const change = showroomWords.visitChange;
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
 * the visit has no salesperson, or theirs is away, not in the queue or unable to take customers. Until then its button is in its place and
 * waits, and the words say what for, so that no button moves when it opens. One's own visit can only be looked at.
 *
 * How it went is said here; in a toast that names the store when the dialog has gone meanwhile.
 */
export function AlreadyHere(props: AlreadyHereProps) {
  const { store, visit, customerName, typed, now, zone, queue, listReadAt, nameOf, canTake, canAssign, onBusy, onShowVisit, onDone } = props;
  const { me, canNow, now: clock } = useCrmArea();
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
  /** About the handover, always one line: who it goes to, or what it waits for. The time is never earlier than it is: up to the next whole minute. */
  const nextLine = !can.next
    ? opensAt === undefined
      ? words.tellFirst(name)
      : words.opensAt(formatStoreTime(new Date(Math.ceil(opensAt / minute) * minute).toISOString(), zone))
    : queue === undefined
      ? change.nextUnknown
      : taker === undefined
        ? change.nobodyElse
        : showroomWords.queue.nextUp(taker.displayName);

  /** Whom an action was to tell; undefined for a handover. */
  const toldName = (action: Action, who: string) => (action === "tell" ? who : undefined);

  /** Runs one action for the visit on screen and says how it went. */
  const act = async (action: Action) => {
    if (visit === undefined || underWay.current || handing.waits || !can[action]) return;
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
    // Nobody is named to whoever may not see the store any more.
    const sees = canNow("lead.read", store.rooftopId);
    const who = sees ? name : words.theirSalesperson;
    const elsewhere = (text: string) => toast.show(change.elsewhere(store.name, text));

    if (outcome.kind === "called") {
      const answeredAt = clock().getTime();
      note(answeredAt, outcome.byAnother);
      if (!onScreen.current) elsewhere(outcome.byAnother ? words.toldByAnother(who) : words.told(who, formatStoreTime(new Date(answeredAt).toISOString(), zone)));
      return;
    }
    if (outcome.kind === "handedOver") {
      const text = sees ? change.handedOver(visit.customerName ?? customerName, outcome.salespersonName ?? nameOf(outcome.salespersonId)) : change.handedOver(undefined, undefined);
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
    const text = refusalElsewhere(outcome, toldName(action, who), store.name);
    if (text !== undefined) toast.show(text, { tone: "bad" });
  };

  /** Another save at the store is under way, from before this was on screen: a press would be ignored. */
  const waiting = running === undefined && handing.waits;
  const said = visit !== undefined && problem !== undefined && same(problem.visitId, visit.visitId) ? refusalWords(problem.refusal, toldName(problem.action, problem.name), listReadAt) : undefined;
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
    "aria-disabled": waiting || !can[action] || (running !== undefined && running !== action) ? true : undefined,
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
              {!own && <p id={nextId}>{nextLine}</p>}
              {waiting && <p>{showroomWords.stillSaving}</p>}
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
          {!own && (
            <Button
              variant={!can.next || (can.tell && told === undefined) ? "secondary" : "primary"}
              aria-describedby={nextId}
              {...doing("next")}
              onClick={() => void act("next")}
            >
              {change.next}
            </Button>
          )}
          {can.me && (
            <Button variant="secondary" {...doing("me")} onClick={() => void act("me")}>
              {change.me}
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
