import { useEffect, useRef, useState } from "react";
import { useLocation, useNavigate } from "react-router";
import { isSessionEnded } from "../../../api/queryClient";
import { navigationFocusAttribute } from "../../../app/ConsoleFrame";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button } from "../../../ui";
import { useAdminArea } from "../area/AdminAreaContext";
import { isAdminAreaLeft } from "../area/adminKeys";
import { shownName, type Person } from "./peopleModel";
import { readPeopleNotice, type PeopleNoticeState } from "./peopleNoticeState";
import { listNoticeWords, refusalWords, tooManyLine } from "./peopleWords";
import { refusalKind, usePersonAction } from "./peopleWrites";
import styles from "./PeoplePage.module.css";

/** What the notice says now. */
type Shown = { kind: "invited" } | { kind: "notSent"; lines: string[]; canSend: boolean } | { kind: "sent" };

/**
 * On the People list right after an invitation (router state from the invite page, read once and then cleared, so a reload does not show
 * it again): the person is invited, or the email could not be sent, with "Send again" (`POST .../invitation`), whose outcome replaces the
 * notice's words in place. The person is named from the list (`rows`), never from the state. It takes focus when it appears (the person
 * pressed Send invitation on the page before) and after Send again. Not under view-as (U11): there it reads nothing and offers nothing.
 */
export function PeopleNotice({ rows }: { rows: readonly Person[] }) {
  // Only a dealership administrator invites, so only they get the notice; staff viewing as the dealer read no notice state at all.
  return useAdminArea().canManagePeople ? <InvitationNotice rows={rows} /> : null;
}

function InvitationNotice({ rows }: { rows: readonly Person[] }) {
  const location = useLocation();
  const navigate = useNavigate();
  const [notice] = useState<PeopleNoticeState | undefined>(() => readPeopleNotice(location.state));
  const [shown, setShown] = useState<Shown | undefined>(() =>
    notice === undefined
      ? undefined
      : notice.peopleNotice === "invited"
        ? { kind: "invited" }
        : { kind: "notSent", lines: [listNoticeWords.notSentLine], canSend: true },
  );
  const [focusId, setFocusId] = useState(1);
  const ref = useRef<HTMLDivElement>(null);
  const runOnce = useSingleFlight();
  const send = usePersonAction();

  const present = readPeopleNotice(location.state) !== undefined;
  useEffect(() => {
    if (present) {
      void navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace: true, state: null });
    }
  }, [present, location.pathname, location.search, location.hash, navigate]);
  useEffect(() => {
    if (shown !== undefined) ref.current?.focus();
    // Once when it appears, then after each outcome of Send again.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [focusId]);

  if (notice === undefined || shown === undefined) return null;
  const person = rows.find((p) => p.id.toLowerCase() === notice.personId.toLowerCase());
  const name = person === undefined ? listNoticeWords.someone : shownName(person);

  const sendAgain = () =>
    void runOnce(async () => {
      const after = (next: Shown) => {
        setShown(next);
        setFocusId((n) => n + 1);
      };
      try {
        const outcome = await send.mutateAsync({ id: notice.personId, action: "invitation" });
        if (outcome.ok) {
          after({ kind: "sent" });
          return;
        }
        const kind = refusalKind(outcome.error);
        if (kind === "emailFailed") after({ kind: "notSent", lines: [listNoticeWords.failedAgain], canSend: true });
        else if (kind === "rateLimited")
          after({ kind: "notSent", lines: [refusalWords.notSentAgain, tooManyLine(outcome.retryAfterSeconds)], canSend: true });
        else if (kind === "notInvitable") after({ kind: "notSent", lines: [listNoticeWords.alreadyJoined(name)], canSend: false });
        else if (kind === "notFound") after({ kind: "notSent", lines: [listNoticeWords.gone], canSend: false });
        else if (kind === "busy") after({ kind: "notSent", lines: [refusalWords.busy], canSend: true });
        else if (kind === "forbidden") after({ kind: "notSent", lines: [refusalWords.forbidden], canSend: false });
        else after({ kind: "notSent", lines: [refusalWords.unconfirmed], canSend: true });
      } catch (error) {
        if (isSessionEnded(error) || isAdminAreaLeft(error)) return;
        after({ kind: "notSent", lines: [refusalWords.unconfirmed], canSend: true });
      }
    });

  return (
    <div ref={ref} tabIndex={-1} className={styles.notice} {...{ [navigationFocusAttribute]: "" }}>
      {shown.kind === "invited" && <Banner tone="good" title={listNoticeWords.invited(name)} />}
      {shown.kind === "sent" && <Banner tone="good" title={listNoticeWords.sent(name)} />}
      {shown.kind === "notSent" && (
        <Banner key={focusId} tone="warn" title={listNoticeWords.notSent(name)}>
          {shown.lines.map((line, index) => (
            <p key={`${String(index)}-${line}`} className={styles.note}>
              {line}
            </p>
          ))}
          {shown.canSend && (
            <Button variant="secondary" busy={send.isPending} onClick={sendAgain}>
              {listNoticeWords.sendAgain}
            </Button>
          )}
        </Banner>
      )}
    </div>
  );
}
