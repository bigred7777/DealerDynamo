import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../api/schema";
import { problemResponse } from "./handlers";

type MeResponse = components["schemas"]["MeResponse"];

/**
 * A fake of the API's sign-in endpoints and the two "who is signed in" probes, with one account and a session that changes the way
 * the server's does. Every value is made up: example.com addresses and obviously fake codes and keys.
 */
export type FakeSession = "none" | "twoFactorStep" | "restricted" | "full";

export interface FakeAccountOptions {
  kind: "staff" | "dealerUser";
  /** Whether the account already has an authenticator (then sign-in asks for a code). Default true. */
  enrolled?: boolean;
  /** Start with a session already open. Default "none". */
  session?: FakeSession;
  /** The account's id as the probes report it (operator account id or dealership user id). Defaults to the fixed fake ids. */
  accountId?: string;
  /** A dealership user who is their dealer's administrator (`isTenantAdmin`). Default false. Change it later through `state.admin`. */
  admin?: boolean;
  /**
   * The stores `/api/me` lists (each with its roles, permission codes and IANA time zone), in place of `fakeMe.rooftops`. CRM tests give
   * Salesperson stores this way; `fakeMe` itself holds no permission.
   */
  stores?: MeResponse["rooftops"];
}

export const fakeEmail = { staff: "staff.person@example.com", dealerUser: "dealer.person@example.com" } as const;
export const fakePassword = "test-password-1";
export const fakeTotp = "123456";
export const fakeRecoveryCode = "TEST1-CODE1";
export const fakeSharedKey = "TESTKEYTESTKEYTESTKEY234";
export const fakeAuthenticatorUri = `otpauth://totp/DealerPlatform:staff.person%40example.com?secret=${fakeSharedKey}&issuer=DealerPlatform&digits=6&period=30`;
export const fakeRecoveryCodes = Array.from({ length: 10 }, (_, i) => `TEST${String(i)}-CODE${String(i)}`);
export const fakeOperatorId = "00000000-0000-4000-8000-000000000001";

export const fakeMe: MeResponse = {
  tenantId: "00000000-0000-4000-8000-0000000000a1",
  tenantName: "Example Motors",
  userId: "00000000-0000-4000-8000-0000000000b1",
  email: fakeEmail.dealerUser,
  displayName: "Dana Example",
  // No permission at its one store, so the chat and administration tests keep their meaning (no CRM menu link); store time Eastern.
  rooftops: [{ rooftopId: "00000000-0000-4000-8000-0000000000c1", name: "Example Motors", roles: ["Sales"], permissions: [], timeZone: "America/New_York" }],
  isTenantAdmin: false,
};

export interface RecordedRequest {
  method: string;
  path: string;
  body: unknown;
}

export interface FakeAccountServer {
  handlers: HttpHandler[];
  /**
   * `locked`: the password step answers 423. `codeLocked`: the code and recovery steps answer 423. `admin`: what `/api/me` says of
   * `isTenantAdmin`. `refused`: `/api/me` answers 403 `tenant-access-denied` (a dealer suspended or a user deactivated meanwhile).
   * `stores`: the stores `/api/me` lists from now on (a CRM test removes a store or a permission between reads). `userId`: the dealership
   * user `/api/me` names from now on (another person signed in elsewhere in the same browser).
   */
  state: {
    session: FakeSession;
    enrolled: boolean;
    locked: boolean;
    codeLocked: boolean;
    admin: boolean;
    refused: boolean;
    stores: MeResponse["rooftops"];
    userId: string;
  };
  /** Every request these handlers answered, in order, with its JSON body (test data only). */
  requests: RecordedRequest[];
}

const mfaRequired = () =>
  problemResponse(403, "mfa-enrollment-required", "Enroll an authenticator app to continue.");
const unauthenticated = () => problemResponse(401, "unauthenticated", "Sign-in required.");

async function bodyOf(request: Request): Promise<unknown> {
  const text = await request.text();
  return text === "" ? undefined : (JSON.parse(text) as unknown);
}

function field(body: unknown, name: string): unknown {
  return typeof body === "object" && body !== null ? (body as Record<string, unknown>)[name] : undefined;
}

export function fakeAccountServer({ kind, enrolled = true, session = "none", accountId, admin = false, stores }: FakeAccountOptions): FakeAccountServer {
  const state = {
    session,
    enrolled,
    locked: false,
    codeLocked: false,
    admin,
    refused: false,
    stores: stores ?? fakeMe.rooftops,
    userId: accountId ?? fakeMe.userId,
  };
  const operatorId = accountId ?? fakeOperatorId;
  const me: MeResponse = fakeMe;
  const requests: RecordedRequest[] = [];
  const record = async (request: Request): Promise<unknown> => {
    const body = request.method === "GET" ? undefined : await bodyOf(request);
    requests.push({ method: request.method, path: new URL(request.url).pathname, body });
    return body;
  };

  const handlers = [
    http.get("/ops/me", async ({ request }) => {
      await record(request);
      if (state.session === "restricted") return mfaRequired();
      if (state.session !== "full") return unauthenticated();
      return kind === "staff"
        ? HttpResponse.json({ accountId: operatorId, email: fakeEmail.staff })
        : problemResponse(403, "forbidden", "Access denied.");
    }),
    http.get("/api/me", async ({ request }) => {
      await record(request);
      if (state.session === "restricted") return mfaRequired();
      if (state.session !== "full") return unauthenticated();
      return kind === "dealerUser" && !state.refused
        ? HttpResponse.json({ ...me, userId: state.userId, rooftops: state.stores, isTenantAdmin: state.admin } satisfies MeResponse)
        : problemResponse(403, "tenant-access-denied", "Access denied.");
    }),
    http.post("/api/account/login", async ({ request }) => {
      const body = await record(request);
      if (state.locked) return problemResponse(423, "account-locked", "The account is locked.");
      if (field(body, "email") !== fakeEmail[kind] || field(body, "password") !== fakePassword) {
        return problemResponse(401, "invalid-credentials", "Sign-in failed.");
      }
      if (state.enrolled) {
        state.session = "twoFactorStep";
        return HttpResponse.json({ requiresTwoFactor: true, mfaEnrollmentRequired: false });
      }
      state.session = "restricted";
      return HttpResponse.json({ requiresTwoFactor: false, mfaEnrollmentRequired: true });
    }),
    http.post("/api/account/login/2fa", async ({ request }) => {
      const body = await record(request);
      if (state.session !== "twoFactorStep") return problemResponse(401, "unauthenticated", "Sign in with your password first.");
      if (state.codeLocked) return problemResponse(423, "account-locked", "The account is locked.");
      if (field(body, "code") !== fakeTotp) return problemResponse(401, "invalid-code", "The code is not valid.");
      state.session = "full";
      return new HttpResponse(null, { status: 204 });
    }),
    http.post("/api/account/login/recovery", async ({ request }) => {
      const body = await record(request);
      if (state.session !== "twoFactorStep") return problemResponse(401, "unauthenticated", "Sign in with your password first.");
      if (state.codeLocked) return problemResponse(423, "account-locked", "The account is locked.");
      if (field(body, "code") !== fakeRecoveryCode) return problemResponse(401, "invalid-code", "The code is not valid.");
      state.session = "full";
      return new HttpResponse(null, { status: 204 });
    }),
    http.get("/api/account/authenticator", async ({ request }) => {
      await record(request);
      if (state.session !== "restricted" && state.session !== "full") return unauthenticated();
      if (state.enrolled) return problemResponse(409, "mfa-already-enrolled", "An authenticator is already enrolled.");
      return HttpResponse.json({ sharedKey: fakeSharedKey, authenticatorUri: fakeAuthenticatorUri });
    }),
    http.post("/api/account/authenticator/verify", async ({ request }) => {
      const body = await record(request);
      if (state.session !== "restricted" && state.session !== "full") return unauthenticated();
      if (state.enrolled) return problemResponse(409, "mfa-already-enrolled", "An authenticator is already enrolled.");
      if (field(body, "code") !== fakeTotp) return problemResponse(400, "invalid-code", "The code is not valid.");
      state.enrolled = true;
      state.session = "full";
      return HttpResponse.json({ recoveryCodes: fakeRecoveryCodes });
    }),
    http.post("/api/account/logout", async ({ request }) => {
      await record(request);
      state.session = "none";
      return new HttpResponse(null, { status: 204 });
    }),
  ];

  return { handlers, state, requests };
}
