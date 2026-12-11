import { z } from "zod";
import { earliestScheduledStartDay, formatUtcDate, isSchedulableStartDay } from "../../app/dates";
import { maxReasonLength } from "../../ui/CharacterCount/maxReasonLength";
import { maxCount, type LimitKind } from "./limitCatalog";

/** The server's limits (EntitlementService, TenantEntitlement): measured after trimming. */
export const maxContractRefLength = 100;

export const messages = {
  count: "Enter a whole number, 0 or more, with no decimals.",
  tooLarge: `Enter a number no larger than ${new Intl.NumberFormat("en-US").format(maxCount)}.`,
  choose: "Choose a value.",
  contractRef: `Enter the contract reference, up to ${String(maxContractRefLength)} characters.`,
  reason: `Enter a reason, up to ${String(maxReasonLength)} characters.`,
} as const;

/** "Choose a date. The earliest date you can choose is 12 Dec 2026." */
export function startDateMessage(today: Date): string {
  return `Choose a date. The earliest date you can choose is ${formatUtcDate(`${earliestScheduledStartDay(today)}T00:00:00Z`)}.`;
}

/**
 * A count as typed as the API takes it: plain digits ("12000") or correctly grouped thousands ("12,000"), with spaces around allowed;
 * undefined for anything else ("012", "12,50", "12.5", "-1", "1 000").
 */
export function normalizeCount(typed: string): string | undefined {
  const trimmed = typed.trim();
  // No leading zeros ("012"), except 0 itself.
  if (!/^(0|[1-9]\d*)$/.test(trimmed) && !/^[1-9]\d{0,2}(,\d{3})+$/.test(trimmed)) return undefined;
  return String(Number(trimmed.replace(/,/g, "")));
}

export interface LimitChangeOptions {
  kind: LimitKind;
  /** The viewer's local today, for the earliest scheduled day. */
  today: () => Date;
}

/**
 * The change form's rules, mirroring the server: a yes/no value is "true" or "false"; a count is a whole number from 0 to
 * 2,147,483,647 (thousands separators allowed); a later start is a day whose start in UTC is after the viewer's whole local today;
 * contract reference 1 to 100 and reason 1 to 500 characters after trimming. `appliesTo` is "" for the whole group or a store id.
 */
export function limitChangeSchema({ kind, today }: LimitChangeOptions) {
  const value =
    kind === "yesNo"
      ? z.string().refine((v) => v === "true" || v === "false", { error: messages.choose })
      : z
          .string()
          .refine((v) => normalizeCount(v) !== undefined, { error: messages.count, abort: true })
          .refine((v) => Number(normalizeCount(v)) <= maxCount, { error: messages.tooLarge });
  return z
    .object({
      value,
      appliesTo: z.string(),
      starts: z.enum(["today", "later"]),
      startDate: z.string(),
      contractRef: z.string().trim().min(1, { error: messages.contractRef }).max(maxContractRefLength, { error: messages.contractRef }),
      reason: z.string().trim().min(1, { error: messages.reason }).max(maxReasonLength, { error: messages.reason }),
    })
    .refine((values) => values.starts !== "later" || isSchedulableStartDay(values.startDate, today()), {
      error: () => startDateMessage(today()),
      path: ["startDate"],
    });
}

export type LimitChangeValues = z.input<ReturnType<typeof limitChangeSchema>>;

/** The order fields take focus in when several are refused. */
export const fieldOrder = ["value", "appliesTo", "starts", "startDate", "contractRef", "reason"] as const;

export const cancelSchema = z.object({
  reason: z.string().trim().min(1, { error: messages.reason }).max(maxReasonLength, { error: messages.reason }),
});

export type CancelValues = z.input<typeof cancelSchema>;
