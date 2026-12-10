import type { RouteObject } from "react-router";
import { AcceptInvitePage } from "../features/auth/AcceptInvitePage";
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
import { DealerUserPlaceholderPage } from "../features/placeholder/DealerUserPlaceholderPage";
import { TextingWizardPage } from "../features/onboarding/texting/TextingWizardPage";
import { SettingsPage } from "../features/settings/SettingsPage";
import { DealerTabPlaceholderPage } from "../features/placeholder/StaffPlaceholderPage";
import { HomeRedirect } from "./HomeRedirect";
import { NotFoundRoute } from "./NotFoundPage";
import { routePatterns } from "./paths";
import { RequireDealerUser, RequireStaff } from "./RequireStaff";
import { DealerHomeRedirect } from "./RequireTenantId";
import { Shell } from "./Shell";

/**
 * The staff console's pages: rendered inside `RequireStaff` and the `Shell`. `/dealers` is the dealer list (Task 8), `/dealers/new`
 * creates one (Task 9), `/dealers/:tenantId` is a dealer's page (Task 10: `DealerLayout`, which checks the id, shows the header and
 * renders the tab below). Tasks 11 to 15 replace the tab placeholders here with their pages. Build links with `paths`.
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
      { path: "email", element: <DealerTabPlaceholderPage /> },
      { path: "limits", element: <ContractLimitsPage /> },
      { path: "settings", element: <SettingsPage /> },
    ],
  },
];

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
  {
    path: routePatterns.welcome,
    element: (
      <RequireDealerUser>
        <DealerUserPlaceholderPage />
      </RequireDealerUser>
    ),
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
