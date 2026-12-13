import { QueryClientProvider, type QueryClient } from "@tanstack/react-query";
import { render, type RenderResult } from "@testing-library/react";
import type { ReactElement } from "react";
import { MemoryRouter } from "react-router";
import { createQueryClient } from "../api/queryClient";
import { ToastProvider } from "../ui/Toast/Toast";

export interface RenderWithProvidersOptions {
  /** The app route to start at, with router state if given; default "/". */
  route?: string | { pathname: string; state: unknown };
}

export interface RenderWithProvidersResult extends RenderResult {
  /** The test's own query client (same retry rules as the app's, no delay between retries). */
  queryClient: QueryClient;
}

/** Renders `ui` as the app would: a fresh query client per test, a memory router at `route` and the toast provider. */
export function renderWithProviders(ui: ReactElement, { route = "/" }: RenderWithProvidersOptions = {}): RenderWithProvidersResult {
  const queryClient = createQueryClient({ retryDelay: 0 });
  const result = render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={[route]}>
        <ToastProvider>{ui}</ToastProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  );
  return { ...result, queryClient };
}
