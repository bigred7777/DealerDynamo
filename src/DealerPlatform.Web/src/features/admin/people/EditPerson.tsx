import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import { isSessionEnded } from "../../../api/queryClient";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Field, TextInput, useToast, type Tone } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { isAdminAreaLeft } from "../area/adminKeys";
import { AdministratorBox } from "./InvitePersonPage";
import { shownName, type Person } from "./peopleModel";
import { administratorWords, editWords, inviteWords, refusalWords, roleWords } from "./peopleWords";
import { leftPageToast, refusalKind, useUpdatePerson, type UpdatedPerson, type WriteOutcome } from "./peopleWrites";
import { nameProblem, serverTrim } from "./personRules";
import { administratorLock } from "./personView";
import styles from "./PersonPage.module.css";
import { RoleAssignments } from "./RoleAssignments";
import { assignmentsBody, assignmentsOf, hasAnyRole, sameAssignments, type Assignments, type PeopleOptions } from "./roles";

export interface EditPersonProps {
  person: Person;
  /** Everyone listed, for the only-administrator rule. */
  rows: readonly Person[];
  options: PeopleOptions;
  onCancel: () => void;
  /** Saved (or nothing to save): the page closes the form and shows this. */
  onSaved: (tone: Tone, title: string) => void;
}

interface Snapshot {
  displayName: string;
  administrator: boolean;
  roles: Assignments;
}

const snapshotOf = (person: Person, options: PeopleOptions): Snapshot => ({
  displayName: person.displayName,
  administrator: person.isAdministrator,
  roles: assignmentsOf(person.stores, options),
});
const sameSnapshot = (a: Snapshot, b: Snapshot) =>
  a.displayName === b.displayName && a.administrator === b.administrator && sameAssignments(a.roles, b.roles);

type FieldName = "displayName" | "assignments";

interface Problem {
  id: number;
  title: string;
  lines: string[];
  focus: boolean;
}

/**
 * Editing a person in place (U9): name, Administrator and roles per store, in any state; the address is shown but cannot change. The form
 * starts from the person as they were when it opened (pinned). If the page's read shows them changed since (another administrator), Save is
 * held back until Reload, which starts again from what is saved now and drops what was typed. Nothing changed: nothing is sent. Saved: for an
 * Active person whose access changed, the notice says it applies within a minute (the permission cache). Refusals stay in the form.
 */
export function EditPerson({ person, rows, options, onCancel, onSaved }: EditPersonProps) {
  const toast = useToast();
  const runOnce = useSingleFlight();
  const update = useUpdatePerson();
  const live = snapshotOf(person, options);
  const [pinned, setPinned] = useState<Snapshot>(live);
  const [name, setName] = useState(live.displayName);
  const [administrator, setAdministrator] = useState(live.administrator);
  const [roles, setRoles] = useState<Assignments>(live.roles);
  const [errors, setErrors] = useState<Partial<Record<FieldName, string | undefined>>>({});
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const [staleFocus, setStaleFocus] = useState(0);
  const [saving, setSaving] = useState(false);
  const headingId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const nameRef = useRef<HTMLInputElement>(null);
  const rolesRef = useRef<HTMLInputElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const staleRef = useRef<HTMLDivElement>(null);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    headingRef.current?.focus();
    return () => {
      mounted.current = false;
    };
  }, []);
  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);
  const stale = !sameSnapshot(live, pinned);
  useEffect(() => {
    if (staleFocus > 0 && stale) staleRef.current?.focus();
  }, [staleFocus, stale]);

  const shownNow = shownName(person);
  const lock = administratorLock(person, rows);
  const show = (title: string, lines: string[], focus = true) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, title, lines, focus }));
  };

  const refused = (outcome: Extract<WriteOutcome<UpdatedPerson>, { ok: false }>) => {
    const { error } = outcome;
    switch (refusalKind(error)) {
      case "fields": {
        const next: Partial<Record<FieldName, string | undefined>> = {};
        const other: string[] = [];
        for (const [key, messages] of Object.entries(error.fieldErrors ?? {})) {
          const field = (["displayName", "assignments"] as const).find((f) => f.toLowerCase() === key.toLowerCase());
          if (field === undefined) other.push(messages.join(" "));
          else next[field] = messages.join(" ");
        }
        setErrors(next);
        const first = next.displayName !== undefined ? nameRef : next.assignments !== undefined ? rolesRef : undefined;
        show(editWords.notSaved, [...other, inviteWords.correctFields], first === undefined);
        first?.current?.focus();
        return;
      }
      case "cannotChangeYourself":
        show(editWords.notSaved, [administratorWords.notYourOwn]);
        return;
      case "lastAdministrator":
        show(editWords.notSaved, [refusalWords.lastAdministrator]);
        return;
      case "forbidden":
        show(editWords.notSaved, [refusalWords.forbidden]);
        return;
      case "notFound":
        show(editWords.notSaved, [refusalWords.gone]);
        return;
      case "busy":
        show(editWords.notSaved, [refusalWords.busy]);
        return;
      case "unconfirmed":
        show(refusalWords.unconfirmed, []);
        return;
      default:
        show(editWords.notSaved, [inviteWords.otherwise]);
    }
  };

  const onSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      if (stale) {
        // Nothing is sent until Reload, a separate deliberate action.
        setStaleFocus((n) => n + 1);
        return;
      }
      const found = {
        displayName: nameProblem(name),
        assignments: administrator || hasAnyRole(roles) ? undefined : roleWords.nothingAssigned,
      };
      setErrors(found);
      setProblem(undefined);
      if (found.displayName !== undefined) {
        nameRef.current?.focus();
        return;
      }
      if (found.assignments !== undefined) {
        rolesRef.current?.focus();
        return;
      }
      const wanted: Snapshot = { displayName: serverTrim(name), administrator, roles };
      if (sameSnapshot(wanted, pinned)) {
        onSaved("info", editWords.nothingChanged);
        return;
      }
      const accessChanged = wanted.administrator !== pinned.administrator || !sameAssignments(wanted.roles, pinned.roles);
      const newName = shownName({ displayName: wanted.displayName, email: person.email });
      const savedText = person.state === "Active" && accessChanged ? editWords.savedAccess(newName) : editWords.saved;
      setSaving(true);
      let outcome: WriteOutcome<UpdatedPerson>;
      try {
        outcome = await update.mutateAsync({
          id: person.id,
          body: { displayName: name, administrator, assignments: assignmentsBody(roles, options) },
        });
      } catch (error) {
        if (isSessionEnded(error) || isAdminAreaLeft(error)) return;
        if (!mounted.current) {
          const left = leftPageToast(undefined, shownNow, savedText, false);
          toast.show(left.text, { tone: left.tone });
        } else show(refusalWords.unconfirmed, []);
        return;
      } finally {
        if (mounted.current) setSaving(false);
      }
      if (!mounted.current) {
        const left = leftPageToast(outcome, shownNow, savedText, false);
        toast.show(left.text, { tone: left.tone });
        return;
      }
      if (outcome.ok) onSaved("good", savedText);
      else refused(outcome);
    });
  };

  const reload = () => {
    setPinned(live);
    setName(live.displayName);
    setAdministrator(live.administrator);
    setRoles(live.roles);
    setErrors({});
    setProblem(undefined);
    headingRef.current?.focus();
  };

  const busy = saving || update.isPending;
  return (
    <section className={styles.card} aria-labelledby={headingId}>
      <h2 id={headingId} ref={headingRef} tabIndex={-1} className={styles.heading}>
        {editWords.heading(shownName({ displayName: pinned.displayName, email: person.email }))}
      </h2>
      {/* Always present, so a change behind the form is announced once when it appears. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden}>
        {stale ? editWords.changedTitle(shownNow) : ""}
      </span>
      {stale && (
        <div ref={staleRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner tone="warn" live={false} title={editWords.changedTitle(shownNow)} action={{ label: editWords.reload, onClick: reload }}>
            <p className={styles.line}>{editWords.changedLine}</p>
          </Banner>
        </div>
      )}
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner key={problem.id} tone="bad" title={problem.title}>
            {problem.lines.length === 0
              ? undefined
              : problem.lines.map((line, index) => (
                  <p key={`${String(index)}-${line}`} className={styles.line}>
                    {line}
                  </p>
                ))}
          </Banner>
        </div>
      )}
      <form noValidate aria-labelledby={headingId} className={styles.form} onSubmit={onSubmit}>
        <p className={styles.note}>{editWords.emailLine(person.email)}</p>
        <Field label={inviteWords.nameLabel} help={inviteWords.nameHelp} error={errors.displayName} required>
          <TextInput
            ref={nameRef}
            value={name}
            autoComplete="off"
            onChange={(event) => {
              setName(event.target.value);
            }}
          />
        </Field>
        <AdministratorBox
          checked={administrator}
          onChange={setAdministrator}
          lockedBecause={lock !== undefined && administrator ? lock : undefined}
        />
        <RoleAssignments
          options={options}
          value={roles}
          onChange={setRoles}
          administrator={administrator}
          error={errors.assignments}
          firstRef={rolesRef}
        />
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy}>
            {editWords.save}
          </Button>
          <Button variant="secondary" disabled={busy} onClick={onCancel}>
            {editWords.cancel}
          </Button>
        </div>
      </form>
    </section>
  );
}
