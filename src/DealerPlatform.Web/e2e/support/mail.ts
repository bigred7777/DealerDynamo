import { existsSync, readdirSync, readFileSync, rmSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { expect } from "@playwright/test";

/**
 * The local stack's development mail folder. In Development the API writes every account email there as one JSON file
 * (`{kind, notice, to, link, createdAt}`; a security notice has `notice` set and no link) instead of sending it; the AppHost points it at `playwright/.mail/` of this project (git-ignored).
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
  /** A security notice's kind (for example `TwoFactorReset`); null for every other email. */
  notice: string | null;
  to: string;
  /** Null for a security notice, which carries no link. */
  link: string | null;
  createdAt: string;
}

/** One mail file, or undefined when it cannot be read as one (half written, or not ours): such files are skipped. */
function readMail(path: string): MailFile | undefined {
  try {
    const mail = JSON.parse(readFileSync(path, "utf8")) as Partial<MailFile>;
    if (typeof mail.kind !== "string" || typeof mail.to !== "string") return undefined;
    if (typeof mail.link !== "string" && mail.link !== null) return undefined;
    return { ...(mail as MailFile), notice: typeof mail.notice === "string" ? mail.notice : null };
  } catch {
    return undefined;
  }
}

/** The emails of `kind` to `email`, oldest first, with their files. */
function mailsTo(email: string, kind: string): { path: string; mail: MailFile }[] {
  const folder = mailFolder();
  if (!existsSync(folder)) return [];
  return readdirSync(folder)
    .filter((name) => name.endsWith(".json"))
    .sort()
    .flatMap((name) => {
      const path = join(folder, name);
      const mail = readMail(path);
      return mail !== undefined && mail.kind === kind && mail.to.toLowerCase() === email.toLowerCase() ? [{ path, mail }] : [];
    });
}

/** The invitations to `email`, oldest first, with their files. */
function invitesTo(email: string): { path: string; mail: MailFile }[] {
  return mailsTo(email, "Invite");
}

/** The token in one invitation's link, or a clear error when the link carries none. */
function tokenOf(mail: MailFile): string {
  if (mail.link === null) throw new Error("The invitation carries no link.");
  const token = new URL(mail.link).searchParams.get("token");
  if (token === null || token === "") throw new Error("The invitation link carries no token.");
  return token;
}

/** Waits until at least `count` invitations to `email` are in the mail folder. */
async function waitForInvites(email: string, count: number): Promise<void> {
  await expect
    .poll(() => invitesTo(email).length, {
      message: `Fewer than ${String(count)} invitations to ${email} in ${mailFolder()}. Is the API running from the AppHost (which sets Account:DevelopmentMailFolder)?`,
      timeout: 15_000,
    })
    .toBeGreaterThanOrEqual(count);
}

/**
 * The token of the latest invitation sent to `email`. The emailed link points at the configured public address (`Account:InviteUrl`,
 * https://localhost in development), so specs open `/account/accept-invite?token=...` at their own address instead.
 */
export async function invitationToken(email: string): Promise<string> {
  await waitForInvites(email, 1);
  const latest = invitesTo(email).at(-1);
  if (latest === undefined) throw new Error(`No invitation to ${email}.`);
  // The token is read once: the file is removed so an invitation does not stay on disk longer than the test needs it.
  rmSync(latest.path, { force: true });
  return tokenOf(latest.mail);
}

/** One invitation as read from the mail folder: where its link leads (without the token) and the token itself. */
export interface ReadInvitation {
  /** The link's path, for example `/account/accept-invite`. */
  path: string;
  token: string;
}

/**
 * Every invitation sent to `email`, oldest first, once there are at least `count`. Every file read is removed (so no token, used or
 * voided, stays on disk after the test has it).
 */
export async function invitationTokens(email: string, count = 1): Promise<ReadInvitation[]> {
  await waitForInvites(email, count);
  const found = invitesTo(email);
  for (const { path } of found) rmSync(path, { force: true });
  return found.map(({ mail }) => ({ path: new URL(tokenLink(mail)).pathname, token: tokenOf(mail) }));
}

function tokenLink(mail: MailFile): string {
  if (mail.link === null) throw new Error("The invitation carries no link.");
  return mail.link;
}

/** One security notice as read from the mail folder: which notice, and whether it carried a link (none should). */
export interface ReadSecurityNotice {
  /** For example `TwoFactorReset` or `MadeAdministrator`. */
  notice: string | null;
  hasLink: boolean;
}

/**
 * Every security notice sent to `email`, oldest first, once there are at least `count`. Every file read is removed, so the next call
 * sees only notices sent after this one.
 */
export async function securityNotices(email: string, count = 1): Promise<ReadSecurityNotice[]> {
  await expect
    .poll(() => mailsTo(email, "SecurityNotice").length, {
      message: `Fewer than ${String(count)} security notices to ${email} in ${mailFolder()}.`,
      timeout: 15_000,
    })
    .toBeGreaterThanOrEqual(count);
  const found = mailsTo(email, "SecurityNotice");
  for (const { path } of found) rmSync(path, { force: true });
  return found.map(({ mail }) => ({ notice: mail.notice, hasLink: mail.link !== null }));
}
