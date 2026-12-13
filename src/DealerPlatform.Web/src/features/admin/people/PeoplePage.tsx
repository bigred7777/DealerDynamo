import { useId, useRef, useState, type ReactNode, type SubmitEvent } from "react";
import { Link } from "react-router";
import { systemNow } from "../../../app/clock";
import { Button, EmptyState, Field, Pill, Spinner, Table, TextInput, type Column } from "../../../ui";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminAreaPaths } from "../area/useAdminAreaPaths";
import { ReadFailed } from "../ReadFailed";
import { PeopleNotice } from "./PeopleNotice";
import styles from "./PeoplePage.module.css";
import { duplicateNames, groupPeople, invitationLine, matchesText, nameKey, shownName, type PeopleGroup, type Person } from "./peopleModel";
import { usePeopleList } from "./usePeople";

export interface PeoplePageProps {
  /** The clock for telling a running invitation from an ended one. Tests pass a fixed one; the app leaves it out. */
  now?: () => Date;
}

/** A name link; when another listed person has the same name, its accessible name also says the address, so the two can be told apart. */
function NameCell({ person, href, shared: sharedName }: { person: Person; href: string; shared: boolean }) {
  const name = shownName(person);
  return (
    <span className={styles.name}>
      {/* The label starts with the visible name, so speech input still finds the link by what it shows. */}
      <Link to={href} aria-label={sharedName && name !== person.email ? `${name.trim()} (${person.email})` : undefined}>
        {name}
      </Link>
      {person.isYou && <Pill tone="neutral">You</Pill>}
      {person.isAdministrator && <Pill tone="info">Administrator</Pill>}
    </span>
  );
}

function StatusCell({ person, now }: { person: Person; now: Date }) {
  const line = invitationLine(person, now);
  if (line === undefined) return null;
  return line.expired ? <Pill tone="warn">{line.text}</Pill> : <span className={styles.muted}>{line.text}</span>;
}

interface GroupProps {
  group: PeopleGroup;
  now: Date;
  personHref: (id: string) => string;
  /** The names (`nameKey`) more than one listed person has. */
  sharedNames: ReadonlySet<string>;
  /** Shown under the table, inside the group. */
  children?: ReactNode;
}

function Group({ group, now, personHref, sharedNames, children }: GroupProps) {
  const headingId = useId();
  const withStatus = group.people.some((person) => invitationLine(person, now) !== undefined);
  const columns: Column<Person>[] = [
    {
      key: "name",
      header: "Name",
      rowHeader: true,
      cell: (person) => <NameCell person={person} href={personHref(person.id)} shared={sharedNames.has(nameKey(person))} />,
    },
    { key: "email", header: "Email address", cell: (person) => <span className={styles.wrap}>{person.email}</span> },
    ...(withStatus
      ? [
          {
            key: "status",
            header: "Status",
            cell: (person: Person) => <StatusCell person={person} now={now} />,
          },
        ]
      : []),
  ];
  return (
    <section className={styles.group} aria-labelledby={headingId}>
      <h2 id={headingId} className={styles.heading}>
        {`${group.state} (${String(group.people.length)})`}
      </h2>
      <Table columns={columns} rows={group.people} rowKey={(person) => person.id} caption={`${group.state} people`} empty={null} />
      {children}
    </section>
  );
}

/**
 * The dealership's people (`/admin/people`, and `/view-as/:tenantId/people` for staff, read-only): three groups, Active, Invited and
 * Deactivated, each with its count and sorted by name (U14), with a filter by name or address. Each name leads to the person's page;
 * "You" and "Administrator" mark the rows; an Invited person's line says when the invitation ends or that it has ended, and a withdrawn
 * invitation says so. A dealership administrator gets "Invite a person", and, when they are the only person, an invitation to invite a
 * colleague; staff viewing as the dealer get neither (U11). One read (`usePeopleList`); filtering reads nothing. The shell renders the h1.
 */
export function PeoplePage({ now = systemNow }: PeoplePageProps) {
  const area = useAdminArea();
  const areaPaths = useAdminAreaPaths();
  const list = usePeopleList(area.mode);
  const [filter, setFilter] = useState("");
  const boxRef = useRef<HTMLInputElement>(null);

  if (list.data === undefined) {
    if (list.isError) {
      return (
        <ReadFailed title="The people at your dealership could not be loaded" error={list.error} onRetry={() => void list.refetch()} />
      );
    }
    return <Spinner label="Loading people" showLabel />;
  }

  const rows = list.data;
  const sharedNames = duplicateNames(rows);
  const filtering = filter.trim() !== "";
  const groups = groupPeople(rows, filter);
  const matches = groups.reduce((count, group) => count + group.people.length, 0);
  const at = now();
  const onlyYou = !filtering && area.canManagePeople && rows.length === 1 && rows[0]?.isYou === true;
  const clear = () => {
    setFilter("");
    boxRef.current?.focus();
  };

  return (
    <div className={styles.page}>
      <PeopleNotice rows={rows} />
      <div className={styles.toolbar}>
        <form
          role="search"
          aria-label="Find people"
          className={styles.search}
          onSubmit={(event: SubmitEvent<HTMLFormElement>) => {
            event.preventDefault();
          }}
        >
          <Field label="Find a person">
            <TextInput
              ref={boxRef}
              type="search"
              value={filter}
              autoComplete="off"
              onChange={(event) => {
                setFilter(event.target.value);
              }}
            />
          </Field>
          {/* Empty (no height) until a filter is typed; then how many match, announced politely. */}
          <p role="status" className={styles.matches}>
            {filtering ? matchesText(matches) : ""}
          </p>
        </form>
        {area.canManagePeople && (
          <Link to={areaPaths.invitePerson} className={styles.invite}>
            Invite a person
          </Link>
        )}
      </div>
      {rows.length === 0 ? (
        <p className={styles.note}>No one is listed yet.</p>
      ) : groups.length === 0 ? (
        <EmptyState
          title="No one matches"
          action={
            <Button variant="secondary" onClick={clear}>
              Clear
            </Button>
          }
        >
          Try another name or address.
        </EmptyState>
      ) : (
        groups.map((group) => (
          <Group key={group.state} group={group} now={at} personHref={areaPaths.person} sharedNames={sharedNames}>
            {onlyYou && group.state === "Active" && (
              <p className={styles.note}>
                You are the only person here. <Link to={areaPaths.invitePerson}>Invite a colleague</Link>.
              </p>
            )}
          </Group>
        ))
      )}
    </div>
  );
}
