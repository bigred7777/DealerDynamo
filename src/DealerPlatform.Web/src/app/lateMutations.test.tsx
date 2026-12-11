import { useQuery, useQueryClient } from "@tanstack/react-query";
import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it, vi } from "vitest";
import { api } from "../api/client";
import { toApiError } from "../api/problem";
import { useAppMutation } from "../api/useAppMutation";
import { fakeAccountServer, fakeEmail, fakePassword, fakeTotp } from "../test/fakeAccount";
import { problemResponse } from "../test/handlers";
import { renderApp } from "../test/renderApp";
import { withRouteElement } from "../test/routeTable";
import { server } from "../test/server";
import { appSettled } from "../test/settled";
import { useToast } from "../ui";
import { routes } from "./routes";

type Rows = { items: string[] };

/** A promise the test settles when it chooses, made before the mutation starts. */
function deferred<T>() {
  let resolve: (value: T) => void = () => undefined;
  let reject: (error: unknown) => void = () => undefined;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

async function signInWithCode(email: string) {
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText(/^Email address/), email);
  await user.type(screen.getByLabelText(/^Password/), fakePassword);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
  await user.click(screen.getByRole("button", { name: "Continue" }));
}

/** Staff account A signed in; `nextAccount()` signs A out and B in. /ops/tenants answers each account's own rows. */
function twoAccounts() {
  const rows: Record<string, string[]> = { "test-operator-a": ["test-row-a"], "test-operator-b": ["test-row-b"] };
  let account = "test-operator-a";
  const first = fakeAccountServer({ kind: "staff", session: "full", accountId: "test-operator-a" });
  const tenants = (fake: { state: { session: string } }) =>
    http.get("/ops/tenants", () =>
      fake.state.session === "full"
        ? HttpResponse.json({ items: rows[account] ?? [] })
        : problemResponse(401, "unauthenticated", "Sign-in required."),
    );
  server.use(tenants(first), ...first.handlers);
  return {
    async signOutAndSignInAsB() {
      await userEvent.setup().click(screen.getByRole("button", { name: "Sign out" }));
      await screen.findByLabelText(/^Email address/);
      const second = fakeAccountServer({ kind: "staff", accountId: "test-operator-b" });
      account = "test-operator-b";
      server.use(tenants(second), ...second.handlers);
      await signInWithCode(fakeEmail.staff);
      expect(await screen.findByText("test-row-b")).toBeInTheDocument();
    },
  };
}

function useTenants() {
  return useQuery({
    queryKey: ["tenants"],
    queryFn: async () => {
      const { data, error, response } = await api.GET("/ops/tenants");
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data as unknown as Rows;
    },
  });
}

/** Lets every answer arrive and what it sets off settle (no request in flight, none new). */
async function flush() {
  await appSettled();
}

describe("late mutation results", () => {
  it("a save that succeeds after the session ended writes nothing and calls no callback", async () => {
    const accounts = twoAccounts();
    const save = deferred<Rows>();
    const onSuccess = vi.fn();
    const onError = vi.fn();
    const onSettled = vi.fn();
    function SavingPage() {
      const queryClient = useQueryClient();
      const tenants = useTenants();
      const mutation = useAppMutation({
        mutationFn: () => save.promise,
        onSuccess: (data) => {
          onSuccess();
          queryClient.setQueryData(["tenants"], data);
        },
        onError,
        onSettled,
      });
      return (
        <>
          <h1>Dealers</h1>
          <p>{tenants.data?.items.join(", ") ?? "Loading dealers"}</p>
          <button type="button" onClick={() => { mutation.mutate(); }}>
            Test save
          </button>
        </>
      );
    }
    const app = renderApp("/dealers", undefined, { routes: withRouteElement(routes, "/dealers", <SavingPage />) });
    expect(await screen.findByText("test-row-a")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Test save" }));
    await accounts.signOutAndSignInAsB();

    await act(async () => {
      save.resolve({ items: ["test-late-row-a"] });
      await Promise.resolve();
    });
    await flush();
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).not.toHaveBeenCalled();
    expect(onSettled).not.toHaveBeenCalled();
    expect(app.queryClient.getQueryData(["tenants"])).toEqual({ items: ["test-row-b"] });
    expect(screen.queryByText(/test-late-row-a/)).not.toBeInTheDocument();
  });

  it("an optimistic update rolled back after the session ended leaves the next account's cache untouched", async () => {
    const accounts = twoAccounts();
    const save = deferred<Rows>();
    const onError = vi.fn();
    function OptimisticPage() {
      const queryClient = useQueryClient();
      const tenants = useTenants();
      const mutation = useAppMutation({
        mutationFn: () => save.promise,
        onMutate: () => {
          const previous = queryClient.getQueryData<Rows>(["tenants"]);
          queryClient.setQueryData<Rows>(["tenants"], { items: ["test-optimistic-a"] });
          return { previous };
        },
        onError: (_error, _variables, context) => {
          onError();
          queryClient.setQueryData(["tenants"], context?.previous);
        },
      });
      return (
        <>
          <h1>Dealers</h1>
          <p>{tenants.data?.items.join(", ") ?? "Loading dealers"}</p>
          <button type="button" onClick={() => { mutation.mutate(); }}>
            Test save
          </button>
        </>
      );
    }
    const app = renderApp("/dealers", undefined, { routes: withRouteElement(routes, "/dealers", <OptimisticPage />) });
    expect(await screen.findByText("test-row-a")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Test save" }));
    expect(await screen.findByText("test-optimistic-a")).toBeInTheDocument();
    await accounts.signOutAndSignInAsB();

    await act(async () => {
      save.reject(new Error("test: the save failed"));
      await Promise.resolve();
    });
    await flush();
    expect(onError).not.toHaveBeenCalled();
    expect(app.queryClient.getQueryData(["tenants"])).toEqual({ items: ["test-row-b"] });
    expect(screen.queryByText("test-row-a")).not.toBeInTheDocument();
  });

  it("a request that fails late (500) after sign-out calls no onError or onSettled and shows no toast", async () => {
    const accounts = twoAccounts();
    const answer = deferred<undefined>();
    server.use(
      http.post("/ops/tenants", async () => {
        await answer.promise;
        return problemResponse(500, "server-error", "Something went wrong.");
      }),
    );
    const onError = vi.fn();
    const onSettled = vi.fn();
    function SavingPage() {
      const toast = useToast();
      const tenants = useTenants();
      const mutation = useAppMutation({
        mutationFn: async () => {
          const { data, error, response } = await api.POST("/ops/tenants", { body: {} as never });
          if (!response.ok) throw toApiError(response, error);
          return data;
        },
        onError: () => {
          onError();
          toast.show("Could not save the dealer.", { tone: "bad" });
        },
        onSettled,
      });
      return (
        <>
          <h1>Dealers</h1>
          <p>{tenants.data?.items.join(", ") ?? "Loading dealers"}</p>
          <button type="button" onClick={() => { mutation.mutate(); }}>
            Test save
          </button>
        </>
      );
    }
    renderApp("/dealers", undefined, { routes: withRouteElement(routes, "/dealers", <SavingPage />) });
    expect(await screen.findByText("test-row-a")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Test save" }));
    await accounts.signOutAndSignInAsB();

    act(() => {
      answer.resolve(undefined);
    });
    await appSettled();
    expect(onError).not.toHaveBeenCalled();
    expect(onSettled).not.toHaveBeenCalled();
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
    expect(screen.queryByText(/Could not save/)).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("per-call callbacks of a component that stays mounted are silenced too, and a save in the new session works", async () => {
    const accounts = twoAccounts();
    const lateSuccess = deferred<string>();
    const lateFailure = deferred<string>();
    const calls: string[] = [];
    // Mounted beside the routes, so it outlives the session (its observers keep listening).
    function Persistent() {
      const succeeding = useAppMutation({ mutationFn: (value: string) => (value === "late" ? lateSuccess.promise : Promise.resolve(value)) });
      const failing = useAppMutation({ mutationFn: () => lateFailure.promise });
      return (
        <>
          <button
            type="button"
            onClick={() => {
              succeeding.mutate("late", {
                onSuccess: () => calls.push("late success: onSuccess"),
                onError: () => calls.push("late success: onError"),
                onSettled: () => calls.push("late success: onSettled"),
              });
              failing.mutate(undefined, {
                onSuccess: () => calls.push("late failure: onSuccess"),
                onError: () => calls.push("late failure: onError"),
                onSettled: () => calls.push("late failure: onSettled"),
              });
            }}
          >
            Test start saves
          </button>
          <button
            type="button"
            onClick={() => {
              succeeding.mutate("now", {
                onSuccess: (data) => calls.push(`new session: onSuccess ${data}`),
                onSettled: () => calls.push("new session: onSettled"),
              });
            }}
          >
            Test save now
          </button>
        </>
      );
    }
    function DealersPage() {
      const tenants = useTenants();
      return (
        <>
          <h1>Dealers</h1>
          <p>{tenants.data?.items.join(", ") ?? "Loading dealers"}</p>
        </>
      );
    }
    renderApp("/dealers", <Persistent />, { routes: withRouteElement(routes, "/dealers", <DealersPage />) });
    expect(await screen.findByText("test-row-a")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Test start saves" }));
    await accounts.signOutAndSignInAsB();

    await act(async () => {
      lateSuccess.resolve("test-late");
      lateFailure.reject(new Error("test: late failure"));
      await Promise.resolve();
    });
    await flush();
    expect(calls).toEqual([]);

    // A mutation started after signing in again is not affected.
    await userEvent.setup().click(screen.getByRole("button", { name: "Test save now" }));
    await waitFor(() => {
      expect(calls).toEqual(["new session: onSuccess now", "new session: onSettled"]);
    });
  });
});
