import { QueryClientProvider } from "@tanstack/react-query";
import { BrowserRouter, useRoutes } from "react-router";
import { queryClient } from "../api/queryClient";
import { AuthProvider } from "./AuthProvider";
import { routes } from "./routes";

/** The route table, rendered where the router and `AuthProvider` are available. */
export function AppRoutes() {
  return useRoutes(routes);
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
