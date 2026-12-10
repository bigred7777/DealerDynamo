import { setupServer } from "msw/node";
import { handlers } from "./handlers";

/**
 * The mock API for every test, started in `setup.ts`. A request no handler answers fails the test that made it: the request
 * itself errors, and `setup.ts` fails the test after it ends. Add handlers per test with `server.use(...)`; they are reset after each test.
 */
export const server = setupServer(...handlers);

/** Requests no handler answered during the current test, as "METHOD /path" (never a query string, header or body). */
export const unhandledRequests: string[] = [];
