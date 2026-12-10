import type { ReactNode } from "react";
import { AppRoutes } from "../app/App";
import { AuthProvider } from "../app/AuthProvider";
import { LocationProbe } from "./LocationProbe";
import { renderWithProviders, type RenderWithProvidersResult } from "./render";

export interface RenderAppResult extends RenderWithProvidersResult {
  /** The router's current location as path, query string and hash. */
  location: () => string;
  /** Every location the router has shown, in order. */
  locations: string[];
}

/** Renders the app's routes inside the auth provider, as the app does, starting at `route`. `extra` is rendered beside the routes. */
export function renderApp(route: string, extra?: ReactNode): RenderAppResult {
  const locations: string[] = [];
  const onLocation = (location: string) => {
    locations.push(location);
  };
  const result = renderWithProviders(
    <AuthProvider>
      <AppRoutes />
      <LocationProbe onLocation={onLocation} />
      {extra}
    </AuthProvider>,
    { route },
  );
  return { ...result, locations, location: () => locations.at(-1) ?? "" };
}
