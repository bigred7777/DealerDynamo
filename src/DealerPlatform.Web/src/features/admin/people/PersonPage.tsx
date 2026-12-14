import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { Link, useParams } from "react-router";
import { isSessionEnded } from "../../../api/queryClient";
import { systemNow } from "../../../app/clock";
import { usePageTitle } from "../../../app/usePageTitle";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Dialog, PageHeader, Pill, Spinner, useToast, type Tone } from "../../../ui";
import { useAdminArea } from "../area/AdminAreaContext";
import { isAdminAreaLeft } from "../area/adminKeys";
import { useAdminAreaPaths } from "../area/useAdminAreaPaths";
import { ReadFailed } from "../ReadFailed";
import { EditPerson } from "./EditPerson";
import { shownName, type Person } from "./peopleModel";
import { statusWords } from "./personView";
import { confirmWords, doneWords, inviteWords, personWords, refusalWords, resetTooManyLine, tooManyLine } from "./peopleWords";
import {
  leftPageToast,
  refusalKind,
  usePersonAction,
  type PersonAction,
  type PersonActionData,
  type WriteOutcome,
} from "./peopleWrites";
import styles from "./PersonPage.module.css";
import { RoleSummary } from "./RoleSummary";
import type { PeopleOptions } from "./roles";
import { peopleListKey, usePeopleList, usePeopleOptions } from "./usePeople";

export interface PersonPageProps {
  /** The clock for telling a running invitation from an ended one. Tests pass a fixed one; the app leaves it out. */
  now?: () => Date;
}

/**
 * One person (`/admin/people/{id}`, and `/view-as/:tenantId/people/{id}` for staff, read-only): their state, address, Administrator and
 * roles per store, and the actions their state allows (U6, U7, U9). There is no read of one person: the page reads the list and the options
 * and finds the id in the list; an id that is not there is "Person not found". An Active colleague (not yourself) can have their two-factor
 * reset (account recovery R4), after a confirmation; not offered for an invitation, a deactivated person or yourself. Every action stays on the page and ends with a notice that
 * takes focus; the list is read again after each. Guards (U8) are explained before the click where the page knows (no Deactivate on
 * yourself; your own Administrator box, and the only active administrator's, cannot be switched off) and after it when the server refuses.
 */
export function PersonPage({ now = systemNow }: PersonPageProps) {
  const { userId = "" } = useParams();
  const area = useAdminArea();
  const areaPaths = useAdminAreaPaths();
  const list = usePeopleList(area.mode);
  const options = usePeopleOptions(area.mode);
  const person = list.data?.find((p) => p.id.toLowerCase() === userId.toLowerCase());
  const loaded = list.data !== undefined && options.data !== undefined;
  const title = person !== undefined ? shownName(person) : loaded ? personWords.notFoundTitle : personWords.pageTitle;
  usePageTitle(title);
  const header = <PageHeader title={title} breadcrumb={[{ label: personWords.people, to: areaPaths.people }, { label: title }]} />;

  if (list.data === undefined || options.data === undefined) {
    const failed = list.data === undefined && list.isError ? list : options.data === undefined && options.isError ? options : undefined;
    return (
      <div className={styles.page}>
        {header}
        {failed !== undefined ? (
          <ReadFailed title={personWords.loadFailed} error={failed.error} onRetry={() => void failed.refetch()} />
        ) : (
          <Spinner label={personWords.loading} showLabel />
        )}
      </div>
    );
  }
  if (person === undefined) {
    return (
      <div className={styles.page}>
        {header}
        <p className={styles.note}>{personWords.notFoundText}</p>
        <p className={styles.note}>
          <Link to={areaPaths.people}>{personWords.backToPeople}</Link>
        </p>
      </div>
    );
  }
  return (
    <div className={styles.page}>
      {header}
      {/* Keyed by the person: nothing of one person's page (a notice, an open form) carries over to another's. */}
      <PersonView key={person.id} person={person} rows={list.data} options={options.data} now={now()} />
    </div>
  );
}

/** A notice on the page: what an action or a save did, or why not. `id` remounts it, so the same words are announced again. */
interface Notice {
  id: number;
  tone: Tone;
  title: string;
  lines: string[];
}

/** What a person action that worked says: on the page (a notice), and in a toast if the page was left before it answered. */
interface Done {
  tone: "good" | "warn";
  title: string;
  lines: string[];
  left: string;
  leftTone: "neutral" | "warn";
}

/** An action whose words are one sentence, the same on the page and in a toast. */
const said = (title: string): Done => ({ tone: "good", title, lines: [], left: title, leftTone: "neutral" });

type ConfirmKind = "withdraw" | "deactivate" | "twoFactorReset";

interface PersonViewProps {
  person: Person;
  rows: readonly Person[];
  options: PeopleOptions;
  now: Date;
}

function PersonView({ person, rows, options, now }: PersonViewProps) {
  const area = useAdminArea();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const action = usePersonAction();
  const name = shownName(person);
  const [notice, setNotice] = useState<Notice | undefined>(undefined);
  const [editing, setEditing] = useState(false);
  const [confirm, setConfirm] = useState<ConfirmKind | undefined>(undefined);
  const noticeRef = useRef<HTMLDivElement>(null);
  const editRef = useRef<HTMLButtonElement>(null);
  const queryClient = useQueryClient();
  // Whether the open confirm dialog's action ran: then focus goes to the notice saying what it did; cancelled, back to the button that
  // opened the dialog (never to an older notice).
  const confirmRan = useRef(false);
  const openConfirm = (which: ConfirmKind) => {
    confirmRan.current = false;
    setConfirm(which);
  };
  const confirmFocus = () => (confirmRan.current ? noticeRef.current : null);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  useEffect(() => {
    if (notice !== undefined) noticeRef.current?.focus();
  }, [notice]);
  // Set when the form is cancelled: the Edit button that opened it is rendered again, then takes focus.
  const [refocusEdit, setRefocusEdit] = useState(0);
  useEffect(() => {
    if (refocusEdit > 0) editRef.current?.focus();
  }, [refocusEdit]);

  const show = (tone: Tone, title: string, lines: string[] = []) => {
    setNotice((previous) => ({ id: (previous?.id ?? 0) + 1, tone, title, lines }));
  };

  const refused = (outcome: Extract<WriteOutcome<PersonActionData>, { ok: false }>, which: PersonAction) => {
    const notDone = (line: string) => {
      show("bad", refusalWords.notDone, [line]);
    };
    switch (refusalKind(outcome.error)) {
      case "emailFailed":
        show("warn", refusalWords.emailFailed, [refusalWords.emailFailedLine]);
        return;
      case "rateLimited":
        if (which === "twoFactorReset") notDone(resetTooManyLine(outcome.retryAfterSeconds));
        else show("bad", refusalWords.notSentAgain, [tooManyLine(outcome.retryAfterSeconds)]);
        return;
      case "notInvitable":
        notDone(refusalWords.notInvitable(name));
        return;
      case "notJoined":
        notDone(which === "twoFactorReset" ? refusalWords.resetNotJoined(name) : refusalWords.notJoined(name));
        return;
      case "cannotChangeYourself":
        notDone(
          which === "deactivate"
            ? personWords.noDeactivateYourself
            : which === "twoFactorReset"
              ? refusalWords.resetYourself
              : refusalWords.forbidden,
        );
        return;
      case "lastAdministrator":
        notDone(refusalWords.lastAdministrator);
        return;
      case "forbidden":
        notDone(refusalWords.forbidden);
        return;
      case "notFound":
        notDone(refusalWords.gone);
        return;
      case "busy":
        notDone(refusalWords.busy);
        return;
      case "unconfirmed":
        show("bad", refusalWords.unconfirmed);
        return;
      default:
        notDone(inviteWords.otherwise);
    }
  };

  /**
   * The person as the list holds them once it has been read again after a write (undefined if they are no longer listed or the read
   * failed).
   */
  const reread = async (): Promise<Person | undefined> => {
    const key = peopleListKey(area);
    try {
      await queryClient.refetchQueries({ queryKey: key, type: "all" });
    } catch {
      return undefined;
    }
    // The key is the list's prefix (its parameters follow it): the one list under it.
    const lists = queryClient.getQueriesData<readonly Person[]>({ queryKey: key });
    return lists
      .flatMap(([, rows]) => rows ?? [])
      .find((p) => p.id.toLowerCase() === person.id.toLowerCase());
  };

  /**
   * Runs a write and says what it did. `done` gives the words for success from what the write answered and, when the words depend on
   * what the server found, the person as read again after it (Withdraw on someone who joined meanwhile deactivates them).
   */
  const act = (which: PersonAction, done: (data: PersonActionData, after: () => Promise<Person | undefined>) => Done | Promise<Done>) =>
    runOnce(async () => {
      if (confirm !== undefined) confirmRan.current = true;
      let outcome: WriteOutcome<PersonActionData>;
      try {
        outcome = await action.mutateAsync({ id: person.id, action: which });
      } catch (error) {
        if (isSessionEnded(error) || isAdminAreaLeft(error)) return;
        if (!mounted.current) {
          const left = leftPageToast(undefined, name, "", which === "invitation");
          toast.show(left.text, { tone: left.tone });
        } else show("bad", refusalWords.unconfirmed);
        return;
      } finally {
        if (mounted.current) setConfirm(undefined);
      }
      const words = outcome.ok ? await done(outcome.data, reread) : undefined;
      if (!mounted.current) {
        const left = leftPageToast(outcome, name, words?.left ?? "", which === "invitation", words?.leftTone);
        toast.show(left.text, { tone: left.tone });
        return;
      }
      if (!outcome.ok) refused(outcome, which);
      else if (words !== undefined) show(words.tone, words.title, words.lines);
    });

  /** Withdraw's words come from the person as read again: if they joined in the meantime, the server deactivated them instead. */
  const withdrawDone = (after: Person | undefined) =>
    after !== undefined && after.state === "Deactivated" && !after.invitationWithdrawn
      ? doneWords.joinedThenDeactivated(name)
      : doneWords.withdrawn(name);

  /** The reset stands either way; the words say whether the email telling them was sent. */
  const resetDone = (data: PersonActionData): Done =>
    data?.noticeSent === false
      ? {
          tone: "warn",
          title: doneWords.resetNotTold(name),
          lines: [doneWords.resetNotToldLine],
          left: doneWords.resetNotTold(name),
          leftTone: "warn",
        }
      : { tone: "good", title: doneWords.reset(name), lines: [doneWords.resetLine], left: doneWords.resetLeft(name), leftTone: "neutral" };

  const sendAgain = () =>
    void act("invitation", () => said(person.state === "Invited" ? doneWords.sentAgain(name) : doneWords.invitedAgain(name)));
  const busy = action.isPending;
  const withdrawn = person.state === "Deactivated" && person.invitationWithdrawn;
  const joinedAndDeactivated = person.state === "Deactivated" && !person.invitationWithdrawn;
  const openEdit = (
    <Button
      ref={editRef}
      variant="secondary"
      disabled={busy}
      onClick={() => {
        setNotice(undefined);
        setEditing(true);
      }}
    >
      {personWords.edit}
    </Button>
  );

  return (
    <>
      {(person.isYou || person.isAdministrator) && (
        <p className={styles.marks}>
          {person.isYou && <Pill tone="neutral">{personWords.you}</Pill>}
          {person.isAdministrator && <Pill tone="info">{personWords.administrator}</Pill>}
        </p>
      )}
      {notice !== undefined && (
        <div ref={noticeRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner key={notice.id} tone={notice.tone} title={notice.title}>
            {notice.lines.length === 0
              ? undefined
              : notice.lines.map((line, index) => (
                  <p key={`${String(index)}-${line}`} className={styles.line}>
                    {line}
                  </p>
                ))}
          </Banner>
        </div>
      )}
      <section className={styles.card} aria-label={name}>
        <dl className={styles.details}>
          <dt>{personWords.email}</dt>
          <dd>{person.email}</dd>
          <dt>{personWords.status}</dt>
          <dd>{statusWords(person, now)}</dd>
          <dt>{personWords.administrator}</dt>
          <dd>{person.isAdministrator ? personWords.yes : personWords.no}</dd>
          <dt>{personWords.roles}</dt>
          <dd>
            <RoleSummary person={person} options={options} />
          </dd>
        </dl>
        {!area.canManagePeople ? (
          <p className={styles.note}>{personWords.viewAsNote}</p>
        ) : (
          !editing && (
            <>
              <div className={styles.actions}>
                {person.state === "Invited" && (
                  <>
                    <Button variant="primary" busy={busy} onClick={sendAgain}>
                      {personWords.sendAgain}
                    </Button>
                    <Button
                      variant="secondary"
                      disabled={busy}
                      onClick={() => {
                        openConfirm("withdraw");
                      }}
                    >
                      {personWords.withdraw}
                    </Button>
                    {openEdit}
                  </>
                )}
                {person.state === "Active" && (
                  <>
                    {openEdit}
                    {!person.isYou && (
                      <>
                        <Button
                          variant="secondary"
                          disabled={busy}
                          onClick={() => {
                            openConfirm("twoFactorReset");
                          }}
                        >
                          {personWords.resetTwoFactor}
                        </Button>
                        <Button
                          variant="secondary"
                          disabled={busy}
                          onClick={() => {
                            openConfirm("deactivate");
                          }}
                        >
                          {personWords.deactivate}
                        </Button>
                      </>
                    )}
                  </>
                )}
                {joinedAndDeactivated && (
                  <>
                    <Button variant="primary" busy={busy} onClick={() => void act("reactivate", () => said(doneWords.reactivated(name)))}>
                      {personWords.reactivate}
                    </Button>
                    {openEdit}
                  </>
                )}
                {withdrawn && (
                  <>
                    <Button variant="primary" busy={busy} onClick={sendAgain}>
                      {personWords.inviteAgain}
                    </Button>
                    {openEdit}
                  </>
                )}
              </div>
              {person.state === "Active" && person.isYou && <p className={styles.note}>{personWords.noDeactivateYourself}</p>}
            </>
          )
        )}
      </section>
      {editing && area.canManagePeople && (
        <EditPerson
          person={person}
          rows={rows}
          options={options}
          onCancel={() => {
            setEditing(false);
            setRefocusEdit((n) => n + 1);
          }}
          onSaved={(tone, title) => {
            setEditing(false);
            show(tone, title);
          }}
        />
      )}
      {confirm === "withdraw" && (
        <Dialog
          title={confirmWords.withdrawTitle(name)}
          description={confirmWords.withdrawBody}
          busy={busy}
          returnFocusTo={confirmFocus}
          onClose={() => {
            setConfirm(undefined);
          }}
          footer={
            <>
              <Button
                variant="secondary"
                disabled={busy}
                onClick={() => {
                  setConfirm(undefined);
                }}
              >
                {confirmWords.withdrawKeep}
              </Button>
              <Button variant="danger" busy={busy} onClick={() => void act("deactivate", async (_data, after) => said(withdrawDone(await after())))}>
                {confirmWords.withdrawConfirm}
              </Button>
            </>
          }
        />
      )}
      {confirm === "deactivate" && (
        <Dialog
          title={confirmWords.deactivateTitle(name)}
          description={confirmWords.deactivateBody}
          busy={busy}
          returnFocusTo={confirmFocus}
          onClose={() => {
            setConfirm(undefined);
          }}
          footer={
            <>
              <Button
                variant="secondary"
                disabled={busy}
                onClick={() => {
                  setConfirm(undefined);
                }}
              >
                {confirmWords.deactivateKeep}
              </Button>
              <Button variant="danger" busy={busy} onClick={() => void act("deactivate", () => said(doneWords.deactivated(name)))}>
                {confirmWords.deactivateConfirm}
              </Button>
            </>
          }
        />
      )}
      {confirm === "twoFactorReset" && (
        <Dialog
          title={confirmWords.resetTitle(name)}
          description={confirmWords.resetBody}
          busy={busy}
          returnFocusTo={confirmFocus}
          onClose={() => {
            setConfirm(undefined);
          }}
          footer={
            <>
              <Button
                variant="secondary"
                disabled={busy}
                onClick={() => {
                  setConfirm(undefined);
                }}
              >
                {confirmWords.resetKeep}
              </Button>
              <Button variant="danger" busy={busy} onClick={() => void act("twoFactorReset", resetDone)}>
                {confirmWords.resetConfirm}
              </Button>
            </>
          }
        />
      )}
    </>
  );
}
