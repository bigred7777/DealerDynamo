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
import { WorkPanel } from "../workspace/WorkPanel";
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
 * The customer page's tabs, in order: History (Task 11) first and shown on arrival; Tasks and appointments (Task 12) for a person who
 * reads leads somewhere (the lists need `lead.read`; a customers-only person gets no tab and no request); Details last. The tab chosen
 * is never in the address.
 */
function customerTabs(read: CustomerRead, reload: () => void, readsLeads: boolean, tab: string): TabItem[] {
  return [
    { id: "history", title: workspaceWords.tab, content: <HistoryPanel shown={tab === "history"} /> },
    ...(readsLeads ? [{ id: "work", title: workspaceWords.work.tab, content: <WorkPanel /> }] : []),
    { id: "details", title: words.details, content: <CustomerDetails read={read} onReload={reload} /> },
  ];
}

function CustomerRecordPage({ id }: { id: string }) {
  const read = useCustomer(id);
  const { store, canAnywhere } = useCrmArea();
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
  // The tab shown: History when the chosen one is gone (the work tab needs lead.read somewhere).
  const selectedTab = tab === "work" && !canAnywhere("lead.read") ? "history" : tab;
  const tabs = read.data === undefined ? [] : customerTabs(read.data, reload, canAnywhere("lead.read"), selectedTab);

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
          tabs={tabs}
          value={selectedTab}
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
