import type { ReactElement, ReactNode } from "react";
import type { RouteObject } from "react-router";
import { AppRoutes } from "../app/App";
import { AuthProvider } from "../app/AuthProvider";
import { LocationProbe } from "./LocationProbe";
import { renderWithProviders, type RenderWithProvidersResult } from "./render";

export interface RenderAppResult extends RenderWithProvidersResult {
  /** The router's current location as path, query string and hash. */
  location: () => string;
  /** Every location the router has shown, in order. */
  locations: string[];
  /** The router state of the current location. */
  locationState: () => unknown;
  /** The router state of every location in `locations`, in the same order. */
  states: unknown[];
}

export interface RenderAppOptions {
  /** A route table to render in place of the app's (see `withRouteElement`); default the app's own. */
  routes?: RouteObject[];
  /** Providers to put around the app (above the auth provider), such as the chat area's test clock. */
  wrap?: (app: ReactElement) => ReactElement;
}

/**
 * Renders the app's routes inside the auth provider, as the app does, starting at `route`. `extra` is rendered beside the routes.
 */
export function renderApp(route: string, extra?: ReactNode, { routes, wrap = (app) => app }: RenderAppOptions = {}): RenderAppResult {
  const locations: string[] = [];
  const states: unknown[] = [];
  let state: unknown = null;
  const onLocation = (location: string, locationState: unknown) => {
    locations.push(location);
    states.push(locationState);
    state = locationState;
  };
  const result = renderWithProviders(
    wrap(
      <AuthProvider>
        <AppRoutes {...(routes === undefined ? {} : { table: routes })} />
        <LocationProbe onLocation={onLocation} />
        {extra}
      </AuthProvider>,
    ),
    { route },
  );
  return { ...result, locations, states, location: () => locations.at(-1) ?? "", locationState: () => state };
}
