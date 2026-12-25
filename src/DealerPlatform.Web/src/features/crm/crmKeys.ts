/**
 * The CRM area's query keys, all under `crmKeys.all` (["crm"]), so the realtime work of Task 9 can re-read the area at once. Ids are
 * lower-cased; filters are the list's own values (never a customer's name or a search text in a key that is logged anywhere: keys stay
 * in memory). The query cache is cleared on sign-out, so nothing is kept for the next person.
 */
const root = ["crm"] as const;
const id = (value: string) => value.toLowerCase();

export const crmKeys = {
  all: root,
  myDay: (storeId: string) => [...root, "myDay", id(storeId)] as const,
  leads: (storeId: string, filters: object) => [...root, "leads", id(storeId), filters] as const,
  lead: (leadId: string) => [...root, "lead", id(leadId)] as const,
  customers: (search: string, page: number) => [...root, "customers", search, page] as const,
  customer: (customerId: string) => [...root, "customer", id(customerId)] as const,
  timeline: (customerId: string) => [...root, "timeline", id(customerId)] as const,
  tasks: (filters: object) => [...root, "tasks", filters] as const,
  appointments: (filters: object) => [...root, "appointments", filters] as const,
  people: (storeId: string) => [...root, "people", id(storeId)] as const,
  sources: () => [...root, "sources"] as const,
  templates: (storeId: string, channel: string) => [...root, "templates", id(storeId), channel] as const,
  opportunity: (opportunityId: string) => [...root, "opportunity", id(opportunityId)] as const,
  /** The showroom (CRM showroom design 5.2): a store's up queue, its visits that have not ended, and the visits of one store day ("yyyy-MM-dd"). */
  upQueue: (storeId: string) => [...root, "upQueue", id(storeId)] as const,
  openVisits: (storeId: string) => [...root, "openVisits", id(storeId)] as const,
  /** When this page told a visit's salesperson that the customer waits (nothing the server answers). */
  /** Every call about one visit, whoever was told. */
  visitCalls: (visitId: string) => [...root, "visitCall", id(visitId)] as const,
  visitCall: (visitId: string, salespersonId: string) => [...root, "visitCall", id(visitId), id(salespersonId)] as const,
  showroomBoard: (storeId: string, day: string) => [...root, "showroomBoard", id(storeId), day] as const,
  /** Every day of a store's visits: a visit left open overnight is on an earlier day's list, so ending one can change any of them. */
  showroomBoards: (storeId: string) => [...root, "showroomBoard", id(storeId)] as const,
  dashboard: (storeId: string, from: string, to: string) => [...root, "dashboard", id(storeId), from, to] as const,
  /** Prefixes, for re-reading every query of a kind (live updates, `useCrmLive`): a store's lead lists, every lead, task and appointment list. */
  leadLists: (storeId: string) => [...root, "leads", id(storeId)] as const,
  /** Every page of every customer search (a write that changes a list row re-reads them). */
  customerLists: () => [...root, "customers"] as const,
  leadRecords: () => [...root, "lead"] as const,
  /** Every opportunity read (a booking or a visit moves a stage; the write does not say which opportunity). */
  opportunityRecords: () => [...root, "opportunity"] as const,
  /** Every store's lead lists. */
  allLeadLists: () => [...root, "leads"] as const,
  /** Every store's My day (a task is on My day at every store; a write re-reads them all). */
  myDays: () => [...root, "myDay"] as const,
  taskLists: () => [...root, "tasks"] as const,
  appointmentLists: () => [...root, "appointments"] as const,
};
