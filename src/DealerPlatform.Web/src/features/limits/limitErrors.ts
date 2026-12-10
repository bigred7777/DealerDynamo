import { ApiError, problemType, reasonCodeOf } from "../../api/problem";
import { describeReason } from "../../api/reasonCodes";

/** A refusal or failure of a contract limit write, in plain words, for a `bad` Banner inside the panel. */
export interface WriteProblem {
  lines: string[];
  /** Offer Reload (a 412: someone else changed the record; a 412 carries no new version, so the list is read again). */
  reload: boolean;
  /** The request got no answer or a 5xx: nothing was confirmed. */
  unconfirmed: boolean;
  /** Field errors the panel can put on its own fields (request field name to this panel's words). */
  fields: Partial<Record<"value" | "effectiveFrom" | "contractRef" | "reason", string>>;
}

/**
 * What to say for a failed write (grant, replace or end) of `what` ("this limit", "this scheduled change"). The server's own
 * sentences are never shown: each known refusal gets fixed words; an unknown reason code is described by `describeReason` with
 * the code for support. A 401 is the sign-in layer's: undefined (show nothing).
 */
export function describeWriteFailure(error: unknown, what: string, fieldWords: WriteProblem["fields"]): WriteProblem | undefined {
  if (!(error instanceof ApiError) || error.status >= 500) {
    return {
      lines: ["We could not confirm whether the change was saved.", "What you typed is still here. Check the table before you try again."],
      reload: false,
      unconfirmed: true,
      fields: {},
    };
  }
  if (error.status === 401) return undefined;
  const base = { reload: false, unconfirmed: false, fields: {} };
  if (error.status === 412) {
    return {
      ...base,
      reload: true,
      lines: [
        `Someone else changed ${what} while you were working. Nothing was saved.`,
        "Reload to see the latest values, then save again. What you typed is still here.",
      ],
    };
  }
  if (error.status === 428) {
    return {
      ...base,
      reload: true,
      lines: ["Nothing was saved, because the change could not be checked against the latest values.", "Reload and try again, and report it to engineering."],
    };
  }
  if (error.status === 403) {
    return { ...base, lines: ["Nothing was saved.", "You do not have access to change contract limits. If you think you should, ask whoever manages staff accounts."] };
  }
  if (error.status === 404) {
    return { ...base, reload: true, lines: ["Nothing was saved.", "This dealer or this limit no longer exists. Reload to see the latest values."] };
  }
  if (error.type === problemType("entitlement-overlap")) {
    return { ...base, lines: ["Nothing was saved.", "This change overlaps another change to the same limit. Check the scheduled changes, then try again."] };
  }
  if (error.status === 400 && error.fieldErrors !== undefined) {
    const fields: WriteProblem["fields"] = {};
    const lines = ["Nothing was saved."];
    for (const name of Object.keys(error.fieldErrors)) {
      if (name === "value" || name === "effectiveFrom" || name === "contractRef" || name === "reason" || name === "endAt") {
        const target = name === "endAt" ? "effectiveFrom" : name;
        const words = fieldWords[target];
        if (words !== undefined) fields[target] = words;
        else lines.push("The server did not accept the start. Reload to see the latest values, then try again.");
      } else if (name === "entitlementId") {
        lines.push("The period this change replaces has already ended. Reload to see the latest values, then try again.");
      } else if (name === "rooftopId") {
        lines.push("This limit can only be set for the whole group.");
      } else {
        lines.push("The server did not accept the change. Report it to engineering.");
      }
    }
    if (Object.keys(fields).length > 0) lines.push("Correct the fields marked with a problem, then try again.");
    return { ...base, reload: lines.some((l) => l.startsWith("The period") || l.startsWith("The server did not accept the start")), lines, fields };
  }
  const code = reasonCodeOf(error);
  if (code === "not-supported-yet") return { ...base, lines: ["Nothing was saved.", "This limit cannot be changed yet."] };
  if (code !== undefined) {
    const reason = describeReason(code);
    return { ...base, lines: ["Nothing was saved.", reason.title, reason.remedy, `Code for support: ${code}`] };
  }
  return { ...base, lines: ["Nothing was saved.", error.message] };
}
