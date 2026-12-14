import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import { Link, useNavigate } from "react-router";
import { isSessionEnded } from "../../../api/queryClient";
import { usePageTitle } from "../../../app/usePageTitle";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Checkbox, Field, PageHeader, Spinner, TextInput, useToast } from "../../../ui";
import { useAdminArea } from "../area/AdminAreaContext";
import { isAdminAreaLeft } from "../area/adminKeys";
import { useAdminAreaPaths } from "../area/useAdminAreaPaths";
import { ReadFailed } from "../ReadFailed";
import { shownName } from "./peopleModel";
import { peopleNoticeState } from "./peopleNoticeState";
import { administratorWords, inviteLeftWords, inviteWords, openPersonPage, roleWords, tooManyLine, unconfirmedInvite } from "./peopleWords";
import { refusalKind, useInvitePerson, type WriteOutcome, type InvitedPerson } from "./peopleWrites";
import { emailProblem, nameProblem, serverTrim } from "./personRules";
import styles from "./PersonPage.module.css";
import { RoleAssignments } from "./RoleAssignments";
import { assignmentsBody, hasAnyRole, type Assignments, type PeopleOptions } from "./roles";
import { usePeopleList, usePeopleOptions } from "./usePeople";

type FieldName = "displayName" | "email" | "assignments";
type FieldErrors = Partial<Record<FieldName, string | undefined>>;

/** A refusal shown above the form. `id` remounts the banner, so the same words are announced again. */
interface Problem {
  id: number;
  title: string;
  lines: string[];
  /** The person who already has the address: a link to their page. */
  existingId?: string | undefined;
  focus: boolean;
}

/**
 * "Invite a person" (`/admin/people/invite`, U4): name, address, Administrator and roles per store, checked with the server's own rules
 * before sending. On success the People list opens with a notice naming the person (router state: the id and the notice only), or, when
 * the email could not be sent, the notice with "Send again". A refusal keeps everything typed: field errors on their fields (focus to the
 * first), anything else in a banner that takes focus. An address already in use links to that person. No answer at all: nothing is
 * retried; pressing Send invitation again is safe, since the address is then refused as in use with a link to the person.
 *
 * Sent once: the button is busy while it is under way and a second submit (Enter) is ignored. If the page is left before the answer, the
 * outcome comes as a toast and nothing navigates. While staff view as the dealer there is no form and nothing is read (U11).
 */
export function InvitePersonPage() {
  usePageTitle(inviteWords.title);
  const area = useAdminArea();
  const areaPaths = useAdminAreaPaths();
  return (
    <div className={styles.page}>
      <PageHeader title={inviteWords.title} breadcrumb={[{ label: "People", to: areaPaths.people }, { label: inviteWords.title }]} />
      {area.canManagePeople ? <InviteForm /> : <p className={styles.note}>{inviteWords.viewAsNote}</p>}
    </div>
  );
}

function InviteForm() {
  const area = useAdminArea();
  const options = usePeopleOptions(area.mode);
  if (options.data === undefined) {
    if (options.isError) return <ReadFailed title={inviteWords.loadFailed} error={options.error} onRetry={() => void options.refetch()} />;
    return <Spinner label={inviteWords.loading} showLabel />;
  }
  return <InviteFormFields options={options.data} />;
}

function InviteFormFields({ options }: { options: PeopleOptions }) {
  const area = useAdminArea();
  const areaPaths = useAdminAreaPaths();
  const navigate = useNavigate();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const invite = useInvitePerson();
  const [name, setName] = useState("");
  const [email, setEmail] = useState("");
  const [administrator, setAdministrator] = useState(false);
  const [roles, setRoles] = useState<Assignments>({});
  const [errors, setErrors] = useState<FieldErrors>({});
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const [sending, setSending] = useState(false);
  const nameRef = useRef<HTMLInputElement>(null);
  const emailRef = useRef<HTMLInputElement>(null);
  const rolesRef = useRef<HTMLInputElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);
  // The existing person's name for the link, read only once an address was refused as in use.
  const list = usePeopleList(area.mode, problem?.existingId !== undefined);
  const existing =
    problem?.existingId === undefined ? undefined : list.data?.find((p) => p.id.toLowerCase() === problem.existingId?.toLowerCase());

  const focusField = (field: FieldName) => {
    (field === "displayName" ? nameRef : field === "email" ? emailRef : rolesRef).current?.focus();
  };
  const show = (next: Omit<Problem, "id">) => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1 }));
  };
  const order: FieldName[] = ["displayName", "email", "assignments"];

  const refused = (outcome: Extract<WriteOutcome<InvitedPerson>, { ok: false }>, who: string) => {
    const { error } = outcome;
    switch (refusalKind(error)) {
      case "fields": {
        const fields = error.fieldErrors ?? {};
        const next: FieldErrors = {};
        const other: string[] = [];
        for (const [key, messages] of Object.entries(fields)) {
          const field = order.find((f) => f.toLowerCase() === key.toLowerCase());
          if (field === undefined) other.push(messages.join(" "));
          else next[field] = messages.join(" ");
        }
        setErrors(next);
        const first = order.find((f) => next[f] !== undefined);
        show({ title: inviteWords.notSent, lines: [...other, inviteWords.correctFields], focus: first === undefined });
        if (first !== undefined) focusField(first);
        return;
      }
      case "addressInUse":
        setErrors({ email: inviteWords.addressInUse });
        show({ title: inviteWords.addressInUse, lines: [inviteWords.nothingSent], existingId: outcome.personId, focus: true });
        return;
      case "rateLimited":
        show({ title: inviteWords.tooMany, lines: [tooManyLine(outcome.retryAfterSeconds), inviteWords.tooManyNothing], focus: true });
        return;
      case "forbidden":
        show({ title: inviteWords.notSent, lines: [inviteWords.forbidden], focus: true });
        return;
      case "busy":
        show({ title: inviteWords.notSent, lines: [inviteWords.busy], focus: true });
        return;
      case "unconfirmed":
        show({ title: unconfirmedInvite(who), lines: [inviteWords.unconfirmedLine], focus: true });
        return;
      default:
        show({ title: inviteWords.notSent, lines: [inviteWords.otherwise], focus: true });
    }
  };

  const onSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      const found: FieldErrors = {
        displayName: nameProblem(name),
        email: emailProblem(email),
        assignments: administrator || hasAnyRole(roles) ? undefined : roleWords.nothingAssigned,
      };
      const first = order.find((f) => found[f] !== undefined);
      setErrors(found);
      if (first !== undefined) {
        setProblem(undefined);
        focusField(first);
        return;
      }
      setProblem(undefined);
      const who = shownName({ displayName: serverTrim(name), email: serverTrim(email) });
      setSending(true);
      let outcome: WriteOutcome<InvitedPerson>;
      try {
        outcome = await invite.mutateAsync({ email, displayName: name, administrator, assignments: assignmentsBody(roles, options) });
      } catch (error) {
        if (isSessionEnded(error) || isAdminAreaLeft(error)) return;
        // No answer: the person may or may not be invited now.
        if (!mounted.current) toast.show(inviteLeftWords.unconfirmed(who), { tone: "bad" });
        else show({ title: unconfirmedInvite(who), lines: [inviteWords.unconfirmedLine], focus: true });
        return;
      } finally {
        if (mounted.current) setSending(false);
      }
      if (outcome.ok) {
        const sent = outcome.data.invitationSent;
        if (!mounted.current) {
          toast.show(sent ? inviteLeftWords.invited(who) : inviteLeftWords.notSent(who), sent ? {} : { tone: "warn" });
          return;
        }
        await navigate(areaPaths.people, { state: peopleNoticeState(sent ? "invited" : "invitedNotSent", outcome.data.person.id) });
        return;
      }
      if (!mounted.current) {
        // A server error may have come after the person was created: only a refusal (4xx) says they were not invited.
        const unconfirmed = outcome.error.status >= 500;
        toast.show(unconfirmed ? inviteLeftWords.unconfirmed(who) : inviteLeftWords.refused(who), { tone: "bad" });
        return;
      }
      refused(outcome, who);
    });
  };

  const busy = sending || invite.isPending;
  return (
    <>
      <p className={styles.note}>{inviteWords.intro}</p>
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner key={problem.id} tone="bad" title={problem.title}>
            {problem.lines.map((line, index) => (
              <p key={`${String(index)}-${line}`} className={styles.line}>
                {line}
              </p>
            ))}
            {problem.existingId !== undefined && (
              <p className={styles.line}>
                <Link to={areaPaths.person(problem.existingId)}>
                  {openPersonPage(existing === undefined ? undefined : shownName(existing))}
                </Link>
              </p>
            )}
          </Banner>
        </div>
      )}
      <form noValidate aria-label={inviteWords.title} className={styles.form} onSubmit={onSubmit}>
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
        <Field label={inviteWords.emailLabel} help={inviteWords.emailHelp} error={errors.email} required>
          <TextInput
            ref={emailRef}
            type="email"
            value={email}
            autoComplete="off"
            spellCheck={false}
            onChange={(event) => {
              setEmail(event.target.value);
            }}
          />
        </Field>
        <AdministratorBox checked={administrator} onChange={setAdministrator} />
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
            {inviteWords.submit}
          </Button>
          <Link to={areaPaths.people} className={styles.cancel}>
            {inviteWords.cancel}
          </Link>
        </div>
      </form>
    </>
  );
}

export interface AdministratorBoxProps {
  checked: boolean;
  onChange: (checked: boolean) => void;
  /** Why it cannot be changed here (the box is then disabled and the reason is its description). */
  lockedBecause?: string | undefined;
}

/** The Administrator box (U2): Group Admin at every store. Its help, or the reason it cannot be switched off, describes it. */
export function AdministratorBox({ checked, onChange, lockedBecause }: AdministratorBoxProps) {
  const helpId = useId();
  return (
    <div className={styles.administrator}>
      <Checkbox
        label={administratorWords.label}
        checked={checked}
        disabled={lockedBecause !== undefined}
        aria-describedby={helpId}
        onChange={(event) => {
          onChange(event.target.checked);
        }}
      />
      <p id={helpId} className={styles.help}>
        {lockedBecause ?? administratorWords.help}
      </p>
    </div>
  );
}
