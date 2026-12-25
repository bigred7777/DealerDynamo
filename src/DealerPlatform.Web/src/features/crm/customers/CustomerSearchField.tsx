import { useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError } from "../../../api/problem";
import { Button, ErrorState, Field, Spinner, TextInput } from "../../../ui";
import { formatPhone } from "../../shared/phone";
import { crmErrorMessage } from "../crmProblems";
import { useCustomerPick } from "./customerQueries";
import { customerDisplayName, customerWords } from "./customerWords";
import styles from "./customers.module.css";

const words = customerWords.list;
const pick = customerWords.pick;

/** Whether the server could search for `text` at all: an email, a phone number or 2 or more characters (`CustomerEndpoints.SearchAsync`). */
const searchable = (text: string) => text.includes("@") || text.trim().length >= 2;

export interface CustomerSearchFieldProps {
  /** The customer chosen: their id, and the name they are shown by (for the next dialog's "For ..." line, on screen only). */
  onPick: (customer: { id: string; name: string }) => void;
  /** What the caller found wrong, under the box: nobody chosen yet, for example. The field's own check comes first. */
  error?: string | undefined;
}

/**
 * Finding a customer inside a dialog (Task 15: Add task and Book appointment on the Tasks and Appointments pages): the server's own
 * search (an exact email, an exact phone number, or the first letters of a last name or company name), sent on Search only, never as
 * the person types. The first 10 matches are buttons; choosing one gives its id and name. The search text is customer data: it lives in
 * this field's state and the in-memory query only, never the address, storage, history state, the console or an announcement (the
 * count line says how many matched, never what was searched for).
 */
export function CustomerSearchField({ onPick, error }: CustomerSearchFieldProps) {
  const formId = useId();
  const [typed, setTyped] = useState("");
  const [applied, setApplied] = useState("");
  const [tooShort, setTooShort] = useState(false);
  const boxRef = useRef<HTMLInputElement>(null);
  const found = useCustomerPick(applied);

  const onSearch = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    event.stopPropagation();
    const text = typed.trim();
    if (!searchable(text)) {
      setTooShort(true);
      boxRef.current?.focus();
      return;
    }
    setTooShort(false);
    setApplied(text);
  };

  // A search the server refused (400 about `q`) is said under the field, as the form's own check says it.
  const refused = found.error instanceof ApiError && found.error.status === 400;
  const data = found.data;
  let body = null;
  if (applied !== "") {
    if (data === undefined || refused) {
      if (refused) body = null;
      else if (found.isError) {
        body = <ErrorState title={words.failed} detail={crmErrorMessage(found.error)} onRetry={() => void found.refetch()} headingLevel={3} />;
      } else body = <Spinner label={words.loading} showLabel />;
    } else if (data.items.length > 0) {
      body = (
        <>
          <ul aria-label={pick.found} className={styles.pickList}>
            {data.items.map((row) => {
              const name = customerDisplayName(row);
              return (
                <li key={row.id}>
                  <Button
                    variant="secondary"
                    className={styles.pickButton}
                    onClick={() => {
                      onPick({ id: row.id, name });
                    }}
                  >
                    <span className={styles.pickName}>{name}</span>
                    {row.primaryEmail !== null && <span className={styles.pickDetail}>{row.primaryEmail}</span>}
                    {row.primaryPhone !== null && <span className={styles.pickDetail}>{formatPhone(row.primaryPhone)}</span>}
                  </Button>
                </li>
              );
            })}
          </ul>
          {data.total > data.items.length && <p className={styles.note}>{pick.firstOf(data.items.length, data.total)}</p>}
        </>
      );
    }
  }
  const status = applied === "" || data === undefined || refused ? "" : data.total === 0 ? words.noMatch : words.matches(data.total);

  return (
    <div className={styles.pick}>
      <form id={formId} role="search" aria-label={pick.label} className={styles.search} onSubmit={onSearch} noValidate>
        <div className={styles.searchField}>
          <Field label={pick.label} help={words.searchHelp} error={tooShort || refused ? words.tooShort : error}>
            <TextInput
              ref={boxRef}
              type="search"
              value={typed}
              autoComplete="off"
              spellCheck={false}
              onChange={(event) => {
                setTyped(event.target.value);
              }}
            />
          </Field>
        </div>
        <div className={styles.searchButtons}>
          <Button variant="secondary" type="submit">
            {words.search}
          </Button>
        </div>
      </form>
      {/* Always present, so a search's outcome is announced; empty (and out of the flow) before the first search. */}
      <p role="status" className={styles.status} data-testid="customer-search-status">
        {status}
      </p>
      {body}
    </div>
  );
}
