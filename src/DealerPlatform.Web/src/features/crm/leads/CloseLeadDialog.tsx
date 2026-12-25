import { useQueryClient } from "@tanstack/react-query";
import { useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Dialog, Field, TextArea, useToast } from "../../../ui";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { LeadDetail } from "../crmTypes";
import { useReadAgain } from "../readAgain";
import { readLead } from "./leadQueries";
import { leadNotRead } from "./leadRefusals";
import { useCloseLead, useCloseOpportunity, type OpportunityOutcome } from "./leadWrites";
import { leadWords } from "./leadWords";
import styles from "./LeadPage.module.css";

const words = leadWords;
/** The opportunity's limit (200): the same reason goes to both, and the lead's own limit (500) is longer. */
export const maxCloseReason = 200;

interface Refusal {
  title: string;
  line?: string | undefined;
  stale?: boolean | undefined;
  /** Nothing more to try here: only Cancel is left. */
  final?: boolean | undefined;
}

/** The reason as the form checks it before anything is sent; undefined when it may be sent. */
function reasonProblem(reason: string): string | undefined {
  const trimmed = reason.trim();
  if (trimmed === "") return words.close.reasonRequired;
  if (trimmed.length > maxCloseReason) return words.close.reasonTooLong;
  return undefined;
}

/** `answered`: whether the lead was read again after an unclear outcome; only then is it said. */
function refusalOf(error: unknown, answered: boolean): Refusal {
  if (isStaleWrite(error)) return { title: words.stale, line: words.staleNext, stale: true };
  if (error instanceof ApiError && error.status === 428) return { title: error.message, stale: true };
  if (isUnclearOutcome(error)) return { title: words.unclear.close, line: answered ? words.unclear.next : words.unclear.notRead };
  if (error instanceof ApiError && error.status === 404) return { title: words.gone, final: true };
  return { title: words.notSaved, line: crmErrorMessage(error) };
}

export interface CloseLeadDialogProps {
  /** The lead as it was when the dialog opened: its version is kept (a re-read of the page under the dialog does not change it). */
  lead: LeadDetail;
  /** The lead's open opportunity, closed with it; undefined when it has none. */
  opportunityId: string | undefined;
  /** Called after the lead closed, with what became of its opportunity and the reason (kept in memory for "Close the opportunity"). */
  onClosed: (outcome: OpportunityOutcome, reason: string) => void;
  /** The reason typed, handed up (memory only) when the close's outcome is unclear, for "Close the opportunity" if it did close. */
  onUnclear?: ((reason: string) => void) | undefined;
  onClose: () => void;
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * "Close this lead" (design 5.2 screen 3): Mark as lost or Mark as bad, with one reason (required, at most 200 characters, the
 * opportunity's limit). Says before saving that its open opportunity is marked lost with the same reason (only when it has one) and that
 * it cannot be undone. The reason is customer data: it is sent in the two bodies and shown in its own field, nowhere else.
 */
export function CloseLeadDialog({ lead: opened, opportunityId, onClosed, onUnclear, onClose, returnFocusTo }: CloseLeadDialogProps) {
  const close = useCloseLead();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const formId = useId();
  const howId = useId();
  // The copy the next save is made from: what was opened, then what a Reload read (its version is sent; B-I1 compares the rest).
  const [basis, setBasis] = useState(opened);
  const [how, setHow] = useState<"Lost" | "Bad">("Lost");
  const [reason, setReason] = useState("");
  const [reasonError, setReasonError] = useState<string | undefined>(undefined);
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [reloading, setReloading] = useState(false);
  const reasonRef = useRef<HTMLTextAreaElement>(null);

  /** Reads the lead again: its version becomes the one the next save sends; a lead no longer New or Working cannot be closed here. */
  const readAgain = async () => {
    setReloading(true);
    try {
      const fresh = await readLead(opened.id);
      queryClient.setQueryData(crmKeys.lead(opened.id), fresh);
      void queryClient.invalidateQueries({ queryKey: crmKeys.customer(opened.customerId) });
      setBasis(fresh);
      setRefusal(fresh.status === "New" || fresh.status === "Working" ? undefined : { title: words.close.cannotNow(words.statusName[fresh.status]), final: true });
    } catch (error) {
      setRefusal(leadNotRead(error));
    } finally {
      setReloading(false);
    }
  };
  const reload = () => runOnce(readAgain);

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      const problem = reasonProblem(reason);
      if (problem !== undefined) {
        setReasonError(problem);
        reasonRef.current?.focus();
        return;
      }
      setReasonError(undefined);
      setRefusal(undefined);
      const sent = reason.trim();
      try {
        const outcome = await close.mutateAsync({ lead: basis, status: how, reason: sent, opportunityId });
        close.reset();
        toast.show(words.done[how]);
        onClosed(outcome, sent);
        onClose();
      } catch (error) {
        close.reset();
        if (isSessionEnded(error)) return;
        if (error instanceof ApiError && error.status === 409) {
          // Not allowed from the lead's status now: read it again and say what it is.
          await readAgain();
          return;
        }
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined && "reason" in error.fieldErrors) {
          setReasonError(words.close.reasonTooLong);
          reasonRef.current?.focus();
          return;
        }
        if (isUnclearOutcome(error) || (error instanceof ApiError && error.status === 404)) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.customer(opened.customerId) });
        }
        if (error instanceof ApiError && error.status === 404) void queryClient.invalidateQueries({ queryKey: crmKeys.lead(opened.id) });
        if (isUnclearOutcome(error)) onUnclear?.(sent);
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal(refusalOf(error, isUnclearOutcome(error) && (await again.record(crmKeys.lead(opened.id)))));
      }
    });
  };

  const saving = close.isPending || again.reading;
  const busy = saving || reloading;
  const final = refusal?.final === true;
  return (
    <Dialog
      title={words.close.title}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.close.cancel}
          </Button>
          {!final && (
            <Button variant="danger" type="submit" form={formId} busy={saving}>
              {words.close.save}
            </Button>
          )}
        </>
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        {refusal !== undefined && (
          <Banner tone={final ? "warn" : "bad"} title={refusal.title} action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}>
            {refusal.line !== undefined && <p>{refusal.line}</p>}
          </Banner>
        )}
        <fieldset className={styles.choices} aria-describedby={`${howId}-help`}>
          <legend className={styles.legend}>{words.close.how}</legend>
          {(["Lost", "Bad"] as const).map((value) => (
            <label key={value} className={styles.choice}>
              <input
                type="radio"
                name={`${formId}-how`}
                value={value}
                checked={how === value}
                onChange={() => {
                  setHow(value);
                }}
              />
              {value === "Lost" ? words.close.lost : words.close.bad}
            </label>
          ))}
        </fieldset>
        <p id={`${howId}-help`} className={styles.muted}>
          {how === "Lost" ? words.close.lostHelp : words.close.badHelp}
        </p>
        <Field label={words.close.reason} error={reasonError} required>
          <TextArea
            ref={reasonRef}
            rows={3}
            value={reason}
            onChange={(event) => {
              setReason(event.target.value);
            }}
          />
        </Field>
        <CharacterCount value={reason} max={maxCloseReason} />
        {opportunityId !== undefined && <p className={styles.line}>{words.close.opportunity}</p>}
        <p className={styles.line}>{words.close.final}</p>
      </form>
    </Dialog>
  );
}

export interface CloseOpportunityDialogProps {
  lead: LeadDetail;
  opportunityId: string;
  /** The reason typed when the lead was closed, if this page still has it in memory; else the person gives it again. */
  reason: string;
  onClose: () => void;
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * "Close the opportunity": the second half of a close that did not finish (the lead is Lost or Bad, its opportunity still open). The
 * opportunity is read again and marked lost with the reason; the lead is not changed again.
 */
export function CloseOpportunityDialog({ lead, opportunityId, reason: remembered, onClose, returnFocusTo }: CloseOpportunityDialogProps) {
  const closeOpportunity = useCloseOpportunity();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const formId = useId();
  const [reason, setReason] = useState(remembered);
  const [reasonError, setReasonError] = useState<string | undefined>(undefined);
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const reasonRef = useRef<HTMLTextAreaElement>(null);

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      const problem = reasonProblem(reason);
      if (problem !== undefined) {
        setReasonError(problem);
        reasonRef.current?.focus();
        return;
      }
      setReasonError(undefined);
      setRefusal(undefined);
      try {
        const outcome = await closeOpportunity.mutateAsync({ lead, opportunityId, reason: reason.trim() });
        closeOpportunity.reset();
        toast.show(outcome === "closed" ? words.half.done : outcome === "sold" ? words.half.alreadySold : words.half.alreadyClosed);
        onClose();
      } catch (error) {
        closeOpportunity.reset();
        if (isSessionEnded(error)) return;
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined && "lostReason" in error.fieldErrors) {
          setReasonError(words.close.reasonTooLong);
          reasonRef.current?.focus();
          return;
        }
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 409)) {
          // It moved between the read and the change: the page shows it as it is now; try again.
          setRefusal({ title: words.opportunityMoved });
          return;
        }
        if (isUnclearOutcome(error)) {
          const answered = await again.record(crmKeys.opportunity(opportunityId));
          setRefusal({ title: words.unclear.opportunity, line: answered ? words.unclear.opportunityNext : words.unclear.opportunityNotRead });
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error) });
      }
    });
  };

  const busy = closeOpportunity.isPending || again.reading;
  return (
    <Dialog
      title={words.half.dialogTitle}
      description={words.half.dialogText}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.close.cancel}
          </Button>
          <Button variant="danger" type="submit" form={formId} busy={busy}>
            {words.half.save}
          </Button>
        </>
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        {refusal !== undefined && (
          <Banner tone="bad" title={refusal.title}>
            {refusal.line !== undefined && <p>{refusal.line}</p>}
          </Banner>
        )}
        <Field label={words.close.reason} error={reasonError} required>
          <TextArea
            ref={reasonRef}
            rows={3}
            value={reason}
            onChange={(event) => {
              setReason(event.target.value);
            }}
          />
        </Field>
        <CharacterCount value={reason} max={maxCloseReason} />
      </form>
    </Dialog>
  );
}
