import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import type { OpenVisitRef } from "../../../api/problem";
import { currentSessionGeneration } from "../../../api/queryClient";
import { Banner, Button, Dialog, Field, PersonPicker, Spinner, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { pickerPeople, useAssignablePeople } from "../crmPeople";
import { formatStoreDate, formatStoreTime, isKnownZone, storeToday } from "../crmTime";
import type { MeRooftop } from "../crmTypes";
import { crmWords } from "../crmWords";
import { AlreadyHere, type HereNow } from "./AlreadyHere";
import { useOpenVisits, useTodaysAppointments, useUpQueue } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import { useTickingNow } from "./useTickingNow";
import { customerOf, nameOfSalesperson, salespersonOf, whoHasThem } from "./visitNames";
import { useStartVisit, type StartVisitOutcome } from "./visitWrites";
import { NewPersonFields, WalkInCustomer, type ChosenCustomer } from "./WalkInCustomer";
import { emptyPerson, personErrors, upTypes, walkInProblems, walkInRequest, type UpType, type WalkInField } from "./walkInForm";
import { nextUp, sameName, todaysAppointment, visitThatStops } from "./walkInRules";
import { WalkInRadio } from "./WalkInRadio";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.walkIn;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
/** The fields in their order on screen: the first one with something wrong gets focus. */
const fieldOrder: readonly WalkInField[] = ["customer", "firstName", "lastName", "phone", "email", "person"];

/**
 * Why the dialog closes: nothing was done, the walk-in was logged, the person asked to see a visit that is there already, or that visit was
 * handed to somebody.
 */
export type WalkInClosing = { kind: "cancelled" | "saved" } | { kind: "shown" | "handedOver"; visitId: string };

export interface LogWalkInDialogProps {
  /** Where the visit is logged: this store's queue, people, appointments and clock, whatever store is selected. */
  store: MeRooftop;
  /** The customer it is for, when that is known: it cannot be changed in the dialog. */
  customer?: ChosenCustomer | undefined;
  /** Called once it is logged, just before the dialog closes. */
  onLogged?: (() => void) | undefined;
  /** The dialog closes, and why: a page without the list of visits goes to it when one was to be shown. */
  onClose: (how: WalkInClosing) => void;
  returnFocusTo: (how: WalkInClosing) => HTMLElement | null | undefined;
}

/**
 * Logs a walk-in (design 5.3): who came, why, and who takes them. Someone who has an appointment today is preselected as such, with its
 * salesperson, wherever the person has not chosen themselves.
 *
 * A customer who has been in the showroom since earlier today is not logged again: the dialog stops and offers what can be done about the
 * visit there is (`AlreadyHere`). The server is the judge; when the open visits already say so of a chosen customer, nothing need be sent.
 *
 * Every save carries a retry key (CRM return visits design 5.4): the same one only while everything sent is as it was the last time, so
 * that pressing again after an unclear outcome finds the first try's visit instead of logging a second one, and nothing that was changed
 * since is lost. Until it is pressed again or something is changed, a visit in the list may be this very try's, so nothing is said of it.
 *
 * How a save went is always said: in a toast that names the store when the dialog has gone meanwhile.
 */
export function LogWalkInDialog({ store, customer, onLogged, onClose, returnFocusTo }: LogWalkInDialogProps) {
  const { me, can, canAnywhere, now: clock, viewerZone } = useCrmArea();
  const storeId = store.rooftopId;
  const hasZone = isKnownZone(store.timeZone);
  const zone = hasZone ? store.timeZone : viewerZone;
  const now = useTickingNow(clock);
  const toast = useToast();
  const formId = useId();
  const [reasonName, takerName, nobodyId] = [useId(), useId(), useId()];
  const body = useRef<HTMLDivElement>(null);
  const closing = useRef<WalkInClosing>({ kind: "cancelled" });

  const queue = useUpQueue(storeId);
  const open = useOpenVisits(storeId);
  const people = useAssignablePeople(storeId);
  const starting = useStartVisit(storeId);

  /** What was last sent, with its retry key; `next`: for whoever was next up; `unclear`: nobody can say whether that try logged a visit. */
  const [sent, setSent] = useState<{ what: string; key: string; next: boolean; unclear: boolean } | undefined>(undefined);

  // 1. The customer.
  const canFind = canAnywhere("customer.read");
  const [mode, setMode] = useState<"find" | "new">(canFind || customer !== undefined ? "find" : "new");
  const [chosen, setChosen] = useState<ChosenCustomer | undefined>(customer);
  const [person, setPerson] = useState(emptyPerson);
  const found = mode === "find" ? chosen : undefined;
  const typedName = `${person.firstName} ${person.lastName}`;

  // 2. Why they are here. The person's own choice (undefined: none yet) always wins over what the appointment suggests.
  const appointments = useTodaysAppointments(storeId, found?.id, hasZone ? zone : undefined, storeToday(now, zone));
  const appointment = found === undefined ? undefined : todaysAppointment(appointments.data ?? [], now);
  const [reason, setReason] = useState<UpType | undefined>(undefined);
  const upType = reason ?? (appointment === undefined ? "Fresh" : "Appointment");

  // 3. Who takes them.
  const next = queue.data && nextUp(queue.data);
  const nobody = queue.data !== undefined && next === undefined;
  const listed = pickerPeople(people.data ?? []);
  const inList = (id: string | null | undefined) => (id == null ? undefined : listed.find((p) => same(p.id, id))?.id);
  // Booking needs another right than taking customers: someone who may not take them here is named in the hint, not preselected.
  const booked = inList(appointment?.userId);
  const [taker, setTaker] = useState<"next" | "someone" | undefined>(undefined);
  const [picked, setPicked] = useState<string | undefined>(undefined);
  /** After an unclear try for whoever was next up, that person may be taken because of it: the choice stays as it was sent. */
  const nextWasSent = sent?.unclear === true && sent.next && taker === "next";
  const nobodyToTake = nobody && !nextWasSent;
  const someone = nobodyToTake || (taker ?? (booked === undefined ? "next" : "someone")) === "someone";
  const salespersonId = picked === undefined ? booked : inList(picked);

  const held = (read: { isPending: boolean; fetchStatus: string }) => read.isPending && read.fetchStatus === "fetching";
  // A fast save must not log an expected customer as someone new; a check that failed or waits for the connection does not hold it up.
  const checking = found !== undefined && (held(appointments) || (appointment?.userId != null && held(people)));
  const notChecked = found !== undefined && hasZone && !checking && appointments.data === undefined;

  // How it went.
  const [saving, setSaving] = useState(false);
  const underWay = useRef(false);
  const onScreen = useRef(false);
  useEffect(() => {
    onScreen.current = true;
    return () => {
      onScreen.current = false;
    };
  }, []);
  const [refusal, setRefusal] = useState<StartVisitOutcome | undefined>(undefined);
  /** The visit the server refused a walk-in for, who it was for, and when the list on screen was read before that. */
  const [refusedFor, setRefusedFor] = useState<{ who: string; visit: OpenVisitRef; listReadAt: number } | undefined>(undefined);
  /** The visit, or the salesperson, is being changed (`AlreadyHere`). */
  const [changing, setChanging] = useState(false);
  const [pressed, setPressed] = useState(false);
  const [refused, setRefused] = useState<Partial<Record<WalkInField, string>>>({});
  const busy = saving || starting.busy;
  const holding = saving || changing;
  const lost = !saving && (refusal?.kind === "lostAccess" || !can("lead.write", storeId));

  const request = walkInRequest({ storeId, customer: found === undefined ? { person } : { id: found.id }, upType, salespersonId: someone ? salespersonId : undefined });
  const what = JSON.stringify(request);
  const who = JSON.stringify([request.customerId, request.newCustomer]);
  const retrying = sent?.unclear === true && sent.what === what;

  // Who is here already: what the server said of this person, kept up with the list, or what the list says of a chosen customer.
  const stopped = refusedFor?.who === who ? refusedFor : undefined;
  const refusedVisit = stopped?.visit;
  const hereRow =
    refusedVisit === undefined ? found && visitThatStops(open.data, found.id, store.timeZone, now) : open.data?.visits.find((v) => same(v.id, refusedVisit.visitId));
  const [stoppedBy, setStoppedBy] = useState<{ who: string; visitId: string } | undefined>(undefined);
  /** A whole list, read since, no longer holds the visit that stopped this person: it has ended. */
  const hasEnded =
    stoppedBy?.who === who && open.data?.more === false && open.dataUpdatedAt > (stopped?.listReadAt ?? 0) && !open.data.visits.some((v) => same(v.id, stoppedBy.visitId));
  const hereNow: HereNow | undefined =
    hereRow !== undefined
      ? {
          visitId: hereRow.id,
          arrivedAt: hereRow.arrivedAt,
          salespersonId: hereRow.salespersonId,
          customerName: hereRow.customerName ?? undefined,
          salespersonName: hereRow.salespersonName ?? undefined,
        }
      : refusedVisit !== undefined && !hasEnded
        ? refusedVisit
        : undefined;
  // One's own save shows in the list before its answer comes: that is not somebody who was here already.
  const stop = saving || lost || retrying ? undefined : hereNow;
  if (stop !== undefined && (stoppedBy?.who !== who || !same(stoppedBy.visitId, stop.visitId))) setStoppedBy({ who, visitId: stop.visitId });
  const namesake = saving || lost || retrying || stop !== undefined || mode !== "new" ? undefined : open.data?.visits.find((v) => sameName(typedName, v.customerName ?? ""));

  // When each open visit the page has seen began: a save that ends one answers its id only.
  const began = useRef(new Map<string, string>());
  useEffect(() => {
    for (const visit of open.data?.visits ?? []) began.current.set(visit.id.toLowerCase(), visit.arrivedAt);
  }, [open.data]);

  // Focus follows what happened, once it is on screen.
  const [focusOn, setFocusOn] = useState<{ target: string } | undefined>(undefined);
  useEffect(() => {
    if (focusOn !== undefined) body.current?.querySelector<HTMLElement>(focusOn.target)?.focus();
  }, [focusOn]);
  const focusField = (field: WalkInField | undefined) => {
    if (field !== undefined) setFocusOn({ target: field === "customer" ? "input[type=search]" : `[data-field=${field}]` });
  };

  /** What is wrong with the form as it is now. */
  const wrong: Partial<Record<WalkInField, string>> = {
    ...(mode === "new" ? personErrors(person) : found === undefined ? { customer: words.customerMissing } : {}),
    ...(someone && salespersonId === undefined ? { person: words.personMissing } : {}),
  };
  const errors: Partial<Record<WalkInField, string>> = { ...(pressed ? wrong : {}), ...refused };
  const forget = (...fields: WalkInField[]) => {
    setRefused((current) => Object.fromEntries(Object.entries(current).filter(([field]) => !fields.includes(field as WalkInField))));
  };

  const close = (how: WalkInClosing) => {
    closing.current = how;
    onClose(how);
  };
  const choose = (next: ChosenCustomer | undefined) => {
    setChosen(next);
    setPressed(false);
    setRefusal((current) => (current?.kind === "unclear" ? current : undefined));
    forget("customer");
    setFocusOn({ target: next === undefined ? "input[type=search]" : "[data-field=chosen]" });
  };

  const savedWords = ({ answer, visit }: Extract<StartVisitOutcome, { kind: "saved" }>): string => {
    const salesperson = visit && salespersonOf(visit);
    const parts: string[] = [salesperson === undefined ? words.logged : words.loggedFor(salesperson)];
    if (mode === "new" && !answer.customerCreated) parts.push(visit === undefined ? words.existing : words.existingNamed(customerOf(visit)));
    if (answer.endedEarlierVisitId !== null) {
      const arrivedAt = began.current.get(answer.endedEarlierVisitId.toLowerCase());
      parts.push(words.endedEarlier(arrivedAt === undefined ? undefined : formatStoreDate(arrivedAt, zone)));
    }
    return parts.join(" ");
  };

  const nameOf = (userId: string) => nameOfSalesperson(userId, { me, queue: queue.data, people: people.data });

  /** Says how a save went whose dialog has gone (another store or page was opened during it): nobody may take it for saved, or for lost. */
  const sayElsewhere = (outcome: StartVisitOutcome) => {
    if (outcome.kind === "ignored") return;
    if (outcome.kind === "saved") {
      toast.show(words.elsewhere(store.name, savedWords(outcome)));
      return;
    }
    if (outcome.kind === "unclear") {
      toast.show(words.elsewhere(store.name, words.unclear), { tone: "bad" });
      return;
    }
    let why: string;
    if (outcome.kind === "nobodyAvailable") why = showroomWords.queue.nobodyAvailable;
    else if (outcome.kind === "lostAccess") why = crmWords.problems.forbidden;
    else if (outcome.kind === "keyRefused") why = words.tryOnceMore;
    else if (outcome.kind === "alreadyHere") why = whoHasThem(outcome.openVisit, me.userId, nameOf, now, zone);
    else if (outcome.kind === "badFields") {
      const { fields } = walkInProblems(outcome.errors, person);
      why = (fields.customer !== undefined && customer !== undefined ? words.givenGone : Object.values(fields)[0]) ?? crmWords.problems.unknown;
    } else why = outcome.line;
    toast.show(words.elsewhere(store.name, `${words.notLogged} ${why}`), { tone: "bad" });
  };

  const submit = async (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    // A second press can come before the busy state is on screen.
    if (underWay.current || busy || checking || lost || stop !== undefined) return;
    setPressed(true);
    setRefused({});
    const first = fieldOrder.find((field) => wrong[field] !== undefined);
    if (first !== undefined) {
      focusField(first);
      return;
    }
    underWay.current = true;
    setSaving(true);
    const session = currentSessionGeneration();
    // Anything changed since the last try is another walk-in to the server, or the first one's answer would hide the change.
    const key = sent?.what === what ? sent.key : crypto.randomUUID();
    const outcome = await starting.start({ ...request, clientKey: key });
    underWay.current = false;
    // Nothing is said to whoever signs in next (the session can end a moment before the dialog goes).
    if (session !== currentSessionGeneration()) return;
    if (!onScreen.current) {
      sayElsewhere(outcome);
      return;
    }
    if (outcome.kind === "saved") {
      onLogged?.();
      close({ kind: "saved" });
      toast.show(savedWords(outcome));
      return;
    }
    setSaving(false);
    // Nothing was sent.
    if (outcome.kind === "ignored") return;
    // A refusal made before the server looked says nothing about an unclear try before it.
    const unclear = outcome.kind === "unclear" || (outcome.kind === "notLogged" && retrying);
    setSent(outcome.kind === "keyRefused" ? undefined : { what, key, next: !someone, unclear });
    if (unclear) {
      // Pressed again, it must be the same walk-in, whatever the queue and the appointments say by then.
      setReason(upType);
      setTaker(someone ? "someone" : "next");
      if (someone) setPicked(salespersonId);
    }
    setRefusal(outcome);
    if (outcome.kind === "alreadyHere") {
      setRefusedFor({ who, visit: outcome.openVisit, listReadAt: open.dataUpdatedAt });
      setFocusOn({ target: "[data-stop] button" });
    }
    if (outcome.kind === "nobodyAvailable") {
      setTaker("someone");
      setPressed(false);
      focusField("person");
    }
    if (outcome.kind === "badFields") {
      const { fields, other } = walkInProblems(outcome.errors, person);
      setRefused(fields);
      if (fields.customer !== undefined && customer === undefined) setChosen(undefined);
      if (fields.person !== undefined) setPicked("");
      if (!other) focusField(fieldOrder.find((field) => fields[field] !== undefined));
    }
  };

  // The customer the dialog was opened for is gone: sending it again can only be refused again.
  const givenGone = customer !== undefined && refused.customer !== undefined;
  let said: { title: string; line?: string | undefined } | undefined;
  if (lost) said = { title: crmWords.problems.forbidden };
  else if (refusal?.kind === "unclear") {
    const unread = refusal.readSince !== undefined && open.dataUpdatedAt <= refusal.readSince;
    said = { title: words.unclear, line: unread ? words.unclearNotRead : retrying && !saving ? words.unclearAgain : undefined };
  } else if (refusal?.kind === "notLogged") said = { title: words.notLogged, line: refusal.line };
  else if (refusal?.kind === "keyRefused") said = { title: words.notLogged, line: words.tryOnceMore };
  else if (refusal?.kind === "nobodyAvailable") said = { title: words.notLogged, line: showroomWords.queue.nobodyAvailable };
  else if (refusal?.kind === "badFields" && (walkInProblems(refusal.errors, person).other || givenGone)) {
    said = { title: words.notLogged, line: givenGone ? words.givenGone : crmWords.problems.unknown };
  }

  return (
    <Dialog
      title={words.title}
      onClose={() => {
        close({ kind: "cancelled" });
      }}
      busy={holding}
      returnFocusTo={() => returnFocusTo(closing.current)}
      footer={
        lost ? null : (
          <>
            <Button
              variant="secondary"
              aria-disabled={holding ? true : undefined}
              onClick={() => {
                close({ kind: "cancelled" });
              }}
            >
              {words.cancel}
            </Button>
            {stop === undefined && !givenGone && (
              <Button variant="primary" type="submit" form={formId} busy={busy} aria-disabled={checking ? true : undefined}>
                {words.save}
              </Button>
            )}
          </>
        )
      }
    >
      <div className={styles.walkIn} ref={body}>
        {/* Always present, so what happened is announced also when nobody pressed anything. */}
        <div role="status" className={styles.notices}>
          {said !== undefined && (
            <Banner tone="bad" title={said.title} live={false}>
              {said.line !== undefined && <p>{said.line}</p>}
            </Banner>
          )}
          {stop === undefined && hasEnded && !saving && !lost && <Banner tone="info" title={showroomWords.alreadyHere.ended} live={false} />}
          {namesake !== undefined && (
            <p className={styles.line} dir="auto">
              {words.sameName(customerOf(namesake))}
            </p>
          )}
        </div>
        <AlreadyHere
          store={store}
          visit={stop}
          customerName={found?.name ?? typedName}
          typed={found === undefined}
          now={now}
          zone={zone}
          queue={queue.data}
          listReadAt={open.dataUpdatedAt}
          nameOf={nameOf}
          canTake={can("lead.write", storeId)}
          canAssign={can("lead.assign", storeId)}
          onBusy={setChanging}
          onShowVisit={(visitId) => {
            close({ kind: "shown", visitId });
          }}
          onDone={(visitId) => {
            close({ kind: "handedOver", visitId });
          }}
        />
        {!lost && (
          <>
            <WalkInCustomer
              fixed={customer !== undefined}
              canFind={canFind}
              mode={mode}
              onMode={(next) => {
                if (holding) return;
                setMode(next);
                setPressed(false);
              }}
              chosen={chosen}
              onChosen={(next) => {
                if (!holding) choose(next);
              }}
              error={errors.customer}
            />
            <form id={formId} className={styles.walkInForm} noValidate onSubmit={(event) => void submit(event)}>
              {mode === "new" && (
                <NewPersonFields
                  person={person}
                  errors={errors}
                  readOnly={holding}
                  onChange={(field, value) => {
                    setPerson((current) => ({ ...current, [field]: value }));
                    forget(field);
                  }}
                />
              )}
              {stop === undefined && (
                <>
                  <fieldset className={styles.choices}>
                    <legend className={styles.choicesLegend}>{words.why}</legend>
                    <p role="status" className={styles.hint}>
                      {found === undefined
                        ? ""
                        : !hasZone
                          ? words.noZone
                          : checking
                            ? words.checking
                            : notChecked
                              ? words.notChecked
                              : appointment === undefined
                                ? ""
                                : words.hint(found.name, formatStoreTime(appointment.scheduledStart, zone), appointment.userId === null ? undefined : (appointment.userDisplayName ?? showroomWords.visits.nameUnavailable))}
                    </p>
                    <div className={styles.radios}>
                      {upTypes.map((type) => (
                        <WalkInRadio
                          key={type}
                          name={reasonName}
                          label={showroomWords.visits.upType[type]}
                          checked={upType === type}
                          onChoose={() => {
                            if (!saving) setReason(type);
                          }}
                        />
                      ))}
                    </div>
                  </fieldset>
                  <fieldset className={styles.choices}>
                    <legend className={styles.choicesLegend}>{words.salesperson}</legend>
                    <WalkInRadio
                      name={takerName}
                      label={next === undefined ? words.nextUnknown : showroomWords.queue.nextUp(next.displayName)}
                      checked={!someone}
                      unavailable={nobodyToTake}
                      describedBy={nobodyToTake ? nobodyId : undefined}
                      onChoose={() => {
                        if (!saving) setTaker("next");
                      }}
                    />
                    {nobodyToTake && (
                      <p id={nobodyId} className={styles.line}>
                        {showroomWords.queue.nobodyAvailable}
                      </p>
                    )}
                    <WalkInRadio
                      name={takerName}
                      label={words.someone}
                      checked={someone}
                      onChoose={() => {
                        if (!saving) setTaker("someone");
                      }}
                    />
                    {someone &&
                      (people.data !== undefined ? (
                        <Field label={words.person} error={errors.person} required>
                          <PersonPicker
                            data-field="person"
                            people={listed}
                            youId={me.userId}
                            noneLabel={words.choosePerson}
                            value={salespersonId ?? ""}
                            onChange={(event) => {
                              if (saving) return;
                              setTaker("someone");
                              setPicked(event.target.value);
                              forget("person");
                            }}
                          />
                        </Field>
                      ) : people.isError ? (
                        <div className={styles.chosen}>
                          <p className={styles.line}>{words.peopleFailed}</p>
                          <Button variant="secondary" onClick={() => void people.refetch()}>
                            {words.tryAgain}
                          </Button>
                        </div>
                      ) : (
                        <Spinner label={words.peopleLoading} showLabel />
                      ))}
                  </fieldset>
                </>
              )}
            </form>
          </>
        )}
      </div>
    </Dialog>
  );
}
