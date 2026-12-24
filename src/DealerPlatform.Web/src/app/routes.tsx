import type { ReactNode } from "react";
import type { RouteObject } from "react-router";
import { AdminHomePage } from "../features/admin/AdminHomePage";
import { AdminLimitsPage } from "../features/admin/limits/AdminLimitsPage";
import { HistoryPage } from "../features/admin/history/HistoryPage";
import { InvitePersonPage } from "../features/admin/people/InvitePersonPage";
import { PeoplePage } from "../features/admin/people/PeoplePage";
import { PersonPage } from "../features/admin/people/PersonPage";
import { UsagePage } from "../features/admin/usage/UsagePage";
import { OnboardingProgressPage } from "../features/admin/onboarding/OnboardingProgressPage";
import { ProvidersPage } from "../features/admin/providers/ProvidersPage";
import { AdminSettingsPage } from "../features/admin/settings/AdminSettingsPage";
import { AdminShell } from "../features/admin/area/AdminShell";
import { DealerAdminProvider } from "../features/admin/area/DealerAdminProvider";
import { AcceptInvitePage } from "../features/auth/AcceptInvitePage";
import { AdminChatEntry } from "../features/chat/dealer/AdminChatEntry";
import { ChatShell } from "../features/chat/dealer/ChatShell";
import { ColleaguesPage } from "../features/chat/dealer/ColleaguesPage";
import { DealershipLayout } from "../features/chat/dealer/DealershipLayout";
import { DirectPage } from "../features/chat/dealer/DirectPage";
import { SupportPage } from "../features/chat/dealer/SupportPage";
import { DealerChatPage } from "../features/chat/staff/DealerChatPage";
import { InboxPage } from "../features/chat/staff/InboxPage";
import { AppointmentsPage } from "../features/crm/appointments/AppointmentsPage";
import { CrmAreaProvider } from "../features/crm/area/CrmAreaProvider";
import { CrmEntry } from "../features/crm/area/CrmEntry";
import { CrmHome } from "../features/crm/area/CrmHome";
import { CrmPageGuard } from "../features/crm/area/CrmPageGuard";
import { crmPageRules, type CrmPageName } from "../features/crm/area/crmPages";
import { CrmShell } from "../features/crm/area/CrmShell";
import { CustomerPage } from "../features/crm/customers/CustomerPage";
import { CustomersPage } from "../features/crm/customers/CustomersPage";
import { DashboardPage } from "../features/crm/dashboard/DashboardPage";
import { NewCustomerPage } from "../features/crm/customers/NewCustomerPage";
import { LeadPage } from "../features/crm/leads/LeadPage";
import { LeadsPage } from "../features/crm/leads/LeadsPage";
import { NewLeadPage } from "../features/crm/leads/NewLeadPage";
import { ShowroomPage } from "../features/crm/showroom/ShowroomPage";
import { TasksPage } from "../features/crm/tasks/TasksPage";
import { EnrollAuthenticatorPage } from "../features/auth/EnrollAuthenticatorPage";
import { ForgotPasswordPage } from "../features/auth/ForgotPasswordPage";
import { RecoveryPage } from "../features/auth/RecoveryPage";
import { ResetPasswordPage } from "../features/auth/ResetPasswordPage";
import { SignInPage } from "../features/auth/SignInPage";
import { TwoFactorPage } from "../features/auth/TwoFactorPage";
import { CreateDealerPage } from "../features/dealers/CreateDealerPage";
import { DealerLayout } from "../features/dealers/DealerLayout";
import { DealerListPage } from "../features/dealers/DealerListPage";
import { ContractLimitsPage } from "../features/limits/ContractLimitsPage";
import { TextingWizardPage } from "../features/onboarding/texting/TextingWizardPage";
import { EmailWizardPage } from "../features/onboarding/email/EmailWizardPage";
import { SettingsPage } from "../features/settings/SettingsPage";
import { ViewAsRoute } from "../features/viewas/ViewAsRoute";
import { HomeRedirect } from "./HomeRedirect";
import { NotFoundRoute } from "./NotFoundPage";
import { NotFoundPage } from "./NotFoundPage";
import { adminPages, routePatterns, type AdminPage } from "./paths";
import { RequireCrmUser, RequireDealerAdmin, RequireDealershipUser, RequireStaff } from "./RequireStaff";
import { DealerHomeRedirect } from "./RequireTenantId";
import { Shell } from "./Shell";

/**
 * The staff console's pages: rendered inside `RequireStaff` and the `Shell`. `/dealers` is the dealer list (Task 8), `/dealers/new`
 * creates one (Task 9), `/dealers/:tenantId` is a dealer's page (Task 10: `DealerLayout`, which checks the id, shows the header and
 * renders the tab below). Tasks 11 to 15 replace the tab placeholders here with their pages. `/chats` and `/chats/:tenantId` are dealer
 * chat (chat plan Task 9). Build links with `paths`.
 */
export const staffRoutes: RouteObject[] = [
  { path: routePatterns.dealers, element: <DealerListPage /> },
  { path: routePatterns.newDealer, element: <CreateDealerPage /> },
  {
    path: routePatterns.dealer,
    element: <DealerLayout />,
    children: [
      { index: true, element: <DealerHomeRedirect /> },
      { path: "texting", element: <TextingWizardPage /> },
      { path: "email", element: <EmailWizardPage /> },
      { path: "limits", element: <ContractLimitsPage /> },
      { path: "settings", element: <SettingsPage /> },
    ],
  },
  // Dealer chat (chat plan Task 9): the inbox of dealerships, and one dealership's support conversation.
  { path: routePatterns.staffChat, element: <InboxPage /> },
  { path: routePatterns.staffChatDealer, element: <DealerChatPage /> },
];

/**
 * The dealer administration area's page elements, one per page of `adminPages` (the type requires every page). The route, the menu entry,
 * the h1 and the title come from `adminPages`; each page starts at h2.
 */
export const adminPageElements: Readonly<Record<AdminPage, ReactNode>> = {
  overview: <AdminHomePage />,
  people: <PeoplePage />,
  onboarding: <OnboardingProgressPage />,
  providers: <ProvidersPage />,
  settings: <AdminSettingsPage />,
  limits: <AdminLimitsPage />,
  usage: <UsagePage />,
  history: <HistoryPage />,
};

/**
 * The area's child routes, built from `adminPages` (the overview is the index), the two People pages that are not in the menu (inviting a
 * person, one person's page; they render their own h1), plus a not-found page inside the area for any other address under it. Mounted
 * under `/admin` and under `/view-as/:tenantId`.
 */
export const adminAreaRoutes: RouteObject[] = [
  ...adminPages.map(({ page, segment }): RouteObject =>
    segment === "" ? { index: true, element: adminPageElements[page] } : { path: segment, element: adminPageElements[page] },
  ),
  { path: routePatterns.adminInvitePerson, element: <InvitePersonPage /> },
  { path: routePatterns.adminPerson, element: <PersonPage /> },
  { path: "*", element: <NotFoundPage /> },
];

/** The dealership's chat area (`/chat`): colleagues, one colleague's conversation, support, and a not-found page inside the area. */
export const chatAreaRoutes: RouteObject[] = [
  { index: true, element: <ColleaguesPage /> },
  { path: routePatterns.chatColleague, element: <DirectPage /> },
  { path: routePatterns.chatSupport, element: <SupportPage /> },
  { path: "*", element: <NotFoundPage /> },
];

/** The routes of each CRM page below its guard, by page (`crmPageRules`). My day is the area's root, decided by `CrmHome`. */
export type CrmPageRoutes = Partial<Record<Exclude<CrmPageName, "myDay">, RouteObject[]>>;

/** Every page with a rule except My day (the area's root, decided by `CrmHome`): a rule added to `crmPageRules` is guarded at once. */
const guardedCrmPages = (Object.keys(crmPageRules) as CrmPageName[]).filter(
  (page): page is Exclude<CrmPageName, "myDay"> => page !== "myDay",
);

/**
 * The CRM area's routes (`/crm`): My day at its root for a person with `lead.read` at the selected store (`CrmHome` sends anyone else
 * on to Customers); each page's routes inside a `CrmPageGuard` layout route, so a person the page's rule (the same as its menu entry's)
 * refuses gets the area's not-found page on a direct visit, never a page that answers 403; and the not-found page for any other address.
 */
export function crmAreaRoutesWith(pages: CrmPageRoutes): RouteObject[] {
  return [
    { index: true, element: <CrmHome /> },
    ...guardedCrmPages.map((page): RouteObject => ({ element: <CrmPageGuard page={page} />, children: pages[page] ?? [] })),
    { path: "*", element: <NotFoundPage /> },
  ];
}

/**
 * The app's CRM pages. Screen tasks add their routes under their page's rule, for example
 * `leads: [{ path: routePatterns.crmLeads, element: <LeadsPage /> }]`, `lead: [{ path: routePatterns.crmLead, element: <LeadPage /> }]`
 * and `newLead: [{ path: routePatterns.crmNewLead, element: <NewLeadPage /> }]`. A record page shows the area's not-found page itself
 * when the API answers 404 for its record.
 */
export const crmAreaRoutes: RouteObject[] = crmAreaRoutesWith({
  customers: [
    { path: routePatterns.crmCustomers, element: <CustomersPage /> },
    { path: routePatterns.crmCustomer, element: <CustomerPage /> },
  ],
  newCustomer: [{ path: routePatterns.crmNewCustomer, element: <NewCustomerPage /> }],
  leads: [{ path: routePatterns.crmLeads, element: <LeadsPage /> }],
  newLead: [{ path: routePatterns.crmNewLead, element: <NewLeadPage /> }],
  lead: [{ path: routePatterns.crmLead, element: <LeadPage /> }],
  tasks: [{ path: routePatterns.crmTasks, element: <TasksPage /> }],
  appointments: [{ path: routePatterns.crmAppointments, element: <AppointmentsPage /> }],
  showroom: [{ path: routePatterns.crmShowroom, element: <ShowroomPage /> }],
  dashboard: [{ path: routePatterns.crmDashboard, element: <DashboardPage /> }],
});

/**
 * The CRM area's element: its guard, its state (store, clock, zones) and its shell, with the way into chat. Tests pass a fixed clock and
 * viewer zone (`src/test/crmArea.tsx`).
 */
export function crmAreaElement(options: { now?: () => Date; viewerZone?: string } = {}): ReactNode {
  return (
    <RequireCrmUser>
      <CrmAreaProvider {...options}>
        <CrmShell chatEntry={<AdminChatEntry />} />
      </CrmAreaProvider>
    </RequireCrmUser>
  );
}

/**
 * The app's route table, rendered by `AppRoutes` (App.tsx) with `useRoutes` inside `AuthProvider`. A plain array. No path may end
 * in a segment with a dot (the server treats those as files), and none may start with a server-owned segment (`/api`, `/ops`, ...).
 * The sign-in and account pages are listed in `isAuthPath` (returnPath.ts), which keeps them out of return paths.
 *
 * Unknown addresses get the not-found page: inside the shell for staff, on its own for everyone else.
 */
export const routes: RouteObject[] = [
  { path: routePatterns.home, element: <HomeRedirect /> },
  { path: routePatterns.signIn, element: <SignInPage /> },
  { path: routePatterns.twoFactor, element: <TwoFactorPage /> },
  { path: routePatterns.recovery, element: <RecoveryPage /> },
  { path: routePatterns.authenticator, element: <EnrollAuthenticatorPage /> },
  { path: routePatterns.forgotPassword, element: <ForgotPasswordPage /> },
  { path: routePatterns.resetPassword, element: <ResetPasswordPage /> },
  { path: routePatterns.acceptInvite, element: <AcceptInvitePage /> },
  // The old start page of dealership users: each person to their own start page now.
  { path: routePatterns.welcome, element: <HomeRedirect /> },
  {
    // The dealership areas (chat, CRM and administration), under one layout that keeps the user's status and the unread counts live across them.
    element: (
      <RequireDealershipUser>
        <DealershipLayout />
      </RequireDealershipUser>
    ),
    children: [
      { path: routePatterns.chat, element: <ChatShell />, children: chatAreaRoutes },
      { path: routePatterns.crm, element: crmAreaElement(), children: crmAreaRoutes },
      {
        path: routePatterns.admin,
        element: (
          <RequireDealerAdmin>
            <DealerAdminProvider>
              <AdminShell crmEntry={<CrmEntry />} chatEntry={<AdminChatEntry />} />
            </DealerAdminProvider>
          </RequireDealerAdmin>
        ),
        children: adminAreaRoutes,
      },
    ],
  },
  {
    // Staff viewing a dealer's area as the dealer (Task 10): the same pages, outside the staff shell, under the view's banner.
    path: routePatterns.viewAs,
    element: (
      <RequireStaff>
        <ViewAsRoute />
      </RequireStaff>
    ),
    children: adminAreaRoutes,
  },
  {
    element: (
      <RequireStaff>
        <Shell />
      </RequireStaff>
    ),
    children: staffRoutes,
  },
  { path: "*", element: <NotFoundRoute /> },
];
