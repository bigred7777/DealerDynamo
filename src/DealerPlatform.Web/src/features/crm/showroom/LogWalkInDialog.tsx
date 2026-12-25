import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import { currentSessionGeneration } from "../../../api/queryClient";
import { Banner, Button, Checkbox, Dialog, Field, PersonPicker, Spinner, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { pickerPeople, useAssignablePeople } from "../crmPeople";
import { formatStoreTime, isKnownZone, storeToday } from "../crmTime";
import type { BoardVisit, MeRooftop, OpenVisits } from "../crmTypes";
import { crmWords } from "../crmWords";
import { useOpenVisits, useTodaysAppointments, useUpQueue } from "./showroomQueries";
import { whenArrived } from "./showroomTime";
import { showroomWords } from "./showroomWords";
import { useTickingNow } from "./useTickingNow";
import { customerOf, salespersonOf } from "./visitNames";
import { useStartVisit, type StartVisitOutcome } from "./visitWrites";
import { NewPersonFields, WalkInCustomer, type ChosenCustomer } from "./WalkInCustomer";
import { emptyPerson, personErrors, upTypes, walkInProblems, walkInRequest, type UpType, type WalkInField } from "./walkInForm";
import { attemptOf, concerns, doubtedBy, nextUp, openVisitOf, sameName, todaysAppointment } from "./walkInRules";
import type { WalkInTries } from "./walkInTries";
import { WalkInRadio } from "./WalkInRadio";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.walkIn;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
/** The fields in their order on screen: the first one with something wrong gets focus. */
const fieldOrder: readonly WalkInField[] = ["customer", "firstName", "lastName", "phone", "email", "person"];

/** Why the dialog closes: nothing was done, the walk-in was logged, or the person asked to see a visit that is there already. */
export type WalkInClosing = { kind: "cancelled" | "saved" } | { kind: "shown"; visitId: string };

export interface LogWalkInDialogProps {
  /** Where the visit is logged: this store's queue, people, appointments and clock, whatever store is selected. */
  store: MeRooftop;
  /** The customer it is for, when that is known: it cannot be changed in the dialog. */
  customer?: ChosenCustomer | undefined;
  /** The page's unclear tries at this store (`useWalkInTries`): they outlive the dialog. */
  tries: WalkInTries;
  /** Called once it is logged, just before the dialog closes. */
  onLogged?: (() => void) | undefined;
  /** The dialog closes, and why: a page without the list of visits goes to it when one was to be shown. */
  onClose: (how: WalkInClosing) => void;
  returnFocusTo: (how: WalkInClosing) => HTMLElement | null | undefined;
}

/**
 * Logs a walk-in (design 5.3): who came, why, and who takes them. Someone who has an appointment today is preselected as such, with its
 * salesperson, wherever the person has not chosen themselves. A customer who is in the showroom already is not logged again.
 *
 * The server would log the same customer twice, so the open visits are read again just before every save. After an outcome nobody can
 * tell (Review Focus 3) nothing more is sent unless that read answers and shows nothing that may be the first try: a visit of the chosen
 * customer stops it; one begun since that may be a typed customer's must first be told apart by the person, under the same name with a
 * tick of its own (two people can have one name), under another because the server may have matched an existing customer. This holds
 * whatever is retyped, and also when the dialog is closed and opened again: the page keeps the tries (`walkInRules` says when they end).
 *
 * How a save went is always said: in a toast that names the store when the dialog has gone meanwhile.
 */
export function LogWalkInDialog({ store, customer, tries, onLogged, onClose, returnFocusTo }: LogWalkInDialogProps) {
  const { me, can, canAnywhere, now: clock, viewerZone } = useCrmArea();
  const storeId = store.rooftopId;
  const hasZone = isKnownZone(store.timeZone);
  const zone = hasZone ? store.timeZone : viewerZone;
  const now = useTickingNow(clock);
  const toast = useToast();
  const formId = useId();
  const [reasonName, takerName, nobodyId, namesakesId, maybeId] = [useId(), useId(), useId(), useId(), useId()];
  const body = useRef<HTMLDivElement>(null);
  const closing = useRef<WalkInClosing>({ kind: "cancelled" });

  const queue = useUpQueue(storeId);
  const open = useOpenVisits(storeId);
  const people = useAssignablePeople(storeId);
  const starting = useStartVisit(storeId);

  // 1. The customer.
  const canFind = canAnywhere("customer.read");
  const [mode, setMode] = useState<"find" | "new">(canFind || customer !== undefined ? "find" : "new");
  const [chosen, setChosen] = useState<ChosenCustomer | undefined>(customer);
  const [person, setPerson] = useState(emptyPerson);
  const found = mode === "find" ? chosen : undefined;
  const typedName = `${person.firstName} ${person.lastName}`;
  const theirName = found?.name ?? typedName;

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
  const someone = nobody || (taker ?? (booked === undefined ? "next" : "someone")) === "someone";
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
  const attempts = tries.list;
  /** The visits the person said are someone else's. */
  const [toldApart, setToldApart] = useState<readonly string[]>([]);
  const [pressed, setPressed] = useState(false);
  const [refused, setRefused] = useState<Partial<Record<WalkInField, string>>>({});
  const busy = saving || starting.busy;
  const lost = !saving && (refusal?.kind === "lostAccess" || !can("lead.write", storeId));

  // Another chosen customer is told by their id from a try for a chosen one; a typed one may be anybody a try was for.
  const unsettled = attempts.filter((attempt) => concerns(attempt, found === undefined ? { name: typedName, email: person.email, phone: person.phone } : { name: theirName }));
  const doubtful = found === undefined ? unsettled : unsettled.filter((attempt) => attempt.customerId === null);
  /** What the open visits say about who is being logged: here already, or visits that may be an earlier try's. */
  const judge = (visits: OpenVisits | undefined): { here?: BoardVisit | undefined; doubts: BoardVisit[] } => {
    const here = found === undefined ? undefined : openVisitOf(visits, found.id);
    if (here !== undefined) return { here, doubts: [] };
    const ids = new Set(doubtful.flatMap((attempt) => doubtedBy(visits, attempt)).map((v) => v.id));
    return { doubts: (visits?.visits ?? []).filter((v) => ids.has(v.id)) };
  };
  const apart = (visits: BoardVisit[]) => visits.every((v) => toldApart.includes(v.id));
  // One's own save shows in the list before its answer comes: that is not somebody who was here already.
  const judged = saving || lost ? { here: undefined, doubts: [] } : judge(open.data);
  const { here } = judged;
  // A try from before the dialog was opened: nothing to ask until there is somebody it could be about.
  const named = found !== undefined || (mode === "new" && [person.firstName, person.lastName, person.phone, person.email].some((value) => value.trim() !== ""));
  const doubts = named || refusal?.kind === "unclear" ? judged.doubts : [];
  const isNamesake = (v: BoardVisit) => sameName(theirName, v.customerName ?? "");
  const [namesakes, maybe] = [doubts.filter(isNamesake), doubts.filter((v) => !isNamesake(v))];
  const namesake = saving || lost || mode !== "new" || namesakes.length > 0 ? undefined : open.data?.visits.find(isNamesake);
  // The visits the person was told of: a try whose own visit is among them needs no more asking about others (`tries.shown`).
  const wereShown = useRef(new Set<string>());
  const showing = here !== undefined || doubts.length > 0;
  useEffect(() => {
    for (const visit of here === undefined ? doubts : [here]) wereShown.current.add(visit.id.toLowerCase());
  });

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
    if (wereShown.current.size > 0) tries.shown(starting.openNow(), new Set(wereShown.current));
    onClose(how);
  };
  const choose = (next: ChosenCustomer | undefined) => {
    setChosen(next);
    setPressed(false);
    setRefusal((current) => (current?.kind === "unclear" ? current : undefined));
    forget("customer");
    setFocusOn({ target: next === undefined ? "input[type=search]" : "[data-field=chosen]" });
  };

  const savedWords = ({ answer, visit, another }: Extract<StartVisitOutcome, { kind: "saved" }>): string => {
    const salesperson = visit && salespersonOf(visit);
    const parts: string[] = [salesperson === undefined ? words.logged : words.loggedFor(salesperson)];
    if (mode === "new" && !answer.customerCreated) parts.push(visit === undefined ? words.existing : words.existingNamed(customerOf(visit)));
    if (another) parts.push(words.twoVisits);
    return parts.join(" ");
  };

  /** Reads who is here, then sends; undefined when nothing was sent and the list on screen says why. */
  const send = async (): Promise<StartVisitOutcome | undefined> => {
    const since = open.dataUpdatedAt;
    const answered = await starting.readOpen();
    if (!onScreen.current) return undefined;
    // Only a first try may go without: the server refuses nothing here, so after an unclear one the list is all there is.
    if (!answered && unsettled.length > 0) return refusal?.kind === "unclear" ? { kind: "unclear", readSince: since } : { kind: "notLogged", line: words.unclearNotRead };
    const visits = starting.openNow();
    const known = judge(visits);
    if (known.here !== undefined || !apart(known.doubts)) {
      if (known.here === undefined) setFocusOn({ target: "input[type=checkbox]:not(:checked)" });
      return undefined;
    }
    const request = walkInRequest({ storeId, customer: found === undefined ? { person } : { id: found.id }, upType, salespersonId: someone ? salespersonId : undefined });
    const outcome = await starting.start(request);
    if (outcome.kind === "unclear") tries.add(attemptOf(visits, request));
    if (outcome.kind === "saved") {
      // First what the person was shown, as `close` does: the visits just told apart are the earlier try's only candidates from now on.
      // Settled first, they would be known already, and every visit begun later would be asked about again.
      tries.shown(visits, new Set(wereShown.current));
      tries.settle({ visitId: outcome.answer.visitId, customerId: outcome.answer.customerId, name: theirName, apart: known.doubts });
    }
    return outcome;
  };

  /** Says how a save went whose dialog has gone (another store or page was opened during it): nobody may take it for saved, or for lost. */
  const sayElsewhere = (outcome: StartVisitOutcome | undefined) => {
    if (outcome?.kind === "ignored") return;
    if (outcome?.kind === "saved") {
      toast.show(words.elsewhere(store.name, savedWords(outcome)));
      return;
    }
    if (outcome?.kind === "unclear") {
      toast.show(words.elsewhere(store.name, words.unclear), { tone: "bad" });
      return;
    }
    let why: string | undefined;
    if (outcome?.kind === "nobodyAvailable") why = showroomWords.queue.nobodyAvailable;
    else if (outcome?.kind === "lostAccess") why = crmWords.problems.forbidden;
    else if (outcome?.kind === "badFields") {
      const { fields } = walkInProblems(outcome.errors, person);
      why = (fields.customer !== undefined && customer !== undefined ? words.givenGone : Object.values(fields)[0]) ?? crmWords.problems.unknown;
    }
    else why = outcome?.line;
    toast.show(words.elsewhere(store.name, why === undefined ? words.notLogged : `${words.notLogged} ${why}`), { tone: "bad" });
  };

  const submit = async (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    // A second press can come before the busy state is on screen.
    if (underWay.current || busy || checking || lost || here !== undefined) return;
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
    const outcome = await send();
    underWay.current = false;
    // Nothing is said to whoever signs in next (the session can end a moment before the dialog goes).
    if (session !== currentSessionGeneration()) return;
    if (!onScreen.current) {
      sayElsewhere(outcome);
      return;
    }
    if (outcome?.kind === "saved") {
      onLogged?.();
      close({ kind: "saved" });
      toast.show(savedWords(outcome));
      return;
    }
    setSaving(false);
    // Nothing was sent: what was said about the last try still holds.
    if (outcome === undefined) return;
    setRefusal(outcome);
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
  const sinceOf = (visit: BoardVisit) => whenArrived(visit.arrivedAt, now, zone);
  let said: { title: string; line?: string | undefined } | undefined;
  if (lost) said = { title: crmWords.problems.forbidden };
  else if (refusal?.kind === "unclear") {
    const unread = refusal.readSince !== undefined && open.dataUpdatedAt <= refusal.readSince;
    said = { title: words.unclear, line: unread ? words.unclearNotRead : !showing && !saving ? words.unclearNotThere : undefined };
  } else if (refusal?.kind === "notLogged") said = { title: words.notLogged, line: refusal.line };
  else if (refusal?.kind === "nobodyAvailable") said = { title: words.notLogged, line: showroomWords.queue.nobodyAvailable };
  else if (refusal?.kind === "badFields" && (walkInProblems(refusal.errors, person).other || givenGone)) {
    said = { title: words.notLogged, line: givenGone ? words.givenGone : crmWords.problems.unknown };
  } else if (doubts.length > 0) said = { title: words.earlierUnclear };

  /** What is said of visits the person must tell apart before a save. The tick for them stands outside the live region (`tickFor`). */
  const doubtWords = (visits: BoardVisit[], id: string, title: string, listed: boolean) =>
    visits.length > 0 && (
      <div id={id}>
        <Banner tone="warn" title={title} live={false}>
          {listed && (
            <ul className={styles.maybe}>
              {visits.map((visit) => (
                <li key={visit.id} dir="auto">
                  {words.maybeVisit(customerOf(visit), salespersonOf(visit), sinceOf(visit))}
                </li>
              ))}
            </ul>
          )}
        </Banner>
      </div>
    );
  /** The one tick for those visits. */
  const tickFor = (visits: BoardVisit[], id: string, label: string) => {
    const ids = visits.map((v) => v.id);
    return (
      visits.length > 0 && (
        <Checkbox
          label={label}
          aria-describedby={id}
          checked={apart(visits)}
          onChange={(event) => {
            const { checked } = event.target;
            setToldApart((current) => [...current.filter((id) => !ids.includes(id)), ...(checked ? ids : [])]);
          }}
        />
      )
    );
  };
  const [oneNamesake] = namesakes;
  /** The one visit that can be looked at instead of logging another. */
  const showable = here ?? (namesakes.length === 1 ? oneNamesake : undefined);

  return (
    <Dialog
      title={words.title}
      onClose={() => {
        close({ kind: "cancelled" });
      }}
      busy={saving}
      returnFocusTo={() => returnFocusTo(closing.current)}
      footer={
        lost ? null : (
          <>
            <Button
              variant="secondary"
              aria-disabled={saving ? true : undefined}
              onClick={() => {
                close({ kind: "cancelled" });
              }}
            >
              {words.cancel}
            </Button>
            {here === undefined && !givenGone && (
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
          {here !== undefined && <Banner tone="warn" title={words.already(found?.name ?? customerOf(here), salespersonOf(here), sinceOf(here))} live={false} />}
          {namesake !== undefined && (
            <p className={styles.line} dir="auto">
              {words.sameName(customerOf(namesake))}
            </p>
          )}
          {oneNamesake !== undefined &&
            doubtWords(
              namesakes,
              namesakesId,
              namesakes.length === 1 ? words.already(customerOf(oneNamesake), salespersonOf(oneNamesake), sinceOf(oneNamesake)) : words.maybe(namesakes.length),
              namesakes.length > 1,
            )}
          {doubtWords(maybe, maybeId, words.maybe(maybe.length), true)}
        </div>
        {/* Controls stand beside the live region, not in it: there they would be read out again with every change of its words. */}
        {(showable !== undefined || doubts.length > 0) && (
          <div className={styles.noticeControls}>
            {showable !== undefined && (
              <Button
                variant="secondary"
                onClick={() => {
                  close({ kind: "shown", visitId: showable.id });
                }}
              >
                {words.show}
              </Button>
            )}
            {tickFor(namesakes, namesakesId, words.sameNameApart)}
            {tickFor(maybe, maybeId, words.notThem)}
          </div>
        )}
        {!lost && (
          <>
            <WalkInCustomer
              fixed={customer !== undefined}
              canFind={canFind}
              mode={mode}
              onMode={(next) => {
                if (saving) return;
                setMode(next);
                setPressed(false);
              }}
              chosen={chosen}
              onChosen={(next) => {
                if (!saving) choose(next);
              }}
              error={errors.customer}
            />
            {found !== undefined && here === undefined && open.data?.more === true && <p className={styles.line}>{words.checkedNewest}</p>}
            <form id={formId} className={styles.walkInForm} noValidate onSubmit={(event) => void submit(event)}>
              {mode === "new" && (
                <NewPersonFields
                  person={person}
                  errors={errors}
                  readOnly={saving}
                  onChange={(field, value) => {
                    setPerson((current) => ({ ...current, [field]: value }));
                    forget(field);
                  }}
                />
              )}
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
                  unavailable={nobody}
                  describedBy={nobody ? nobodyId : undefined}
                  onChoose={() => {
                    if (!saving) setTaker("next");
                  }}
                />
                {nobody && (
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
            </form>
          </>
        )}
      </div>
    </Dialog>
  );
}
