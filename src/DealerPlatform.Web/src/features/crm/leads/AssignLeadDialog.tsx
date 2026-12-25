import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Dialog, ErrorState, Field, PersonPicker, Spinner, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { pickerPeople, useAssignablePeople } from "../crmPeople";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { LeadDetail } from "../crmTypes";
import { useReadAgain } from "../readAgain";
import { readLead } from "./leadQueries";
import { canAssignFrom } from "./leadTransitions";
import { useAssignLead } from "./leadWrites";
import { leadWords } from "./leadWords";
import styles from "./LeadPage.module.css";

const words = leadWords.assignDialog;
const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();
/** Both empty, or the same person. */
const samePerson = (a: string, b: string) => (a === "" && b === "") || same(a, b);

interface Choice {
  /** The salesperson ("" while an unassigned lead has nobody chosen). */
  userId: string;
  /** The BDC agent ("" for none). */
  bdc: string;
}

const choiceOf = (lead: LeadDetail): Choice => ({ userId: lead.assignedUserId ?? "", bdc: lead.bdcUserId ?? "" });

interface Refusal {
  title: string;
  line?: string | undefined;
  stale?: boolean | undefined;
  final?: boolean | undefined;
}

export interface AssignLeadDialogProps {
  /** The lead as it was when the dialog opened (its version and who had it). */
  lead: LeadDetail;
  storeName: string;
  onClose: () => void;
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * Assign or reassign a lead (design 5.2 screen 3; `lead.assign` at the lead's store): the salesperson and the BDC agent, from the
 * people who can be given leads at the lead's store (the current person shown even when no longer listed). Both are always sent: the
 * server sets the BDC agent to what it is sent, so a form that sent the salesperson alone would remove the agent. A form left as it
 * opened sends nothing. Before saving it says the open opportunity and open tasks follow. Someone else's change since the dialog opened
 * is said, with Reload; after it, whatever the person did not change here shows (and is sent) as it is now.
 */
export function AssignLeadDialog({ lead: opened, storeName, onClose, returnFocusTo }: AssignLeadDialogProps) {
  const { me } = useCrmArea();
  const assign = useAssignLead();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const formId = useId();
  const storeId = opened.rooftopId;
  const people = useAssignablePeople(storeId);
  const [lead, setLead] = useState(opened);
  const [baseline, setBaseline] = useState<Choice>(() => choiceOf(opened));
  const [values, setValues] = useState<Choice>(baseline);
  // What the form holds now, for the Reload merge after its read (final review B Minor 5: a choice made while it reads is kept).
  const valuesRef = useRef(values);
  useEffect(() => {
    valuesRef.current = values;
  }, [values]);
  const [errors, setErrors] = useState<Partial<Record<keyof Choice, string>>>({});
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [reloading, setReloading] = useState(false);
  // After a Reload: the people someone else chose in a field the person changed too (theirs stays; a line names the colleague's).
  const [changedToo, setChangedToo] = useState<{ userId?: string | undefined; bdc?: string | undefined }>({});
  const userRef = useRef<HTMLSelectElement>(null);
  const bdcRef = useRef<HTMLSelectElement>(null);
  const listed = people.data ?? [];
  const nameOf = (id: string) => listed.find((p) => same(p.userId, id))?.displayName;

  const reload = () =>
    runOnce(async () => {
      setReloading(true);
      try {
        const fresh = await readLead(opened.id);
        queryClient.setQueryData(crmKeys.lead(opened.id), fresh);
        void queryClient.invalidateQueries({ queryKey: crmKeys.customer(opened.customerId) });
        // What the person did not change here follows the lead as it is now (someone else's choice is kept, never reverted).
        const now = choiceOf(fresh);
        const typed = valuesRef.current;
        setValues({
          userId: samePerson(typed.userId, baseline.userId) ? now.userId : typed.userId,
          bdc: samePerson(typed.bdc, baseline.bdc) ? now.bdc : typed.bdc,
        });
        // m1: a field both people changed keeps the person's own choice; the line under it names the colleague's.
        const both = (key: keyof Choice) => !samePerson(typed[key], baseline[key]) && !samePerson(now[key], baseline[key]) && !samePerson(typed[key], now[key]);
        const nameNow = (id: string, sent: string | null) => (id === "" ? words.noBdc : (nameOf(id) ?? sent ?? leadWords.nameUnavailable));
        setChangedToo({
          userId: both("userId") ? nameNow(now.userId, fresh.assignedUserDisplayName) : undefined,
          bdc: both("bdc") ? nameNow(now.bdc, null) : undefined,
        });
        setBaseline(now);
        setLead(fresh);
        setRefusal(canAssignFrom(fresh.status) ? undefined : { title: words.cannotNow(leadWords.statusName[fresh.status]), final: true });
      } catch (error) {
        setRefusal({ title: leadWords.notSaved, line: crmErrorMessage(error), stale: true });
      } finally {
        setReloading(false);
      }
    });

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      if (values.userId === "") {
        setErrors({ userId: words.chooseSomeone });
        userRef.current?.focus();
        return;
      }
      setErrors({});
      setRefusal(undefined);
      if (samePerson(values.userId, baseline.userId) && samePerson(values.bdc, baseline.bdc)) {
        onClose();
        return;
      }
      try {
        const answer = await assign.mutateAsync({ lead, userId: values.userId, bdcUserId: values.bdc === "" ? null : values.bdc });
        assign.reset();
        const name = nameOf(values.userId) ?? leadWords.nameUnavailable;
        toast.show(answer.opportunityMoved ? leadWords.assignedWithOpportunity(name) : leadWords.assigned(name));
        onClose();
      } catch (error) {
        assign.reset();
        if (isSessionEnded(error)) return;
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          setRefusal({ title: error instanceof ApiError && error.status === 428 ? error.message : leadWords.stale, line: leadWords.staleNext, stale: true });
          return;
        }
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined) {
          const found: Partial<Record<keyof Choice, string>> = {};
          if ("userId" in error.fieldErrors) {
            const name = nameOf(values.userId);
            found.userId = name === undefined ? words.someoneGone(storeName) : words.personGone(name, storeName);
          }
          if ("bdcUserId" in error.fieldErrors) found.bdc = words.bdcGone(storeName);
          if (Object.keys(found).length > 0) {
            setErrors(found);
            void queryClient.invalidateQueries({ queryKey: crmKeys.people(storeId) });
            (found.userId !== undefined ? userRef : bdcRef).current?.focus();
            return;
          }
        }
        if (isUnclearOutcome(error)) {
          const answered = await again.record(crmKeys.lead(opened.id));
          setRefusal({ title: leadWords.unclear.assign, line: answered ? leadWords.unclear.next : leadWords.unclear.notRead });
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        if (error instanceof ApiError && error.status === 404) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.lead(opened.id) });
          setRefusal({ title: leadWords.gone, final: true });
        } else setRefusal({ title: leadWords.notSaved, line: crmErrorMessage(error) });
      }
    });
  };

  const saving = assign.isPending || again.reading;
  const busy = saving || reloading;
  const final = refusal?.final === true;
  const currentUser =
    lead.assignedUserId === null ? undefined : { id: lead.assignedUserId, name: lead.assignedUserDisplayName ?? leadWords.nameUnavailable };
  const currentBdc = lead.bdcUserId === null ? undefined : { id: lead.bdcUserId, name: nameOf(lead.bdcUserId) ?? words.currentBdc };
  return (
    <Dialog
      title={words.title}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.cancel}
          </Button>
          {!final && (
            <Button variant="primary" type="submit" form={formId} busy={saving}>
              {words.save}
            </Button>
          )}
        </>
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        {refusal !== undefined && (
          <Banner tone={final ? "warn" : "bad"} title={refusal.title} action={refusal.stale === true ? { label: leadWords.reload, onClick: () => void reload() } : undefined}>
            {refusal.line !== undefined && <p>{refusal.line}</p>}
          </Banner>
        )}
        {people.data === undefined ? (
          people.isError && !people.isFetching ? (
            <ErrorState title={words.peopleFailed(storeName)} detail={crmErrorMessage(people.error)} onRetry={() => void people.refetch()} headingLevel={3} />
          ) : (
            <Spinner label={words.loadingPeople(storeName)} showLabel />
          )
        ) : (
          !final && (
            <>
              <Field
                label={words.salesperson}
                error={errors.userId}
                help={changedToo.userId === undefined ? undefined : words.changedToo(changedToo.userId)}
                required
              >
                <PersonPicker
                  ref={userRef}
                  people={pickerPeople(listed)}
                  youId={me.userId}
                  noneLabel={currentUser === undefined ? words.choose : undefined}
                  current={currentUser}
                  value={values.userId}
                  onChange={(event) => {
                    const userId = event.target.value;
                    setValues((v) => ({ ...v, userId }));
                  }}
                />
              </Field>
              <Field label={words.bdc} error={errors.bdc} help={changedToo.bdc === undefined ? undefined : words.changedToo(changedToo.bdc)}>
                <PersonPicker
                  ref={bdcRef}
                  people={pickerPeople(listed)}
                  youId={me.userId}
                  noneLabel={words.noBdc}
                  current={currentBdc}
                  value={values.bdc}
                  onChange={(event) => {
                    const bdc = event.target.value;
                    setValues((v) => ({ ...v, bdc }));
                  }}
                />
              </Field>
              <p className={styles.line}>{words.cascade}</p>
            </>
          )
        )}
      </form>
    </Dialog>
  );
}
