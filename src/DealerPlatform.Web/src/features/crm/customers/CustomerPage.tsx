import { useCallback, useEffect, useRef, useState } from "react";
import { useParams } from "react-router";
import { ApiError } from "../../../api/problem";
import { NotFoundPage } from "../../../app/NotFoundPage";
import { isRecordId } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { ErrorState, Spinner, Tabs, type TabItem } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { HistoryPanel } from "../workspace/History";
import { Workspace } from "../workspace/Workspace";
import { workspaceWords } from "../workspace/workspaceWords";
import { crmErrorMessage } from "../crmProblems";
import { CustomerDetails } from "./CustomerDetails";
import { CustomerHeader } from "./CustomerHeader";
import { useCustomer, type CustomerRead } from "./customerQueries";
import { customerWords } from "./customerWords";
import styles from "./customers.module.css";

const words = customerWords.page;

/**
 * The customer page's tabs, in order: History (Task 11) first and shown on arrival; Task 12 adds Tasks and appointments (`id: "work"`)
 * after it; Details stays last. The tab chosen is never in the address.
 */
function customerTabs(read: CustomerRead, reload: () => void): TabItem[] {
  return [
    { id: "history", title: workspaceWords.tab, content: <HistoryPanel /> },
    { id: "details", title: words.details, content: <CustomerDetails read={read} onReload={reload} /> },
  ];
}

function CustomerRecordPage({ id }: { id: string }) {
  const read = useCustomer(id);
  const { store } = useCrmArea();
  const [tab, setTab] = useState("history");
  // "Open Details" from the composer: the Details tab, with focus on it so the person is where the page says.
  const [focusTab, setFocusTab] = useState(false);
  const showDetails = useCallback(() => {
    setTab("details");
    setFocusTab(true);
  }, []);
  useEffect(() => {
    if (!focusTab) return;
    document.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]')?.focus();
  }, [focusTab, tab]);
  const auth = useAuth();
  // A 403 may mean the person lost customer.read a moment ago: read who they are again, once, so the guard can act on it.
  const rechecked = useRef(false);
  const refusal = read.error;
  useEffect(() => {
    if (rechecked.current || !(refusal instanceof ApiError && refusal.status === 403)) return;
    rechecked.current = true;
    void auth.refresh();
  }, [refusal, auth]);

  const reload = () => void read.refetch();

  if (read.data === undefined) {
    if (read.error instanceof ApiError && read.error.status === 404) return <NotFoundPage />;
    return (
      <div className={styles.page}>
        <CrmPageHeader title={words.documentTitle} />
        {read.isError ? <ErrorState title={words.failed} detail={crmErrorMessage(read.error)} onRetry={reload} /> : <Spinner label={words.loading} showLabel />}
      </div>
    );
  }
  return (
    <div className={styles.page}>
      <CustomerHeader read={read.data} onReload={reload} />
      {/* The page acts for the selected store (design 5.3): messages are sent from it. */}
      <Workspace customer={read.data.customer} actingStoreId={store.rooftopId} onShowDetails={showDetails}>
        <Tabs
          label={words.tabs}
          tabs={customerTabs(read.data, reload)}
          value={tab}
          onValueChange={(next) => {
            setTab(next);
            setFocusTab(false);
          }}
        />
      </Workspace>
    </div>
  );
}

/**
 * A customer's page (design 5.2 screen 6, `/crm/customers/:customerId`, guarded by `customer.read` at some store): the header, then the
 * customer workspace's tabs. Addressed by the customer's id only; the document title is "Customer", never the name. An address whose id
 * is not a record id, or a customer the server does not find (404), shows the area's not-found page.
 */
export function CustomerPage() {
  const { customerId } = useParams();
  if (!isRecordId(customerId)) return <NotFoundPage />;
  return <CustomerRecordPage key={customerId.toLowerCase()} id={customerId} />;
}
