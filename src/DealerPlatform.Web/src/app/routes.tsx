import type { RouteObject } from "react-router";
import { AcceptInvitePage } from "../features/auth/AcceptInvitePage";
import { EnrollAuthenticatorPage } from "../features/auth/EnrollAuthenticatorPage";
import { ForgotPasswordPage } from "../features/auth/ForgotPasswordPage";
import { RecoveryPage } from "../features/auth/RecoveryPage";
import { ResetPasswordPage } from "../features/auth/ResetPasswordPage";
import { SignInPage } from "../features/auth/SignInPage";
import { TwoFactorPage } from "../features/auth/TwoFactorPage";
import { DealerListPage } from "../features/dealers/DealerListPage";
import { DealerUserPlaceholderPage } from "../features/placeholder/DealerUserPlaceholderPage";
import { DealerTabPlaceholderPage, StaffPlaceholderPage } from "../features/placeholder/StaffPlaceholderPage";
import { HomeRedirect } from "./HomeRedirect";
import { NotFoundRoute } from "./NotFoundPage";
import { paths, routePatterns } from "./paths";
import { RequireDealerUser, RequireStaff } from "./RequireStaff";
import { DealerHomeRedirect, RequireTenantId } from "./RequireTenantId";
import { Shell } from "./Shell";

/**
 * The staff console's pages: rendered inside `RequireStaff` and the `Shell`. `/dealers` is the dealer list (Task 8); Tasks 9 to 15
 * replace the placeholder elements here with their pages (and Task 10 replaces `RequireTenantId` with the dealer layout, keeping its
 * id check). Build links with `paths`.
 */
export const staffRoutes: RouteObject[] = [
  { path: routePatterns.dealers, element: <DealerListPage /> },
  {
    path: routePatterns.newDealer,
    element: <StaffPlaceholderPage title="New dealer" breadcrumb={[{ label: "Dealers", to: paths.dealers }, { label: "New dealer" }]} />,
  },
  {
    path: routePatterns.dealer,
    element: <RequireTenantId />,
    children: [
      { index: true, element: <DealerHomeRedirect /> },
      { path: "texting", element: <DealerTabPlaceholderPage tab="texting" /> },
      { path: "email", element: <DealerTabPlaceholderPage tab="email" /> },
      { path: "limits", element: <DealerTabPlaceholderPage tab="limits" /> },
      { path: "settings", element: <DealerTabPlaceholderPage tab="settings" /> },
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
