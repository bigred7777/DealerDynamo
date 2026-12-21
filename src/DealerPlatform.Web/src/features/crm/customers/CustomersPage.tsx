import { useRef, useState, type SubmitEvent } from "react";
import { Link } from "react-router";
import { ApiError } from "../../../api/problem";
import { paths } from "../../../app/paths";
import { Button, ErrorState, Field, Pager, Pill, Spinner, Table, TextInput, type Column } from "../../../ui";
import { formatPhone } from "../../shared/phone";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import type { CustomerListItem } from "../crmTypes";
import { useCustomerSearch } from "./customerQueries";
import { customerDisplayName, customerWords } from "./customerWords";
import styles from "./customers.module.css";

const words = customerWords.list;

/** Whether the server could search for `text` at all: an email, a phone number or 2 or more characters (`CustomerEndpoints.SearchAsync`). */
function searchable(text: string): boolean {
  return text.includes("@") || text.trim().length >= 2;
}

const columns: Column<CustomerListItem>[] = [
  {
    key: "name",
    header: words.name,
    rowHeader: true,
    cell: (row) => (
      <span className={styles.nameCell}>
        <Link to={paths.crm.customer(row.id)}>{customerDisplayName(row)}</Link>
        {row.possibleDuplicate && <Pill tone="warn">{words.duplicate}</Pill>}
      </span>
    ),
  },
  {
    key: "email",
    header: words.email,
    cell: (row) => (row.primaryEmail === null ? <span className={styles.muted}>{words.noValue}</span> : <span className={styles.wrap}>{row.primaryEmail}</span>),
  },
  {
    key: "phone",
    header: words.phone,
    cell: (row) => (row.primaryPhone === null ? <span className={styles.muted}>{words.noValue}</span> : formatPhone(row.primaryPhone)),
  },
];

/**
 * The dealership's customers (design 5.2 screen 5, `/crm/customers`). Dealership-wide: the selected store does not change it. Everyone is
 * listed, 25 to a page, until the person searches; the search is the server's own (an exact email, an exact phone number, or the first
 * letters of a last name or company name), sent when they press Search, never as they type. The search text and the page are kept in
 * this page's state and in the area's memory (so Back from a customer shows the same list), never in the address, storage or history
 * state. "New customer" only for a person with `customer.write` at some store.
 */
export function CustomersPage() {
  const { canAnywhere, customerSearch } = useCrmArea();
  const [kept] = useState(() => customerSearch.read());
  // What is in the box, and what was last searched for (the list follows only the latter).
  const [typed, setTyped] = useState(kept.text);
  const [applied, setApplied] = useState(kept.text);
  const [page, setPage] = useState(kept.page);
  const [tooShort, setTooShort] = useState(false);
  const boxRef = useRef<HTMLInputElement>(null);
  const list = useCustomerSearch(applied, page);

  const apply = (text: string, nextPage: number) => {
    setApplied(text);
    setPage(nextPage);
    customerSearch.keep({ text, page: nextPage });
  };

  const onSearch = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    const text = typed.trim();
    if (text !== "" && !searchable(text)) {
      setTooShort(true);
      boxRef.current?.focus();
      return;
    }
    setTooShort(false);
    apply(text, 1);
  };

  const showEveryone = () => {
    setTyped("");
    setTooShort(false);
    apply("", 1);
    boxRef.current?.focus();
  };

  // A search the server refused (400 about `q`): said under the field, as the client's own check says it.
  const refused = list.error instanceof ApiError && list.error.status === 400;
  const fieldError = tooShort || refused ? words.tooShort : undefined;
  const data = list.data;
  // Task 15 review I2: a kept page past the end (customers merged or gone since) moves back to the last page that has any.
  if (data !== undefined && !refused && data.items.length === 0 && data.total > 0 && page > 1) {
    const last = Math.max(1, Math.ceil(data.total / data.pageSize));
    if (last !== page) {
      setPage(last);
      customerSearch.keep({ text: applied, page: last });
    }
  }

  let body;
  if (data === undefined || refused) {
    if (refused) body = null;
    else if (list.isError) {
      body = <ErrorState title={words.failed} detail={crmErrorMessage(list.error)} onRetry={() => void list.refetch()} />;
    } else body = <Spinner label={words.loading} showLabel />;
  } else if (data.total === 0) {
    // No match is said by the status line above.
    body = applied === "" ? <p className={styles.note}>{words.none}</p> : null;
  } else {
    body = (
      <>
        <p className={styles.note}>{words.order}</p>
        <Table columns={columns} rows={data.items} rowKey={(row) => row.id} caption={words.caption} empty={null} />
        <Pager
          page={data.page}
          pageSize={data.pageSize}
          total={data.total}
          busy={list.isFetching && list.isPlaceholderData}
          label={words.pages}
          focusWhenGone={() => boxRef.current}
          onPage={(next) => {
            apply(applied, next);
          }}
        />
      </>
    );
  }

  const status = applied === "" || data === undefined || refused ? "" : data.total === 0 ? words.noMatch : words.matches(data.total);

  return (
    <div className={styles.page}>
      <CrmPageHeader
        title={words.title}
        showZoneLine={false}
        actions={
          canAnywhere("customer.write") ? (
            <Link to={paths.crm.newCustomer} className={styles.newLink}>
              {words.newCustomer}
            </Link>
          ) : undefined
        }
      >
        <p className={styles.subline}>{words.shared}</p>
      </CrmPageHeader>
      <form role="search" aria-label={words.searchName} className={styles.search} onSubmit={onSearch} noValidate>
        <div className={styles.searchField}>
          <Field label={words.searchLabel} help={words.searchHelp} error={fieldError}>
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
          {applied !== "" && (
            <Button variant="link" onClick={showEveryone}>
              {words.showEveryone}
            </Button>
          )}
        </div>
      </form>
      {/* Always present, so a search's outcome is announced; empty (and out of the flow) while everyone is listed. */}
      <p role="status" className={styles.status}>
        {status}
      </p>
      {body}
    </div>
  );
}
