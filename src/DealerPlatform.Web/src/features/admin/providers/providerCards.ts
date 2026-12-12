import { formatDate } from "../../../app/dates";
import type { Tone } from "../../../ui";
import { channelName, liveText } from "../overviewWords";
import type { AdminReadData } from "../area/useAdminQuery";
import type { AdminOverview } from "../area/useAdminOverview";
import type { ContractCheck } from "../settings/adminSettingRows";
import {
  firstKeysRefusedLine,
  keyCodeWords,
  lastKeysRefusedLine,
  notAcceptedWords,
  pausedLine,
  stoppedWorkingWords,
  type KeyProviderName,
  type KeyWords,
} from "./dealerKeyWords";

export type AdminConnectionView = AdminReadData<"/api/admin/connections">[number];
type ChannelCode = AdminOverview["channels"][number]["channel"];

export interface Pill {
  tone: Tone;
  words: string;
}

export interface SectionProblem {
  /** Said before the code's words when the keys saved before are not the problem. */
  lead?: string | undefined;
  words: KeyWords;
  code: string;
}

/** One dealer-owned connection on the page. */
export interface ProviderSection {
  connection: AdminConnectionView;
  /** "Your whole group", the store's name, or "{unit}, second connection". */
  name: string;
  pill: Pill;
  /** "Key ending 1234", "Key saved (too short to show its ending)" or "No key saved yet": never more of a key. */
  keyLine: string;
  /** "Last changed 9 Dec 2026 by {name}", as the server names who set it. */
  changedLine: string | undefined;
  problem: SectionProblem | undefined;
  /** Whether keys can be entered here (not for a switched-off connection). */
  takesKeys: boolean;
  disabledLine: string | undefined;
  /** False when the list no longer has it and it is shown only because its form is open. */
  present: boolean;
}

export interface ProviderCard {
  channel: ChannelCode;
  provider: KeyProviderName;
  heading: string;
  mode: "managed" | "own";
  /** The card's pill: for a managed channel, or an own-account channel with no connection yet. */
  pill: Pill | undefined;
  lines: string[];
  sections: ProviderSection[];
}

const providerOf = (channel: ChannelCode): KeyProviderName => (channel === "Sms" ? "Twilio" : "SendGrid");
const authFailedCodes = new Set(["twilio-auth-failed", "sendgrid-auth-failed"]);
const ordinals = ["", "second", "third", "fourth", "fifth"];

function keyLine(hint: string | null): string {
  if (hint === null) return "No key saved yet";
  return hint === "****" ? "Key saved (too short to show its ending)" : `Key ending ${hint}`;
}

function changedLine(c: AdminConnectionView): string | undefined {
  if (c.secretSetAt === null) return undefined;
  const when = `Last changed ${formatDate(c.secretSetAt)}`;
  return c.secretSetBy === null ? when : `${when} by ${c.secretSetBy}`;
}

/** The pill and the problem line of a dealer-owned connection: the status decides the pill, never the last code alone. */
function stateOf(c: AdminConnectionView, provider: KeyProviderName): { pill: Pill; problem: SectionProblem | undefined } {
  const code = c.lastErrorCode;
  const notWorking: Pill = { tone: "bad", words: "Keys not working" };
  const authFailed = provider === "Twilio" ? "twilio-auth-failed" : "sendgrid-auth-failed";
  const lastAttempt = (keysInUse: boolean): SectionProblem | undefined =>
    code === null ? undefined : { lead: keysInUse ? lastKeysRefusedLine : firstKeysRefusedLine, words: keyCodeWords(code, provider), code };
  if (c.status === "Disabled") return { pill: { tone: "neutral", words: "Switched off" }, problem: undefined };
  if (c.status === "AuthFailed") {
    // Only the auth-failed code says the saved keys stopped working (sending is paused); another code is the last attempt, and the
    // saved keys are not said to be in use. Sending is paused either way, so that is said first.
    return code === null || code === authFailed
      ? { pill: notWorking, problem: { words: stoppedWorkingWords(provider), code: authFailed } }
      : { pill: notWorking, problem: { lead: `${pausedLine(provider)} ${firstKeysRefusedLine}`, words: keyCodeWords(code, provider), code } };
  }
  if (c.secretHint === null) return { pill: { tone: "warn", words: "Keys needed" }, problem: lastAttempt(false) };
  // A Draft was never switched on, so nothing is paused: the provider refused the keys when last checked.
  if (c.status === "Draft" && code !== null && authFailedCodes.has(code)) return { pill: notWorking, problem: { words: notAcceptedWords(provider), code } };
  if (c.status === "Draft") return { pill: { tone: "info", words: "Waiting for DealerDynamo to switch this on" }, problem: lastAttempt(true) };
  return { pill: { tone: "good", words: "Keys verified" }, problem: lastAttempt(true) };
}

/**
 * The page's cards, texting then email. An own-account channel lists one section per dealer-owned connection, group first, then
 * stores in the overview's (name) order; a switched-off connection only when its unit has no other. `kept` are the connections of
 * open forms as they were when opened: one the list no longer has stays on the page (its form is never closed by a read).
 *
 * `contract` says whether each managed channel is in the contract anywhere (for the group or at least one store): one that is not says
 * so and nothing else (no "goes live" line, no offer of an own provider). While the contract is being read or could not be read, a
 * managed channel that is not live says that instead of either answer.
 */
export function buildProviderCards(
  overview: AdminOverview,
  connections: readonly AdminConnectionView[],
  kept: readonly AdminConnectionView[],
  contract: ContractCheck,
): ProviderCard[] {
  const stores = overview.rooftops;
  const storeIndex = (id: string | null) => (id === null ? -1 : stores.findIndex((s) => s.rooftopId.toLowerCase() === id.toLowerCase()));
  const unitName = (id: string | null) => {
    if (id === null) return "Your whole group";
    return stores[storeIndex(id)]?.name ?? "A store";
  };
  const channels = (["Sms", "Email"] as const).flatMap((code) => overview.channels.filter((c) => c.channel === code));
  return channels.map((channel) => {
    const provider = providerOf(channel.channel);
    const name = channelName(channel.channel);
    const listed = connections.filter((c) => c.channel === channel.channel && c.ownership === "Dealer");
    const missing = kept.filter((k) => k.channel === channel.channel && !listed.some((c) => c.id === k.id));
    const all = [...listed.map((c) => ({ c, present: true })), ...missing.map((c) => ({ c, present: false }))];
    const units = [...new Set(all.map(({ c }) => c.rooftopId?.toLowerCase() ?? null))].sort((a, b) => {
      const ia = storeIndex(a);
      const ib = storeIndex(b);
      return (ia === -1 && a !== null ? stores.length : ia) - (ib === -1 && b !== null ? stores.length : ib);
    });
    const sections: ProviderSection[] = units.flatMap((unit) => {
      const inUnit = all.filter(({ c }) => (c.rooftopId?.toLowerCase() ?? null) === unit);
      const open = inUnit.filter(({ c, present }) => c.status !== "Disabled" || !present || kept.some((k) => k.id === c.id));
      // A switched-off connection only when nothing else is there: the newest (the list is oldest first within a unit).
      const shown = open.length > 0 ? open : inUnit.slice(-1);
      return shown.map(({ c, present }, index) => {
        const { pill, problem } = stateOf(c, provider);
        const base = unitName(unit === null ? null : c.rooftopId);
        return {
          connection: c,
          name: index === 0 ? base : `${base}, ${ordinals[index] ?? `number ${String(index + 1)}`} connection`,
          pill,
          keyLine: keyLine(c.secretHint),
          changedLine: changedLine(c),
          problem,
          takesKeys: c.status !== "Disabled",
          disabledLine: c.status === "Disabled" ? "DealerDynamo switched this connection off. Contact DealerDynamo if it should be on." : undefined,
          present,
        };
      });
    });
    const own = channel.accountMode === "DealerOwned" || missing.length > 0;
    if (!own && contract.state === "known" && !contract.included(channel.channel)) {
      return {
        channel: channel.channel,
        provider,
        heading: name,
        mode: "managed",
        pill: { tone: "neutral", words: "Not in your contract" },
        lines: [`${name} is not in your contract, so there is nothing to set up.`],
        sections: [],
      };
    }
    if (!own && contract.state !== "known" && !channel.live) {
      return {
        channel: channel.channel,
        provider,
        heading: `${name}: managed by DealerDynamo`,
        mode: "managed",
        pill: undefined,
        lines: [
          "DealerDynamo runs this account for you, so there are no keys to enter.",
          contract.state === "loading" ? "Checking your contract." : "We could not check your contract just now.",
        ],
        sections: [],
      };
    }
    if (!own) {
      const live = liveText(channel.live, stores.length);
      const liveLine =
        stores.length === 0
          ? undefined
          : channel.live
            ? `${name} is live.`
            : stores.length > 1
              ? `${name} goes live at each store when its onboarding finishes.`
              : `${name} goes live when onboarding finishes.`;
      return {
        channel: channel.channel,
        provider,
        heading: `${name}: managed by DealerDynamo`,
        mode: "managed",
        pill: { tone: channel.live ? "good" : "neutral", words: live },
        lines: [
          "DealerDynamo runs this account for you, so there are no keys to enter.",
          ...(liveLine === undefined ? [] : [liveLine]),
          "Want to use your own provider? That is part of your contract. Ask DealerDynamo.",
        ],
        sections: [],
      };
    }
    const settingUp = sections.length === 0;
    return {
      channel: channel.channel,
      provider,
      heading: `${name}: your own ${provider} account`,
      mode: "own",
      pill: settingUp ? { tone: "neutral", words: "Being set up" } : undefined,
      lines: settingUp ? ["DealerDynamo is setting up the connection. You will be able to enter your keys here."] : [],
      sections,
    };
  });
}
