import type { RouteObject } from "react-router";
import { AcceptInvitePage } from "../features/auth/AcceptInvitePage";
import { EnrollAuthenticatorPage } from "../features/auth/EnrollAuthenticatorPage";
import { ForgotPasswordPage } from "../features/auth/ForgotPasswordPage";
import { RecoveryPage } from "../features/auth/RecoveryPage";
import { ResetPasswordPage } from "../features/auth/ResetPasswordPage";
import { SignInPage } from "../features/auth/SignInPage";
import { TwoFactorPage } from "../features/auth/TwoFactorPage";
import { DealersPlaceholder, HomeRedirect, WelcomePlaceholder } from "./placeholders";

/**
 * The app's route table, rendered by `AppRoutes` (App.tsx) with `useRoutes` inside `AuthProvider`. A plain array: Task 7 adds the
 * console's shell and pages here and replaces the placeholders. No path may end in a segment with a dot (the server treats those as
 * files). The sign-in and account pages are listed in `isAuthPath` (returnPath.ts), which keeps them out of return paths.
 */
export const routes: RouteObject[] = [
  { path: "/", element: <HomeRedirect /> },
  { path: "/sign-in", element: <SignInPage /> },
  { path: "/sign-in/two-factor", element: <TwoFactorPage /> },
  { path: "/sign-in/recovery", element: <RecoveryPage /> },
  { path: "/account/authenticator", element: <EnrollAuthenticatorPage /> },
  { path: "/account/forgot-password", element: <ForgotPasswordPage /> },
  { path: "/account/reset-password", element: <ResetPasswordPage /> },
  { path: "/account/accept-invite", element: <AcceptInvitePage /> },
  // Placeholders for Task 7: where each kind of account lands after signing in.
  { path: "/dealers", element: <DealersPlaceholder /> },
  { path: "/welcome", element: <WelcomePlaceholder /> },
];
