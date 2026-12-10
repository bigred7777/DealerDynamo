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
  welcome: "/welcome",
  dealers: "/dealers",
  newDealer: "/dealers/new",
  dealer: "/dealers/:tenantId",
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
  welcome: "/welcome",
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
} as const;

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Whether a route's `:tenantId` is a tenant id (a UUID). Anything else gets the not-found page, without asking the API. */
export function isTenantId(value: string | undefined): value is string {
  return value !== undefined && uuid.test(value);
}
