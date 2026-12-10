import { QueryClientProvider, type QueryClient } from "@tanstack/react-query";
import { render, type RenderResult } from "@testing-library/react";
import type { ReactElement } from "react";
import { MemoryRouter } from "react-router";
import { createQueryClient } from "../api/queryClient";

export interface RenderWithProvidersOptions {
  /** The app route to start at; default "/". */
  route?: string;
}

export interface RenderWithProvidersResult extends RenderResult {
  /** The test's own query client (same retry rules as the app's, no delay between retries). */
  queryClient: QueryClient;
}

/** Renders `ui` as the app would: a fresh query client per test and a memory router at `route`. */
export function renderWithProviders(ui: ReactElement, { route = "/" }: RenderWithProvidersOptions = {}): RenderWithProvidersResult {
  const queryClient = createQueryClient({ retryDelay: 0 });
  const result = render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={[route]}>{ui}</MemoryRouter>
    </QueryClientProvider>,
  );
  return { ...result, queryClient };
}
