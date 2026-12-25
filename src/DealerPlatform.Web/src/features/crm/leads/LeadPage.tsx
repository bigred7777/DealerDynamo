import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Link, useParams } from "react-router";
import { ApiError } from "../../../api/problem";
import { NotFoundPage } from "../../../app/NotFoundPage";
import { isRecordId, paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { Button, ErrorState, Spinner, Tabs, type TabItem } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmWords } from "../crmWords";
import { crmErrorMessage } from "../crmProblems";
import { isKnownZone, zoneName } from "../crmTime";
import { useAssignablePeople } from "../crmPeople";
import type { LeadDetail } from "../crmTypes";
import { CustomerDetails } from "../customers/CustomerDetails";
import { useCustomer, type CustomerRead } from "../customers/customerQueries";
import { customerWords } from "../customers/customerWords";
import { CustomerVisitAction } from "../showroom/CustomerVisitAction";
import { HistoryPanel } from "../workspace/History";
import { WorkPanel } from "../workspace/WorkPanel";
import { Workspace } from "../workspace/Workspace";
import { workspaceWords } from "../workspace/workspaceWords";
import { AssignLeadDialog } from "./AssignLeadDialog";
import { LeadFacts } from "./LeadFacts";
import { leadOpportunity, useLead, useOpportunity } from "./leadQueries";
import { LeadStatusControl } from "./LeadStatusControl";
import { canAssignFrom, isOpenStage } from "./leadTransitions";
import { leadWords } from "./leadWords";
import { StageControl } from "./StageControl";
import styles from "./LeadPage.module.css";

const words = leadWords;
const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();

/** The customer's workspace beside the lead, acting for the lead's store (design 5.3): History, Tasks and appointments, Details. */
function LeadWorkspace({ lead, read, reload }: { lead: LeadDetail; read: CustomerRead; reload: () => void }) {
  const [tab, setTab] = useState("history");
  const [focusTab, setFocusTab] = useState(false);
  const showDetails = useCallback(() => {
    setTab("details");
    setFocusTab(true);
  }, []);
  useEffect(() => {
    if (!focusTab) return;
    document.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]')?.focus();
  }, [focusTab, tab]);
  const tabs: TabItem[] = [
    { id: "history", title: workspaceWords.tab, content: <HistoryPanel shown={tab === "history"} /> },
    { id: "work", title: workspaceWords.work.tab, content: <WorkPanel /> },
    { id: "details", title: words.details, content: <CustomerDetails read={read} onReload={reload} /> },
  ];
  return (
    <Workspace customer={read.customer} actingStoreId={lead.rooftopId} leadId={lead.id} onShowDetails={showDetails}>
      <Tabs
        label={words.tabs}
        tabs={tabs}
        value={tab}
        onValueChange={(next) => {
          setTab(next);
          setFocusTab(false);
        }}
      />
    </Workspace>
  );
}

function LeadRecordPage({ id }: { id: string }) {
  const { me, can, canAnywhere, viewerZone } = useCrmArea();
  const auth = useAuth();
  const read = useLead(id);
  const lead = read.data;
  const readsCustomers = canAnywhere("customer.read");
  const customer = useCustomer(lead?.customerId ?? "", lead !== undefined && readsCustomers);
  const view = lead === undefined || customer.data === undefined ? undefined : leadOpportunity(customer.data.customer, lead.id);
  const opportunity = useOpportunity(view?.id);
  const canAssign = lead !== undefined && can("lead.assign", lead.rooftopId) && canAssignFrom(lead.status);
  const people = useAssignablePeople(lead?.rooftopId ?? "", lead !== undefined && (lead.bdcUserId !== null || canAssign));
  const [assigning, setAssigning] = useState(false);
  const assignRef = useRef<HTMLButtonElement>(null);
  const panelHeadingRef = useRef<HTMLHeadingElement>(null);
  const panelHeadingId = useId();

  // A 403 may mean the person lost lead.read a moment ago: read who they are again, once, so the guard can act on it.
  const rechecked = useRef(false);
  const refusal = read.error ?? customer.error;
  useEffect(() => {
    if (rechecked.current || !(refusal instanceof ApiError && refusal.status === 403)) return;
    rechecked.current = true;
    void auth.refresh();
  }, [refusal, auth]);

  if (lead === undefined) {
    // A lead outside the person's stores is absent, never an error that says it exists.
    if (read.error instanceof ApiError && read.error.status === 404) return <NotFoundPage />;
    return (
      <div className={styles.page}>
        <CrmPageHeader title={words.documentTitle} showZoneLine={false} />
        {read.isError ? (
          <ErrorState title={words.failed} detail={crmErrorMessage(read.error)} onRetry={() => void read.refetch()} />
        ) : (
          <Spinner label={words.loading} showLabel />
        )}
      </div>
    );
  }

  // The lead is judged by its own store, never the selected one: its name, its clock, and the person's permissions there.
  const store = me.rooftops.find((s) => same(s.rooftopId, lead.rooftopId));
  const storeName = store?.name ?? "";
  const storeHasZone = store !== undefined && isKnownZone(store.timeZone);
  const zone = storeHasZone ? store.timeZone : viewerZone;
  const zoneLine = !storeHasZone ? crmWords.store.noZoneLine : zoneName(zone) !== zoneName(viewerZone) ? crmWords.store.zoneLine(zoneName(zone)) : undefined;
  const canWork = can("lead.write", lead.rooftopId);
  const stage = opportunity.data?.stage ?? view?.stage;
  const opportunityState =
    !readsCustomers || customer.data === undefined
      ? ({ known: false } as const)
      : view === undefined
        ? ({ known: true, id: undefined } as const)
        : ({ known: true, id: view.id, open: stage !== undefined && isOpenStage(stage), sold: stage === "Sold" } as const);
  const leadClosed = lead.status === "Bad" || lead.status === "Lost";
  const reloadCustomer = () => void customer.refetch();

  let workspace;
  if (!readsCustomers) {
    workspace = <p className={styles.line}>{words.noCustomer}</p>;
  } else if (customer.data === undefined) {
    workspace = customer.isError ? (
      <ErrorState title={words.customerFailed} detail={crmErrorMessage(customer.error)} onRetry={reloadCustomer} />
    ) : (
      <Spinner label={words.customerLoading} showLabel />
    );
  } else {
    workspace = <LeadWorkspace lead={lead} read={customer.data} reload={reloadCustomer} />;
  }

  return (
    <div className={styles.page}>
      <CrmPageHeader
        title={lead.customerDisplayName ?? customerWords.noName}
        documentTitle={words.documentTitle}
        showZoneLine={false}
        className={styles.header}
        actions={
          <>
            {readsCustomers && (
              <Link to={paths.crm.customer(lead.customerId)} className={styles.customerLink}>
                {words.openCustomer}
              </Link>
            )}
            <CustomerVisitAction store={store} customer={{ id: lead.customerId, name: lead.customerDisplayName ?? customerWords.noName }} />
          </>
        }
      >
        <p className={styles.subline}>{words.atStore(storeName)}</p>
        {zoneLine !== undefined && <p className={styles.subline}>{zoneLine}</p>}
      </CrmPageHeader>
      <div className={styles.layout}>
        <section aria-labelledby={panelHeadingId} className={styles.panel}>
          <h2 id={panelHeadingId} ref={panelHeadingRef} tabIndex={-1} className={styles.heading}>
            {words.heading}
          </h2>
          <LeadStatusControl lead={lead} canWork={canWork} opportunity={opportunityState} />
          <LeadFacts lead={lead} zone={zone} storeName={storeName} people={people.data} peopleFailed={people.isError} />
          {canAssign && (
            <div className={styles.actions}>
              <Button
                ref={assignRef}
                variant="secondary"
                onClick={() => {
                  setAssigning(true);
                }}
              >
                {lead.assignedUserId === null ? words.assign : words.reassign}
              </Button>
            </div>
          )}
          {opportunityState.known && (
            <StageControl view={view} detail={opportunity.data} canMove={canWork && !leadClosed} customerId={lead.customerId} />
          )}
        </section>
        <div className={styles.workspace}>{workspace}</div>
      </div>
      {assigning && (
        <AssignLeadDialog
          lead={lead}
          storeName={storeName}
          onClose={() => {
            setAssigning(false);
          }}
          // The Assign button can be gone (the lead was closed meanwhile): then the lead panel's heading (Task 13 review m2).
          returnFocusTo={() => assignRef.current ?? panelHeadingRef.current}
        />
      )}
    </div>
  );
}

/**
 * A lead's page (design 5.2 screen 3, `/crm/leads/:leadId`, admitted by `lead.read` at any store): the lead's own panel (status and its
 * moves, facts, who has it, its opportunity's stage) and the customer's workspace acting for the lead's store. Addressed by the lead's id
 * only; the document title is "Lead", never the customer's name. Everything is judged by the lead's own store, never by the store
 * selected in the menu, which changes only when the person follows the lead's customer to the showroom of that store. A lead the server does not find for this person (404) shows the area's not-found page.
 */
export function LeadPage() {
  const { leadId } = useParams();
  if (!isRecordId(leadId)) return <NotFoundPage />;
  return <LeadRecordPage key={leadId.toLowerCase()} id={leadId} />;
}
