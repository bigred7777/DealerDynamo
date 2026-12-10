import { QueryClientProvider } from "@tanstack/react-query";
import { BrowserRouter, useRoutes, type RouteObject } from "react-router";
import { queryClient } from "../api/queryClient";
import { AuthProvider } from "./AuthProvider";
import { PageTitleProvider } from "./PageTitleProvider";
import { routes } from "./routes";

/**
 * The route table, rendered where the router and `AuthProvider` are available, with the page title mechanism around it. `table`
 * replaces the app's route table (tests only).
 */
export function AppRoutes({ table = routes }: { table?: RouteObject[] }) {
  const element = useRoutes(table);
  return <PageTitleProvider>{element}</PageTitleProvider>;
}

/** The whole app: query client, router, who is signed in, and the routes. `main.tsx` wraps it in `ToastProvider`. */
export function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BrowserRouter>
        <AuthProvider>
          <AppRoutes />
        </AuthProvider>
      </BrowserRouter>
    </QueryClientProvider>
  );
}
