/**
 * The app's page addresses. Build links and navigation targets with these, never by hand, so a route can move in one place.
 * The route table (`routes.tsx`) uses `routePatterns` for the same paths. No path ends in a segment with a dot, and none starts with
 * a server-owned segment (`/api`, `/ops`, `/openapi`, `/intake`, `/webhooks`, `/u`, `/health`, `/hubs`).
 */

/** The tabs of a dealer's page, as the last path segment. */
export type DealerTab = "texting" | "email" | "limits" | "settings";

/** The tabs in the order the dealer page shows them, with their names. */
export const dealerTabs: readonly { tab: DealerTab; label: string }[] = [
  { tab: "texting", label: "Texting" },
  { tab: "email", label: "Email" },
  { tab: "limits", label: "Contract limits" },
  { tab: "settings", label: "Settings" },
];

/**
 * The dealer administration area's pages (Plan 7), in menu order: the overview at the area's root, then seven pages, each with its
 * path segment and its name (the menu entry, the page's h1 and its document title). The area is reached two ways, written once:
 * a dealership administrator at `/admin/...` (`paths.admin`), staff viewing as the dealer at `/view-as/:tenantId/...`
 * (`paths.viewAs(tenantId)`). Both trees, and the area's routes, are built from this one table, so they cannot drift.
 */
export type AdminPage = "overview" | "people" | "onboarding" | "providers" | "settings" | "limits" | "usage" | "history";

export const adminPages: readonly { page: AdminPage; segment: string; label: string }[] = [
  { page: "overview", segment: "", label: "Overview" },
  { page: "people", segment: "people", label: "People" },
  { page: "onboarding", segment: "onboarding", label: "Onboarding progress" },
  { page: "providers", segment: "providers", label: "Messaging providers" },
  { page: "settings", segment: "settings", label: "Messaging settings" },
  { page: "limits", segment: "limits", label: "Contract and limits" },
  { page: "usage", segment: "usage", label: "Usage" },
  { page: "history", segment: "history", label: "History" },
];

/** The name of an area page. */
export function adminPageLabel(page: AdminPage): string {
  return adminPages.find((entry) => entry.page === page)?.label ?? "";
}

/**
 * The concrete addresses of the area's pages under `base` (no trailing slash), and the People pages that are not in the menu (user
 * management): inviting a person, and one person's page (by user id, encoded).
 */
export type AdminAreaPaths = Readonly<Record<AdminPage, string>> & {
  readonly invitePerson: string;
  readonly person: (userId: string) => string;
};

function adminAreaPaths(base: string): AdminAreaPaths {
  const entries = adminPages.map(({ page, segment }) => [page, segment === "" ? base : `${base}/${segment}`] as const);
  const pages = Object.fromEntries(entries) as Record<AdminPage, string>;
  return {
    ...pages,
    invitePerson: `${pages.people}/invite`,
    person: (userId: string) => `${pages.people}/${encodeURIComponent(userId)}`,
  };
}

/** The dealership administrator's own area. */
const adminPaths = adminAreaPaths("/admin");

/** Route patterns, as written in the route table. */
export const routePatterns = {
  home: "/",
  signIn: "/sign-in",
  twoFactor: "/sign-in/two-factor",
  recovery: "/sign-in/recovery",
  authenticator: "/account/authenticator",
  forgotPassword: "/account/forgot-password",
  resetPassword: "/account/reset-password",
  acceptInvite: "/account/accept-invite",
  /** The old start page of dealership users: now sends each person to their own start page. */
  welcome: "/welcome",
  dealers: "/dealers",
  newDealer: "/dealers/new",
  dealer: "/dealers/:tenantId",
  /** The staff console's dealer chat (chat plan Task 9): the inbox, and one dealership's support conversation. */
  staffChat: "/chats",
  staffChatDealer: "/chats/:tenantId",
  /** The dealership's chat area (chat plan Task 8); its pages are the children below. */
  chat: "/chat",
  chatColleague: "colleagues/:userId",
  chatSupport: "support",
  /** The dealer administration area (its pages are the children, from `adminPages`). */
  admin: "/admin",
  /** The same area while staff view as the dealer (Plan 7 Task 10). */
  viewAs: "/view-as/:tenantId",
  /** Inside the area (both trees), relative to it: inviting a person and one person's page (user management Task 5 mounts them). */
  adminInvitePerson: "people/invite",
  adminPerson: "people/:userId",
  /** The CRM area (CRM daily work Task 7); its pages are the children below, relative to it. */
  crm: "/crm",
  crmLeads: "leads",
  crmNewLead: "leads/new",
  crmLead: "leads/:leadId",
  crmCustomers: "customers",
  crmNewCustomer: "customers/new",
  crmCustomer: "customers/:customerId",
  crmTasks: "tasks",
  crmAppointments: "appointments",
  crmShowroom: "showroom",
  crmDashboard: "dashboard",
} as const;

const dealerPath = (tenantId: string) => `/dealers/${encodeURIComponent(tenantId)}`;

/**
 * Where an onboarding wizard tab (texting, email) is opened: the brand unit (`brand`: a store id, or left out for the whole group),
 * the store (`store`) and the step (`step`, a step id of the tab's step catalog). Each is a query parameter, left out when not given.
 * The tab checks every value against what the dealer has and ignores one it does not know.
 */
export interface WizardView {
  brand?: string | undefined;
  store?: string | undefined;
  step?: string | undefined;
}

/** The query parameter names of `WizardView`, for the pages that read them. */
export const wizardParams = { brand: "brand", store: "store", step: "step" } as const;

function wizardQuery(view: WizardView | undefined): string {
  if (view === undefined) return "";
  const query = new URLSearchParams();
  for (const name of ["brand", "store", "step"] as const) {
    const value = view[name];
    if (value !== undefined && value !== "") query.set(wizardParams[name], value);
  }
  const text = query.toString();
  return text === "" ? "" : `?${text}`;
}

/** Concrete addresses. A tenant id is encoded, so an odd value cannot change the path's shape. */
export const paths = {
  home: "/",
  signIn: "/sign-in",
  /** The sign-in code step. */
  twoFactor: "/sign-in/two-factor",
  /** The recovery code step. */
  recovery: "/sign-in/recovery",
  /** Setting up the authenticator app (enrolment). */
  authenticator: "/account/authenticator",
  forgotPassword: "/account/forgot-password",
  /** The page the password-reset email links to (the API's `Account:PasswordResetUrl`). */
  resetPassword: "/account/reset-password",
  /** The page the invitation email links to (the API's `Account:InviteUrl`). */
  acceptInvite: "/account/accept-invite",
  dealers: "/dealers",
  newDealer: "/dealers/new",
  /** A dealer's page; it opens on the texting tab. */
  dealer: dealerPath,
  dealerTab: (tenantId: string, tab: DealerTab) => `${dealerPath(tenantId)}/${tab}`,
  /** The texting tab; with `view`, opened on that brand unit, store and step (see `WizardView`). */
  dealerTexting: (tenantId: string, view?: WizardView) => `${dealerPath(tenantId)}/texting${wizardQuery(view)}`,
  /** The email tab; with `view`, opened on that store and step (see `WizardView`). */
  dealerEmail: (tenantId: string, view?: WizardView) => `${dealerPath(tenantId)}/email${wizardQuery(view)}`,
  dealerLimits: (tenantId: string) => `${dealerPath(tenantId)}/limits`,
  /** The settings tab; with `rooftopId`, opened on that store's settings (`?store=`; the tab ignores a store not of this dealer). */
  dealerSettings: (tenantId: string, rooftopId?: string) =>
    `${dealerPath(tenantId)}/settings${rooftopId === undefined ? "" : `?${new URLSearchParams({ store: rooftopId }).toString()}`}`,
  /** The staff console's dealer chat (chat plan Task 9): the inbox of dealerships, and one dealership's support conversation. */
  staffChat: {
    inbox: "/chats",
    dealer: (tenantId: string) => `/chats/${encodeURIComponent(tenantId)}`,
  },
  /** The dealer administration area, as a dealership administrator opens it: `paths.admin.overview` is `/admin`. */
  admin: adminPaths,
  /** The same area while staff view as the dealer `tenantId`: `/view-as/{tenantId}`, `/view-as/{tenantId}/providers`, ... */
  viewAs: (tenantId: string): AdminAreaPaths => adminAreaPaths(`/view-as/${encodeURIComponent(tenantId)}`),
  /**
   * The dealership's chat area (chat plan Task 8): the colleague list, the conversation with one colleague (by their user id only, also
   * for a colleague who is no longer active) and the DealerDynamo support conversation.
   */
  chat: {
    home: "/chat",
    colleague: (userId: string) => `/chat/colleagues/${encodeURIComponent(userId)}`,
    support: "/chat/support",
  },
  /**
   * The CRM area (CRM daily work Task 7; design 5.1): My day at its root, then the lists and one record's page. Records are addressed by
   * id only (encoded): never a name, an address, a number or a search text.
   */
  crm: {
    home: "/crm",
    leads: "/crm/leads",
    newLead: "/crm/leads/new",
    lead: (leadId: string) => `/crm/leads/${encodeURIComponent(leadId)}`,
    customers: "/crm/customers",
    newCustomer: "/crm/customers/new",
    customer: (customerId: string) => `/crm/customers/${encodeURIComponent(customerId)}`,
    tasks: "/crm/tasks",
    appointments: "/crm/appointments",
    showroom: "/crm/showroom",
    dashboard: "/crm/dashboard",
  },
} as const;

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Whether a route's `:tenantId` is a tenant id (a UUID). Anything else gets the not-found page, without asking the API. */
export function isTenantId(value: string | undefined): value is string {
  return value !== undefined && uuid.test(value);
}

/** Whether a route's `:userId` is a user id (a UUID), as `isTenantId`. */
export function isUserId(value: string | undefined): value is string {
  return value !== undefined && uuid.test(value);
}

/** Whether a route's record id (`:leadId`, `:customerId`, ...) is a record id (a UUID), as `isTenantId`. */
export function isRecordId(value: string | undefined): value is string {
  return value !== undefined && uuid.test(value);
}
