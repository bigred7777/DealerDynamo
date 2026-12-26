import { useId, useLayoutEffect, useRef, type FocusEvent, type ReactNode, type RefObject } from "react";
import { Banner, Button, ErrorState, Pill, Spinner, type Tone } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import type { UpQueueEntry } from "../crmTypes";
import { focusTarget, placeOf, type QueuePlace } from "./queueFocus";
import type { QueueChange, QueueChanges, QueueRefusal } from "./queueWrites";
import { isNamesOutage, type UpQueueQuery } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import { nextUp } from "./walkInRules";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.queue;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
const statusTone: Record<UpQueueEntry["status"], Tone> = { Available: "good", WithCustomer: "info", Away: "neutral" };

/** What the panel says about the last change: a plain line about the queue it answered, or a refusal. */
export type QueueNotice = { kind: "done"; text: string; queue: UpQueueEntry[] } | QueueRefusal;

export interface UpQueuePanelProps {
  storeId: string;
  query: UpQueueQuery;
  changes: QueueChanges;
  notice: QueueNotice | undefined;
  onChange: (change: QueueChange) => void;
  /** Asks before removing someone (the page holds the dialog, so it outlives the row). */
  onRemove: (member: UpQueueEntry) => void;
  /** The section, for where focus goes when the page's dialog closes. */
  panelRef: RefObject<HTMLElement | null>;
}

/**
 * The up queue (design 5.2): the store's queue in the server's order, each member with their number, name and status in words, who a
 * walk-in with nobody named would go to, the signed-in person's own actions (`lead.write`) and, for a manager (`lead.assign`), Move up,
 * Move down and Remove on each row.
 *
 * Focus is never left on the body: when the focused button goes (a move to an end, a row that left, a permission lost), the button that
 * took its place gets it (`queueFocus.ts`), and only if focus was there. One status region, always present, says what a change did.
 */
export function UpQueuePanel({ storeId, query, changes, notice, onChange, onRemove, panelRef }: UpQueuePanelProps) {
  const { me, can } = useCrmArea();
  const headingId = useId();
  const focused = useRef<QueuePlace | undefined>(undefined);
  const { running, busy, waits } = changes;

  // After every change on screen: focus that fell to the body because its button went is handed on.
  useLayoutEffect(() => {
    const panel = panelRef.current;
    if (panel === null || focused.current === undefined) return;
    const active = document.activeElement;
    if (active !== null && panel.contains(active)) {
      focused.current = placeOf(panel, active);
      return;
    }
    if (active !== null && active !== document.body) return;
    focusTarget(panel, focused.current)?.focus();
  });
  const onFocus = (event: FocusEvent<HTMLElement>) => {
    focused.current = placeOf(event.currentTarget, event.target);
  };
  const onBlur = (event: FocusEvent<HTMLElement>) => {
    // The window losing focus blurs the button too, but it stays the page's active element.
    if (document.activeElement !== event.target) focused.current = undefined;
  };

  const queue = query.data;
  const mine = queue?.find((m) => same(m.userId, me.userId));
  const next = queue && nextUp(queue);
  const works = can("lead.write", storeId);
  const manages = can("lead.assign", storeId);

  const pressed = (kind: QueueChange["kind"], userId?: string, direction?: "up" | "down") =>
    running?.kind === kind && (!("userId" in running) || running.userId === userId) && (running.kind !== "move" || running.direction === direction);
  const own = (kind: "join" | "leave" | "away" | "back", control: "membership" | "presence") => (
    <Button
      variant={kind === "join" ? "primary" : "secondary"}
      data-control={control}
      busy={pressed(kind)}
      aria-disabled={waits ? true : undefined}
      onClick={() => {
        onChange({ kind });
      }}
    >
      {words[kind]}
    </Button>
  );

  const move = (member: UpQueueEntry, direction: "up" | "down", passing: UpQueueEntry | undefined) =>
    passing !== undefined && (
      <Button
        variant="secondary"
        data-control={direction}
        aria-label={words.of(words[direction], member.displayName)}
        busy={pressed("move", member.userId, direction)}
        aria-disabled={waits ? true : undefined}
        onClick={() => {
          onChange({ kind: "move", userId: member.userId, direction, passingUserId: passing.userId });
        }}
      >
        {words[direction]}
      </Button>
    );

  const row = (member: UpQueueEntry, index: number, all: UpQueueEntry[]) => (
    <li key={member.userId} className={styles.member} data-member={member.userId}>
      <span className={styles.place} data-testid="queue-place">
        {member.position}
      </span>
      <span className={styles.name} dir="auto">
        {same(member.userId, me.userId) ? words.you(member.displayName) : member.displayName}
      </span>
      <span className={styles.state}>
        {member.status === "Available" && !member.canTakeCustomers ? (
          <Pill tone="warn">{words.cannotTake}</Pill>
        ) : (
          <>
            <Pill tone={statusTone[member.status]}>{words.status[member.status]}</Pill>
            {!member.canTakeCustomers && <span className={styles.cannot}>{words.cannotTake}</span>}
          </>
        )}
      </span>
      {manages && (
        <div className={styles.memberActions}>
          {move(member, "up", all[index - 1])}
          {move(member, "down", all[index + 1])}
          <Button
            variant="secondary"
            data-control="remove"
            aria-label={words.of(words.remove, member.displayName)}
            aria-disabled={busy ? true : undefined}
            onClick={() => {
              onRemove(member);
            }}
          >
            {words.remove}
          </Button>
        </div>
      )}
    </li>
  );

  let body: ReactNode;
  if (queue === undefined) {
    body = !query.isError ? (
      <Spinner label={words.loading} showLabel />
    ) : (
      <ErrorState
        title={isNamesOutage(query.error) ? words.namesTitle : words.failed}
        detail={isNamesOutage(query.error) ? words.namesDetail : crmErrorMessage(query.error)}
        onRetry={() => void query.refetch()}
        headingLevel={3}
      />
    );
  } else {
    body = (
      <>
        {queue.length === 0 ? (
          <p className={styles.line}>{words.empty}</p>
        ) : (
          <ol aria-label={words.list} className={styles.members}>
            {queue.map(row)}
          </ol>
        )}
        <p className={styles.next}>{next === undefined ? words.nobodyAvailable : words.nextUp(next.displayName)}</p>
        {works && (
          <div className={styles.ownActions}>
            {mine === undefined ? (
              own("join", "membership")
            ) : (
              <>
                {own("leave", "membership")}
                {mine.status === "Away" ? own("back", "presence") : own("away", "presence")}
              </>
            )}
          </div>
        )}
      </>
    );
  }

  // A line about a change holds for the queue it answered; one saying the queue was not read again, only until a read has answered.
  const outdated = notice?.kind === "done" ? notice.queue !== queue : notice?.notRead !== undefined && query.dataUpdatedAt > notice.notRead.since;
  const said = outdated ? undefined : notice;
  return (
    // Not a control: the handlers only note where focus is, for handing it on.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
    <section aria-labelledby={headingId} className={styles.panel} ref={panelRef} onFocus={onFocus} onBlur={onBlur}>
      <h2 id={headingId} tabIndex={-1} className={styles.heading}>
        {words.heading}
      </h2>
      {/* Both regions are always present and empty until there is something to say, so it is announced. */}
      <div role="status" className={styles.notice} data-testid="queue-status">
        {said?.kind === "done" && <p className={styles.line}>{said.text}</p>}
        {said?.kind === "refused" && (
          <Banner tone="warn" title={said.title} live={false}>
            {said.line !== undefined && <p>{said.line}</p>}
          </Banner>
        )}
      </div>
      <div role="status" className={styles.notice}>
        {queue !== undefined && query.isError && (
          <Banner tone="warn" title={words.outOfDate} live={false} action={{ label: words.tryAgain, onClick: () => void query.refetch() }} />
        )}
      </div>
      {body}
    </section>
  );
}
