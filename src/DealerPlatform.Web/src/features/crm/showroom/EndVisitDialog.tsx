import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import { currentSessionGeneration } from "../../../api/queryClient";
import { Banner, Button, CharacterCount, Dialog, Field, TextInput, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import type { BoardVisit, MeRooftop, OpenVisits } from "../crmTypes";
import { crmWords } from "../crmWords";
import type { OpenVisitsQuery } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import { customerOf, salespersonOf } from "./visitNames";
import type { EndVisitOutcome, EndVisits } from "./visitWrites";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.endDialog;
/** The server's limit on an outcome (`ShowroomService.MaxOutcomeLength`). */
const maxOutcome = 200;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/**
 * Whether the open visits on screen say that `visit` has ended. Not when it may only have been cut off: the server answers the 200 newest,
 * so with `more` a visit older than the oldest of them can be missing and still be open.
 */
function hasLeft(open: OpenVisits | undefined, visit: BoardVisit): boolean {
  if (open === undefined || open.visits.some((v) => same(v.id, visit.id))) return false;
  const oldest = open.visits[0];
  return !(open.more && oldest !== undefined && Date.parse(visit.arrivedAt) <= Date.parse(oldest.arrivedAt));
}

export interface EndVisitDialogProps {
  store: MeRooftop;
  /** The visit as its row showed it when End visit was pressed. */
  visit: BoardVisit;
  /** The open visits on screen: they say when the visit ends meanwhile. */
  open: OpenVisitsQuery;
  ending: EndVisits;
  /** What to say once it is saved. */
  savedWords: string;
  onClose: () => void;
  returnFocusTo: (saved: boolean) => HTMLElement | null | undefined;
}

/**
 * Ends a visit with an outcome (design 5.4): a quick choice fills the text, or it is typed. The page holds this dialog, so it stays when
 * its row leaves the list: it then says that the visit has ended, keeps what was typed to read, and leaves only Close. It never closes by
 * itself except after its own save. How a save went is always said: in a toast that names the store when the dialog has gone meanwhile.
 */
export function EndVisitDialog({ store, visit, open, ending, savedWords, onClose, returnFocusTo }: EndVisitDialogProps) {
  const { can } = useCrmArea();
  const storeId = store.rooftopId;
  const toast = useToast();
  const formId = useId();
  const outcomeRef = useRef<HTMLInputElement>(null);
  const saved = useRef(false);
  const underWay = useRef(false);
  // The dialog goes with its store's page, also during a save.
  const onScreen = useRef(false);
  useEffect(() => {
    onScreen.current = true;
    return () => {
      onScreen.current = false;
    };
  }, []);
  const [outcome, setOutcome] = useState("");
  const [problem, setProblem] = useState<string | undefined>(undefined);
  const [refusal, setRefusal] = useState<EndVisitOutcome | undefined>(undefined);
  // From the press until it is known how it went (or the dialog has closed): the row going meanwhile is this save, not someone else's.
  const [saving, setSaving] = useState(false);
  // Once one try was unclear, whoever ended the visit may have been this person.
  const [everUnclear, setEverUnclear] = useState(false);

  const busy = saving || ending.busy;
  /** Another save at the store, from before this dialog was opened. */
  const waits = !busy && ending.waits;
  /** As the list has it now, while it does: the visit can be handed to somebody else meanwhile. */
  const shown = open.data?.visits.find((v) => same(v.id, visit.id)) ?? visit;
  const lost = !saving && (refusal?.kind === "lostAccess" || !can("lead.write", storeId));
  const ended = !saving && (refusal?.kind === "alreadyEnded" || hasLeft(open.data, visit));
  const final = lost || ended;

  const check = (text: string) => (text === "" ? words.outcomeMissing : text.length > maxOutcome ? words.outcomeTooLong : undefined);
  /** Says how a save went whose dialog has gone (another store or page was opened during it). */
  const sayElsewhere = (result: EndVisitOutcome) => {
    const say = (what: string, tone?: "bad" | "warn") => {
      toast.show(words.elsewhere(store.name, what), tone && { tone });
    };
    switch (result.kind) {
      case "ignored":
        return;
      case "saved":
        say(savedWords);
        return;
      case "unclear":
        say(words.unclear, "bad");
        return;
      case "alreadyEnded":
        say(everUnclear ? `${words.hasEnded} ${words.hasEndedNext}` : words.alreadyEnded, "warn");
        return;
      case "lostAccess":
        say(`${words.notEnded} ${crmWords.problems.forbidden}`, "bad");
        return;
      case "badOutcome":
        say(`${words.notEnded} ${words.outcomeTooLong}`, "bad");
        return;
      case "notEnded":
        say(`${words.notEnded} ${result.line}`, "bad");
    }
  };

  const submit = async (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    // A second press can come before the busy state is on screen.
    if (underWay.current || busy || waits || final) return;
    const text = outcome.trim();
    const found = check(text);
    setProblem(found);
    if (found !== undefined) {
      outcomeRef.current?.focus();
      return;
    }
    setRefusal(undefined);
    setSaving(true);
    underWay.current = true;
    const session = currentSessionGeneration();
    const result = await ending.end(visit.id, text);
    underWay.current = false;
    // Nothing is said to whoever signs in next (the session can end a moment before the dialog goes).
    if (session !== currentSessionGeneration()) return;
    if (!onScreen.current) {
      sayElsewhere(result);
      return;
    }
    if (result.kind === "saved") {
      saved.current = true;
      onClose();
      toast.show(savedWords);
      return;
    }
    setSaving(false);
    setRefusal(result);
    if (result.kind === "unclear") setEverUnclear(true);
    if (result.kind === "badOutcome") {
      setProblem(words.outcomeTooLong);
      outcomeRef.current?.focus();
    }
  };

  const unclearLine = (readSince: number | undefined) => {
    if (readSince !== undefined && open.dataUpdatedAt <= readSince) return words.unclearNotRead;
    return open.data?.visits.some((v) => same(v.id, visit.id)) === true ? words.unclearNext : words.unclearNotListed;
  };
  let said: { title: string; line?: string | undefined } | undefined;
  if (lost) said = { title: crmWords.problems.forbidden };
  else if (ended) said = everUnclear ? { title: words.hasEnded, line: words.hasEndedNext } : { title: words.alreadyEnded };
  else if (refusal?.kind === "unclear") said = { title: words.unclear, line: unclearLine(refusal.readSince) };
  else if (refusal?.kind === "notEnded") said = { title: words.notEnded, line: refusal.line };

  return (
    <Dialog
      title={words.title}
      onClose={onClose}
      busy={busy}
      returnFocusTo={() => returnFocusTo(saved.current)}
      footer={
        final ? null : (
          <>
            <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
              {words.cancel}
            </Button>
            <Button variant="primary" type="submit" form={formId} busy={busy} aria-disabled={waits ? true : undefined}>
              {words.save}
            </Button>
          </>
        )
      }
    >
      <form id={formId} className={styles.endForm} noValidate onSubmit={(event) => void submit(event)}>
        <p className={styles.line} dir="auto">
          {words.who(customerOf(shown), salespersonOf(shown))}
        </p>
        {/* Always present, so what happened to the visit is announced also when nobody pressed anything. */}
        <div role="status" className={styles.notice}>
          {said !== undefined && (
            <Banner tone={ended && !lost ? "warn" : "bad"} title={said.title} live={false}>
              {said.line !== undefined && <p>{said.line}</p>}
            </Banner>
          )}
          {waits && !final && <p className={styles.line}>{showroomWords.stillSaving}</p>}
        </div>
        {!final && (
          <div role="group" aria-label={words.quick} className={styles.quick}>
            {words.quickOutcomes.map((choice) => (
              <Button
                key={choice}
                variant="secondary"
                aria-pressed={outcome === choice}
                aria-disabled={busy ? true : undefined}
                onClick={() => {
                  setOutcome(choice);
                  setProblem(undefined);
                }}
              >
                {choice}
              </Button>
            ))}
          </div>
        )}
        <div className={styles.outcomeField}>
          <Field label={words.outcome} error={final ? undefined : problem} required={!final}>
            <TextInput
              ref={outcomeRef}
              value={outcome}
              readOnly={final || saving}
              autoComplete="off"
              onChange={(event) => {
                const { value } = event.target;
                setOutcome(value);
                // Once something was wrong, what is said about it follows the text.
                setProblem((current) => (current === undefined ? undefined : check(value.trim())));
              }}
            />
          </Field>
          {!final && <CharacterCount value={outcome} max={maxOutcome} always />}
        </div>
      </form>
    </Dialog>
  );
}
