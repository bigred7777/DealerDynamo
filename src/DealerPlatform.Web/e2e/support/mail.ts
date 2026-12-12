import { existsSync, readdirSync, readFileSync, rmSync } from "node:fs";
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

/** One mail file, or undefined when it cannot be read as one (half written, or not ours): such files are skipped. */
function readMail(path: string): MailFile | undefined {
  try {
    const mail = JSON.parse(readFileSync(path, "utf8")) as Partial<MailFile>;
    return typeof mail.kind === "string" && typeof mail.to === "string" && typeof mail.link === "string" ? (mail as MailFile) : undefined;
  } catch {
    return undefined;
  }
}

/** The invitations to `email`, oldest first, with their files. */
function invitesTo(email: string): { path: string; mail: MailFile }[] {
  const folder = mailFolder();
  if (!existsSync(folder)) return [];
  return readdirSync(folder)
    .filter((name) => name.endsWith(".json"))
    .sort()
    .flatMap((name) => {
      const path = join(folder, name);
      const mail = readMail(path);
      return mail !== undefined && mail.kind === "Invite" && mail.to.toLowerCase() === email.toLowerCase() ? [{ path, mail }] : [];
    });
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
  const token = latest === undefined ? null : new URL(latest.mail.link).searchParams.get("token");
  // The token is read once: the file is removed so an invitation does not stay on disk longer than the test needs it.
  if (latest !== undefined) rmSync(latest.path, { force: true });
  if (token === null || token === "") throw new Error("The invitation link carries no token.");
  return token;
}
