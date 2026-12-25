import type { ReactNode } from "react";
import { Link } from "react-router";
import { paths } from "../../../app/paths";
import { Banner, ErrorState, Spinner } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage } from "../crmProblems";
import type { BoardVisit } from "../crmTypes";
import { isNamesOutage } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import { customerOf, salespersonOf } from "./visitNames";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.visits;

/** Who a visit is of: the customer (a link for people who can open customers), why they came and with whom. */
export function VisitWho({ visit }: { visit: BoardVisit }) {
  const { canAnywhere } = useCrmArea();
  const customer = customerOf(visit);
  const salesperson = salespersonOf(visit);
  return (
    <>
      <h3 className={styles.visitor} dir="auto">
        {canAnywhere("customer.read") ? (
          <Link to={paths.crm.customer(visit.customerId)} data-control="customer">
            {customer}
          </Link>
        ) : (
          customer
        )}
      </h3>
      <p className={styles.facts}>
        <span>{words.upType[visit.upType]}</span>
        <span className={styles.wrap}>{salesperson === undefined ? words.withNobody : words.withPerson(salesperson)}</span>
      </p>
    </>
  );
}

interface PartRead<T> {
  data: T | undefined;
  isError: boolean;
  error: unknown;
  refetch: () => unknown;
}

export interface VisitListStateProps<T> {
  query: PartRead<T>;
  words: { loading: string; failed: string; namesTitle: string; outOfDate: string };
  children: (data: T) => ReactNode;
}

/** A visit list's own loading, failure and "may be out of date": each part of the page has its own, with its own Try again. */
export function VisitListState<T>({ query, words: part, children }: VisitListStateProps<T>) {
  const { data, isError, error } = query;
  const retry = () => void query.refetch();
  return (
    <>
      {/* Always present and empty until there is something to say, so it is announced. */}
      <div role="status" className={styles.notice}>
        {data !== undefined && isError && <Banner tone="warn" title={part.outOfDate} live={false} action={{ label: words.tryAgain, onClick: retry }} />}
      </div>
      {data !== undefined ? (
        children(data)
      ) : isError ? (
        <ErrorState
          title={isNamesOutage(error) ? part.namesTitle : part.failed}
          detail={isNamesOutage(error) ? words.namesDetail : crmErrorMessage(error)}
          onRetry={retry}
          headingLevel={3}
        />
      ) : (
        <Spinner label={part.loading} showLabel />
      )}
    </>
  );
}
