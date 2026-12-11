import { existsSync, readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { expect } from "@playwright/test";

/**
 * The local stack's development mail folder. In Development the API writes every account email there as one JSON file
 * (`{kind, to, link, createdAt}`) instead of sending it; the AppHost points it at `playwright/.mail/` of this project (git-ignored).
 * Never a real mailbox: the addresses are under `example.com`.
 *
 * - DP_E2E_MAIL_FOLDER: another folder (for an API started outside the AppHost with `Account:DevelopmentMailFolder` set to it).
 */
export function mailFolder(): string {
  const configured = process.env["DP_E2E_MAIL_FOLDER"];
  if (configured !== undefined && configured !== "") return configured;
  return join(dirname(fileURLToPath(import.meta.url)), "..", "..", "playwright", ".mail");
}

interface MailFile {
  kind: string;
  to: string;
  link: string;
  createdAt: string;
}

function invitesTo(email: string): MailFile[] {
  const folder = mailFolder();
  if (!existsSync(folder)) return [];
  return readdirSync(folder)
    .filter((name) => name.endsWith(".json"))
    .sort()
    .map((name) => JSON.parse(readFileSync(join(folder, name), "utf8")) as MailFile)
    .filter((mail) => mail.kind === "Invite" && mail.to.toLowerCase() === email.toLowerCase());
}

/**
 * The token of the latest invitation sent to `email`. The emailed link points at the configured public address (`Account:InviteUrl`,
 * https://localhost in development), so specs open `/account/accept-invite?token=...` at their own address instead.
 */
export async function invitationToken(email: string): Promise<string> {
  await expect
    .poll(() => invitesTo(email).length, {
      message: `No invitation to ${email} in ${mailFolder()}. Is the API running from the AppHost (which sets Account:DevelopmentMailFolder)?`,
      timeout: 15_000,
    })
    .toBeGreaterThan(0);
  const latest = invitesTo(email).at(-1);
  const token = latest === undefined ? null : new URL(latest.link).searchParams.get("token");
  if (token === null || token === "") throw new Error("The invitation link carries no token.");
  return token;
}
