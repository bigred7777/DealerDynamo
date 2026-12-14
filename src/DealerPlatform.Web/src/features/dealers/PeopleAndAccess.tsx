import { useEffect, useId, useRef, useState } from "react";
import { ApiError } from "../../api/problem";
import { Banner, Button, ErrorState, Spinner, Table, type Column } from "../../ui";
import {
  canMakeAdministrator,
  canResetTwoFactor,
  isPendingAdministrator,
  personStatusWords,
  sectionWords,
  type DealerPerson,
  type PeopleNotice,
} from "./peopleAccessWords";
import { InviteAdministratorDialog, PersonActionDialog } from "./PeopleDialogs";
import { PendingAdministrators } from "./PendingAdministrators";
import styles from "./PeopleAndAccess.module.css";
import type { TenantDetail } from "./useDealer";
import { useDealerPeople } from "./useDealerPeople";

type OpenDialog = { kind: "invite" } | { kind: "make" | "reset"; person: DealerPerson };

/**
 * Where focus goes when a dialog closes: the notice saying what it did, the page heading (the dealer was Closed), or the opener (or,
 * when the opener has gone, for example a Make administrator button after a write that went through unconfirmed, this section's
 * heading).
 */
type AfterDialog = "notice" | "heading" | "opener";

/**
 * "People and access" on a dealer's page in the staff console (account recovery Task 4; spec R1 to R3, R5): the tools for a dealer that
 * cannot help itself, for example when no administrator can sign in. Not rendered for a Closed dealer (`DealerLayout`), and never
 * reachable by a dealer or under "view as": it lives only on the staff console's dealer page and writes only to `/ops`.
 *
 * - The dealer's people (`listTenantPeople`), read once and again after every write: names only, never an address.
 * - "Administrators waiting to join": the invited administrators, each with "Send invitation again" (`PendingAdministrators`).
 * - "Invite an administrator" (name, address, reason), and in the table of everyone "Make administrator" (an Active person who is not
 *   one) and "Reset two-factor" (anyone who has joined). Each asks for a reason in a dialog (`PeopleDialogs`).
 * - What a write did is said in a notice at the top of the section, which takes focus. Refusals that mean the list was out of date say
 *   so there too; other refusals stay in the dialog with what was typed. A Closed dealer is said by a toast, and the page turns read-only.
 */
export function PeopleAndAccess({ tenant }: { tenant: TenantDetail }) {
  const headingId = useId();
  const everyoneId = useId();
  const people = useDealerPeople(tenant.id);
  const [dialog, setDialog] = useState<OpenDialog | undefined>(undefined);
  const [notice, setNotice] = useState<(PeopleNotice & { id: number }) | undefined>(undefined);
  const noticeRef = useRef<HTMLDivElement>(null);
  const headingRef = useRef<HTMLHeadingElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  const after = useRef<AfterDialog>("opener");

  useEffect(() => {
    if (notice !== undefined) noticeRef.current?.focus();
  }, [notice]);

  const open = (next: OpenDialog) => {
    after.current = "opener";
    // A click that did not focus its button (Safari) leaves the page itself focused: that is no opener.
    const active = document.activeElement;
    opener.current = active instanceof HTMLElement && active !== document.body ? active : null;
    setDialog(next);
  };
  const events = {
    onClose: () => {
      setDialog(undefined);
    },
    onNotice: (next: PeopleNotice) => {
      after.current = "notice";
      setNotice((previous) => ({ ...next, id: (previous?.id ?? 0) + 1 }));
      setDialog(undefined);
    },
    onDealerClosed: () => {
      after.current = "heading";
      setDialog(undefined);
    },
  };
  const returnFocusTo = () => {
    if (after.current === "notice") return noticeRef.current;
    if (after.current === "heading") return document.querySelector<HTMLElement>("main h1");
    return opener.current !== document.body && opener.current?.isConnected === true ? opener.current : headingRef.current;
  };

  const columns: Column<DealerPerson>[] = [
    { key: "name", header: sectionWords.nameColumn, rowHeader: true, cell: (p) => p.displayName },
    { key: "status", header: sectionWords.statusColumn, cell: personStatusWords },
    { key: "administrator", header: sectionWords.administratorColumn, cell: (p) => (p.isAdministrator ? sectionWords.yes : sectionWords.no) },
    {
      key: "actions",
      header: sectionWords.actionsColumn,
      hideHeader: true,
      cell: (p) => (
        <div className={styles.actions}>
          {canMakeAdministrator(p) && (
            <Button
              variant="secondary"
              // The visible words lead the name (WCAG 2.5.3). An aria-label, as on "Send invitation again".
              aria-label={`${sectionWords.make}, ${p.displayName}`}
              onClick={() => {
                open({ kind: "make", person: p });
              }}
            >
              {sectionWords.make}
            </Button>
          )}
          {canResetTwoFactor(p) && (
            <Button
              variant="secondary"
              aria-label={`${sectionWords.reset}, ${p.displayName}`}
              onClick={() => {
                open({ kind: "reset", person: p });
              }}
            >
              {sectionWords.reset}
            </Button>
          )}
        </div>
      ),
    },
  ];

  let list;
  if (people.isPending) {
    list = <Spinner label={sectionWords.loading} showLabel />;
  } else if (people.data === undefined) {
    const error = people.error;
    list = (
      <ErrorState
        headingLevel={3}
        title={sectionWords.loadFailed}
        detail={error instanceof Error ? error.message : undefined}
        onRetry={
          error instanceof ApiError && error.status < 500
            ? undefined
            : () => {
                void people.refetch();
              }
        }
      />
    );
  } else {
    list = (
      <>
        <PendingAdministrators
          tenantId={tenant.id}
          dealerName={tenant.name}
          pending={people.data.filter(isPendingAdministrator)}
          onNotice={(next) => {
            setNotice((previous) => ({ ...next, id: (previous?.id ?? 0) + 1 }));
          }}
        />
        <h3 id={everyoneId} className={styles.subheading}>
          {sectionWords.everyoneHeading}
        </h3>
        <Table columns={columns} rows={people.data} rowKey={(p) => p.userId} caption={sectionWords.caption(tenant.name)} empty={sectionWords.empty} />
      </>
    );
  }

  return (
    <section aria-labelledby={headingId} className={styles.section}>
      <h2 id={headingId} ref={headingRef} tabIndex={-1} className={styles.heading}>
        {sectionWords.title}
      </h2>
      <p className={styles.intro}>{sectionWords.intro}</p>
      <div>
        <Button
          variant="secondary"
          onClick={() => {
            open({ kind: "invite" });
          }}
        >
          {sectionWords.invite}
        </Button>
      </div>
      {notice !== undefined && (
        <div ref={noticeRef} tabIndex={-1} className={styles.notice} data-testid="people-notice" data-tone={notice.tone}>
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
      {list}
      {dialog?.kind === "invite" && (
        <InviteAdministratorDialog tenantId={tenant.id} dealerName={tenant.name} returnFocusTo={returnFocusTo} {...events} />
      )}
      {(dialog?.kind === "make" || dialog?.kind === "reset") && (
        <PersonActionDialog
          tenantId={tenant.id}
          dealerName={tenant.name}
          person={dialog.person}
          action={dialog.kind}
          returnFocusTo={returnFocusTo}
          {...events}
        />
      )}
    </section>
  );
}
