import { createHmac, randomBytes, randomInt } from "node:crypto";
import { expect, type APIRequestContext, type Locator, type Page } from "@playwright/test";
import type { TestDealer } from "./dealers";

/**
 * CRM daily work Task 17: helpers for the CRM end-to-end spec. Every person, customer, address and number here is made up
 * (`example.com` addresses, 555 numbers). Nothing here prints or keeps a token, a key or a customer's details.
 */

/** The test dealer's store zone: `createTestDealer` gives it "Eastern Standard Time". */
export const storeZone = "America/New_York";

/** A made-up 555 number: +1 555 010 and four digits (the 555 exchange is never given to anyone). */
export function fakeNumber(): string {
  return `+1555010${String(randomInt(0, 10_000)).padStart(4, "0")}`;
}

/** Invites a person from the administrator's People page and ends back on it. */
export async function inviteColleague(
  adminPage: Page,
  person: { name: string; email: string; role: "Salesperson" | "Sales Manager" | "Office" },
): Promise<void> {
  await adminPage.goto("/admin/people/invite");
  await expect(adminPage.getByRole("heading", { level: 1, name: "Invite a person" })).toBeVisible();
  await adminPage.getByRole("textbox", { name: /^Name/ }).fill(person.name);
  await adminPage.getByRole("textbox", { name: /^Email address/ }).fill(person.email);
  await adminPage.getByRole("checkbox", { name: new RegExp(`^${person.role}`) }).check();
  await adminPage.getByRole("button", { name: "Send invitation" }).click();
  await expect(adminPage).toHaveURL(/\/admin\/people$/);
}

/** A JSON request from inside `page` (its origin and sign-in cookie, the antiforgery token as the app sends it): the status. */
async function sendFromPage(page: Page, method: string, url: string, body?: unknown): Promise<{ status: number; json: unknown }> {
  return page.evaluate(
    async ({ method: verb, url: target, body: payload }) => {
      const headers: Record<string, string> = { Accept: "application/json" };
      if (verb !== "GET") {
        const token = (await (await fetch("/api/account/antiforgery", { credentials: "same-origin", headers: { Accept: "application/json" } })).json()) as {
          token: string;
        };
        headers["Content-Type"] = "application/json";
        headers["X-CSRF-TOKEN"] = token.token;
      }
      const response = await fetch(target, {
        method: verb,
        credentials: "same-origin",
        headers,
        ...(payload === undefined ? {} : { body: JSON.stringify(payload) }),
      });
      const text = await response.text();
      let json: unknown = undefined;
      try {
        json = text === "" ? undefined : (JSON.parse(text) as unknown);
      } catch {
        json = undefined;
      }
      return { status: response.status, json };
    },
    { method, url, body },
  );
}

/** The test dealer's first (and only) store's id, read by staff (`GET /ops/tenants/{id}`). */
export async function storeIdOf(staffPage: Page, dealer: TestDealer): Promise<string> {
  const { status, json } = await sendFromPage(staffPage, "GET", `/ops/tenants/${dealer.id}`);
  expect(status, "reading the test dealer as staff").toBe(200);
  const id = (json as { rooftops?: { id?: unknown }[] }).rooftops?.[0]?.id;
  if (typeof id !== "string") throw new Error("The test dealer has no store.");
  return id;
}

/**
 * Gives the test store a `crm` email address and a `crm` text number through the existing staff operation (`assignInboundAddress`):
 * without a sender for a channel the API refuses a send as `no-sender-address` before it looks at consent. The number is a made-up
 * 555 number; numbers are unique across every dealership, so one taken by an earlier run (409) is tried again with another.
 */
export async function giveStoreSenders(staffPage: Page, dealer: TestDealer, rooftopId: string, run: string): Promise<{ sms: string; email: string }> {
  const url = `/ops/tenants/${dealer.id}/inbound-addresses`;
  const email = `crm-${run}@e2e.example.com`;
  const emailAnswer = await sendFromPage(staffPage, "POST", url, { rooftopId, kind: "Email", address: email, purpose: "crm" });
  expect(emailAnswer.status, "the store's email sender").toBe(201);
  for (let attempt = 1; attempt <= 5; attempt += 1) {
    const sms = fakeNumber();
    const answer = await sendFromPage(staffPage, "POST", url, { rooftopId, kind: "Sms", address: sms, purpose: "crm" });
    if (answer.status === 201) return { sms, email };
    expect(answer.status, "the store's text sender (409: the number is taken, another is tried)").toBe(409);
  }
  throw new Error("Five made-up text numbers in a row were already taken.");
}

/**
 * Posts a made-up inbound text to the local API's SMS webhook, signed with the key the AppHost generates
 * (`DP_E2E_WEBHOOK_SIGNING_KEY`, from `aspire secret get Parameters:webhook-signing-key`). Answers the status (202 when taken).
 */
export async function sendInboundText(request: APIRequestContext, message: { from: string; to: string; body: string }): Promise<number> {
  const key = process.env["DP_E2E_WEBHOOK_SIGNING_KEY"];
  if (key === undefined || key === "") {
    throw new Error(
      "Set DP_E2E_WEBHOOK_SIGNING_KEY to the local stack's webhook signing key. From the repository root: " +
        "aspire secret get Parameters:webhook-signing-key",
    );
  }
  const raw = JSON.stringify({ ...message, providerMessageId: `e2e-${randomBytes(8).toString("hex")}` });
  const signature = createHmac("sha256", Buffer.from(key, "utf8")).update(raw, "utf8").digest("hex");
  const response = await request.post("/webhooks/sms/inbound", {
    data: raw,
    headers: { "Content-Type": "application/json", "X-DP-Signature": signature },
  });
  return response.status();
}

/** The store's clock now: its day ("yyyy-MM-dd") and the minutes since its midnight. */
export function storeClock(at: Date = new Date()): { day: string; minutes: number } {
  const parts = Object.fromEntries(
    new Intl.DateTimeFormat("en-CA", { timeZone: storeZone, year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" })
      .formatToParts(at)
      .map((p) => [p.type, p.value]),
  );
  return { day: `${parts["year"] ?? ""}-${parts["month"] ?? ""}-${parts["day"] ?? ""}`, minutes: Number(parts["hour"]) * 60 + Number(parts["minute"]) };
}

/** `day` moved by `days` calendar days. */
export function dayPlus(day: string, days: number): string {
  const [y, m, d] = day.split("-").map(Number) as [number, number, number];
  return new Date(Date.UTC(y, m - 1, d + days)).toISOString().slice(0, 10);
}

/** "2026-12-20" as the app writes a day: "20 Dec 2026". */
export function shortDay(day: string): string {
  const [y, m, d] = day.split("-").map(Number) as [number, number, number];
  const month = new Intl.DateTimeFormat("en-GB", { month: "short", timeZone: "UTC" }).format(new Date(Date.UTC(y, m - 1, d)));
  return `${String(d)} ${month} ${String(y)}`;
}

/** The store's UTC offset in minutes at `at`. */
function offsetAt(at: number): number {
  const name = new Intl.DateTimeFormat("en-US", { timeZone: storeZone, timeZoneName: "shortOffset" }).formatToParts(new Date(at)).find((p) => p.type === "timeZoneName")?.value ?? "GMT";
  const match = /GMT([+-])(\d{1,2})(?::(\d{2}))?/.exec(name);
  if (match === null) return 0;
  return (match[1] === "-" ? -1 : 1) * (Number(match[2]) * 60 + Number(match[3] ?? "0"));
}

/** Whether the store's clock changes on `day` (the night its 1:00 to 3:00 AM repeats or is skipped). */
export function isClockChangeDay(day: string): boolean {
  return offsetAt(Date.parse(`${day}T04:00:00Z`)) !== offsetAt(Date.parse(`${day}T12:00:00Z`));
}

/**
 * Where to book an appointment the same run can mark as showed (Showed is offered from the start of its day): today, at the next
 * 5-minute slot at least 10 minutes ahead (never in the repeated or skipped hour of a clock-change night). In the last 30 minutes of the
 * store's day: tomorrow at 10:00 AM, and Showed cannot be marked in this run.
 */
export function appointmentSlot(): { day: string; time: string; today: boolean } {
  const now = storeClock();
  if (now.minutes >= 23 * 60 + 30) return { day: dayPlus(now.day, 1), time: "10:00", today: false };
  let minutes = Math.ceil((now.minutes + 10) / 5) * 5;
  if (isClockChangeDay(now.day) && minutes < 3 * 60 + 30) minutes = 3 * 60 + 30;
  const hh = String(Math.floor(minutes / 60)).padStart(2, "0");
  const mm = String(minutes % 60).padStart(2, "0");
  return { day: now.day, time: `${hh}:${mm}`, today: true };
}

/**
 * Whether a text may be sent now by the store's clock (08:00 to 21:00, the default window), or undefined within 3 minutes of either
 * end, where either outcome is right.
 */
export function textWindow(): "open" | "closed" | undefined {
  const { minutes } = storeClock();
  const near = (edge: number) => Math.abs(minutes - edge) <= 3;
  if (near(8 * 60) || near(21 * 60)) return undefined;
  return minutes > 8 * 60 && minutes < 21 * 60 ? "open" : "closed";
}

/** The toast holding `text` (the visible list of notifications). */
export function toast(page: Page, text: string): Locator {
  return page.getByRole("region", { name: "Notifications" }).getByRole("listitem").filter({ hasText: text });
}

/** The keys of the CRM area's kept store choice in this tab's session storage. */
export async function keptStoreKeys(page: Page): Promise<string[]> {
  return page.evaluate<string[]>(
    "Object.keys(sessionStorage).filter((key) => key.startsWith('dd.crm.store.'))",
  );
}

/** The value of one fact on the lead page ("About this lead"). */
export function leadFact(page: Page, name: string): Locator {
  return page.locator(`dl[aria-label="About this lead"] div:has(> dt:text-is("${name}")) > dd`);
}

/** One figure of the dashboard: its card (name, value, definition). */
export function dashboardFigure(page: Page, name: string): Locator {
  return page.locator(`main div:has(> dt:text-is("${name}"))`);
}

/** The My day section titled `title`. */
export function myDaySection(page: Page, title: string): Locator {
  return page.getByRole("region", { name: title });
}

/** Lets the page render what a push just started (two animation frames): used before checking that something did NOT appear. */
export async function afterRender(page: Page): Promise<void> {
  await page.evaluate("new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
}
