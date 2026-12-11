import { describe, expect, it } from "vitest";
import { maxReasonLength } from "../../ui";
import {
  statusChangedMessage,
  statusChangesFrom,
  statusChangeText,
  statusFormSchema,
  type StatusFormValues,
} from "./statusChanges";

const today = new Date(2026, 11, 10, 10, 0);

function check(values: Partial<StatusFormValues>, options: Partial<Parameters<typeof statusFormSchema>[0]> = {}) {
  const schema = statusFormSchema({ target: "Suspended", dealerName: "Lakeside Fictional Motors", today: () => today, ...options });
  return schema.safeParse({ reason: "Unpaid invoices", trialEnd: "", confirmName: "", ...values });
}

function messages(result: ReturnType<typeof check>): Record<string, string | undefined> {
  if (result.success) return {};
  return Object.fromEntries(result.error.issues.map((issue) => [String(issue.path[0]), issue.message]));
}

describe("statusChangesFrom", () => {
  it("offers every change the server allows from each status, close last", () => {
    expect(statusChangesFrom("Active").map((c) => c.label)).toEqual(["Suspend", "Set to Trial", "Set to Active again", "Close"]);
    expect(statusChangesFrom("Trial").map((c) => c.label)).toEqual(["Make Active", "Change trial end date", "Suspend", "Close"]);
    expect(statusChangesFrom("Suspended").map((c) => c.label)).toEqual(["Reactivate", "Set to Trial", "Close"]);
  });

  it("offers nothing for a closed dealer, because closing is final", () => {
    expect(statusChangesFrom("Closed")).toEqual([]);
  });
});

describe("statusChangeText", () => {
  it("names the action on the confirming button", () => {
    expect(statusChangeText("Active", "Suspended").confirm).toBe("Suspend dealer");
    expect(statusChangeText("Active", "Closed").confirm).toBe("Close dealer");
    expect(statusChangeText("Suspended", "Active").confirm).toBe("Reactivate dealer");
    expect(statusChangeText("Trial", "Trial").confirm).toBe("Save trial end date");
  });

  it("says what suspending does, including that STOP still works", () => {
    const text = statusChangeText("Active", "Suspended").effects.join(" ");
    expect(text).toMatch(/locked out/);
    expect(text).toMatch(/STOP/);
    expect(text).toMatch(/campaigns pause/i);
    expect(text).toMatch(/New leads are kept/);
  });

  it("says how held leads come back when a suspended dealer goes live again, by Active or by Trial", () => {
    for (const target of ["Active", "Trial"] as const) {
      const text = statusChangeText("Suspended", target).effects.join(" ");
      expect(text).toMatch(/in the order they arrived/);
      expect(text).toMatch(/response clock starts now/);
      expect(text).toMatch(/original content/);
    }
  });

  it("says closing cannot be undone, what is kept, and how STOP confirmations keep working", () => {
    const text = statusChangeText("Trial", "Closed").effects.join(" ");
    expect(text).toMatch(/cannot be undone/);
    expect(text).toMatch(/Its data is kept/);
    expect(text).toMatch(/If STOP confirmations still matter, keep its texting contract limit, texting connection and number/);
  });

  it("names a menu item the new status offers for restarting the release", () => {
    expect(statusChangeText("Suspended", "Trial").effects.join(" ")).toMatch(/use Make Active or Change trial end date/);
    expect(statusChangeText("Suspended", "Trial").effects.join(" ")).not.toMatch(/Set to Active again/);
  });

  it("tells staff how to restart the release when held leads do not appear", () => {
    expect(statusChangeText("Suspended", "Active").effects.join(" ")).toMatch(/use Set to Active again/);
    expect(statusChangeText("Suspended", "Active").effects.join(" ")).toMatch(/staff at the dealer are notified then/);
  });

  it("says Make Active marks the dealer, and does not claim anything about payment", () => {
    expect(statusChangeText("Trial", "Active").effects.join(" ")).toMatch(/marked Active/);
    expect(statusChangeText("Trial", "Active").effects.join(" ")).not.toMatch(/pay/);
  });
});

describe("statusChangedMessage", () => {
  it("names what changed, and says a repeated Active restarts the release", () => {
    expect(statusChangedMessage("Lakeside", "Active", "Suspended", undefined)).toBe("Lakeside is now suspended.");
    expect(statusChangedMessage("Lakeside", "Suspended", "Active", undefined)).toBe("Lakeside is now active.");
    expect(statusChangedMessage("Lakeside", "Active", "Active", undefined)).toBe("Held leads for Lakeside are being released again.");
    expect(statusChangedMessage("Lakeside", "Trial", "Trial", "15 Jan 2027")).toBe("Lakeside is now on trial until 15 Jan 2027.");
  });
});

describe("statusFormSchema", () => {
  it("needs a reason of 1 to 500 characters, measured after trimming", () => {
    expect(messages(check({ reason: "   " }))).toEqual({ reason: "Enter a reason." });
    expect(messages(check({ reason: "x".repeat(maxReasonLength + 1) }))).toEqual({ reason: "Use 500 characters or fewer." });
    expect(check({ reason: ` ${"x".repeat(maxReasonLength)} ` }).success).toBe(true);
  });

  it("gives back the trimmed reason", () => {
    const result = check({ reason: "  Unpaid invoices  " });
    expect(result.success && result.data.reason).toBe("Unpaid invoices");
  });

  it("takes a trial end only for Trial, empty or a day after today", () => {
    const trial = { target: "Trial" as const };
    expect(check({ trialEnd: "" }, trial).success).toBe(true);
    expect(check({ trialEnd: "2026-12-11" }, trial).success).toBe(true);
    expect(messages(check({ trialEnd: "2026-12-10" }, trial))).toEqual({ trialEnd: "Choose a day after today, or leave it empty." });
    expect(messages(check({ trialEnd: "2026-02-30" }, trial))).toEqual({ trialEnd: "Choose a day after today, or leave it empty." });
  });

  it("needs the dealer's name typed exactly to close, ignoring spaces around it", () => {
    const close = { target: "Closed" as const };
    expect(messages(check({ confirmName: "lakeside fictional motors" }, close))).toEqual({
      confirmName: "Type the dealer's name exactly as shown.",
    });
    expect(check({ confirmName: " Lakeside Fictional Motors " }, close).success).toBe(true);
  });
});
