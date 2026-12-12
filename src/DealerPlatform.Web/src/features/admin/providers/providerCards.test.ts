import { describe, expect, it } from "vitest";
import { adminConnection } from "../../../test/fixtures/admin";
import { fakeRooftopId } from "../../../test/fixtures/tenants";
import type { AdminOverview } from "../area/useAdminOverview";
import type { ContractCheck } from "../settings/adminSettingRows";
import { buildProviderCards, type AdminConnectionView } from "./providerCards";

const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const south = { rooftopId: fakeRooftopId(2), name: "Example Motors South" };
const overview = (sms: "Managed" | "DealerOwned", email: "Managed" | "DealerOwned", live = false): AdminOverview => ({
  name: "Example Motors",
  status: "Active",
  trialEndsAt: null,
  channels: [
    { channel: "Email", accountMode: email, live },
    { channel: "Sms", accountMode: sms, live },
  ],
  rooftops: [north, south],
});
const bothIncluded: ContractCheck = { state: "known", included: () => true };
const cards = (o: AdminOverview, connections: AdminConnectionView[], kept: AdminConnectionView[], contract: ContractCheck = bothIncluded) =>
  buildProviderCards(o, connections, kept, contract);
const sendGrid = (n: number, extra: Parameters<typeof adminConnection>[1] = {}) => adminConnection(n, { channel: "Email", provider: "SendGrid", ...extra });

describe("provider cards", () => {
  it("are texting then email, with the mockup's headings by account mode", () => {
    const built = cards(overview("DealerOwned", "Managed"), [adminConnection(1)], []);
    expect(built.map((c) => c.heading)).toEqual(["Texting: your own Twilio account", "Email: managed by DealerDynamo"]);
  });

  it("say a managed channel has no keys, whether it is live, and that changing is a contract matter", () => {
    const [, email] = cards(overview("Managed", "Managed", true), [], []);
    expect(email?.pill).toEqual({ tone: "good", words: "Live" });
    expect(email?.lines).toEqual([
      "DealerDynamo runs this account for you, so there are no keys to enter.",
      "Email is live.",
      "Want to use your own provider? That is part of your contract. Ask DealerDynamo.",
    ]);
    const [sms] = cards(overview("Managed", "Managed"), [], []);
    expect(sms?.pill).toEqual({ tone: "neutral", words: "Not live at every store yet" });
    expect(sms?.lines[1]).toBe("Texting goes live at each store when its onboarding finishes.");
  });

  it("say DealerDynamo is setting up an own-account channel with no connection yet (a Disabled managed one does not count)", () => {
    const [sms] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { ownership: "Managed", status: "Disabled" })], []);
    expect(sms?.pill).toEqual({ tone: "neutral", words: "Being set up" });
    expect(sms?.lines).toEqual(["DealerDynamo is setting up the connection. You will be able to enter your keys here."]);
    expect(sms?.sections).toEqual([]);
  });

  it("give each state its pill in words", () => {
    const cases = [
      [{ status: "Draft", secretHint: null, secretSetAt: null, secretSetBy: null, lastVerifiedAt: null }, "warn", "Keys needed"],
      [{ status: "Draft" }, "info", "Waiting for DealerDynamo to switch this on"],
      [{ status: "Draft", lastErrorCode: "twilio-auth-failed" }, "bad", "Keys not working"],
      [{ status: "Active" }, "good", "Keys verified"],
      [{ status: "AuthFailed", lastErrorCode: "twilio-auth-failed" }, "bad", "Keys not working"],
      [{ status: "Disabled" }, "neutral", "Switched off"],
    ] as const;
    for (const [extra, tone, words] of cases) {
      const [sms] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, extra)], []);
      expect(sms?.sections[0]?.pill, words).toEqual({ tone, words });
    }
  });

  it("show the key's ending only, and who changed it as the server says", () => {
    const [sms] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { secretSetBy: "DealerDynamo staff" })], []);
    expect(sms?.sections[0]?.keyLine).toBe("Key ending 1234");
    expect(sms?.sections[0]?.changedLine).toBe("Last changed 1 Dec 2026 by DealerDynamo staff");
    const [short] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { secretHint: "****" })], []);
    expect(short?.sections[0]?.keyLine).toBe("Key saved (too short to show its ending)");
    const [none] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { status: "Draft", secretHint: null, secretSetAt: null, secretSetBy: null })], []);
    expect([none?.sections[0]?.keyLine, none?.sections[0]?.changedLine]).toEqual(["No key saved yet", undefined]);
  });

  it("say a refused replacement as the last attempt, with the earlier keys still in use", () => {
    const [sms] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { lastErrorCode: "twilio-key-scope-missing" })], []);
    expect(sms?.sections[0]?.pill.words).toBe("Keys verified");
    expect(sms?.sections[0]?.problem?.lead).toBe("Your last keys were not accepted. The keys saved before stay in use.");
    expect(sms?.sections[0]?.problem?.code).toBe("twilio-key-scope-missing");
    const [stopped] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { status: "AuthFailed", lastErrorCode: "twilio-auth-failed" })], []);
    expect(stopped?.sections[0]?.problem?.words.title).toBe("Twilio stopped accepting your saved keys, so texting through this connection is paused.");
  });

  it("never say a Draft is paused: it was never sending", () => {
    const [draft] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { status: "Draft", lastErrorCode: "twilio-auth-failed" })], []);
    expect(draft?.sections[0]?.pill.words).toBe("Keys not working");
    expect(draft?.sections[0]?.problem?.words.title).toBe("Twilio did not accept the keys last checked.");
    expect(JSON.stringify(draft?.sections[0]?.problem)).not.toMatch(/paused/);
    const [, email] = cards(overview("Managed", "DealerOwned"), [sendGrid(1, { status: "Draft", lastErrorCode: "sendgrid-auth-failed" })], []);
    expect(email?.sections[0]?.problem?.words.title).toBe("SendGrid did not accept the key last checked.");
  });

  it("say keys stopped working only for an AuthFailed connection with the auth-failed code", () => {
    const [other] = cards(overview("DealerOwned", "Managed"), [adminConnection(1, { status: "AuthFailed", lastErrorCode: "twilio-key-scope-missing" })], []);
    expect(other?.sections[0]?.pill.words).toBe("Keys not working");
    // Sending is paused whatever the last code, said as the auth-failed case says it.
    expect(other?.sections[0]?.problem?.lead).toBe("Texting through this connection is paused. Your last keys were not accepted.");
    expect(other?.sections[0]?.problem?.words.title).toBe("Your Twilio API key is not allowed to read your phone numbers or messaging services.");
  });

  it("name sections by unit, group first then stores by name, and a second connection in one unit", () => {
    const connections = [
      sendGrid(1, { rooftopId: south.rooftopId }),
      sendGrid(2, { rooftopId: null }),
      sendGrid(3, { rooftopId: north.rooftopId, status: "Draft" }),
      sendGrid(4, { rooftopId: north.rooftopId }),
    ];
    const [, email] = cards(overview("Managed", "DealerOwned"), connections, []);
    expect(email?.sections.map((s) => s.name)).toEqual([
      "Your whole group",
      "Example Motors North",
      "Example Motors North, second connection",
      "Example Motors South",
    ]);
  });

  it("show a Disabled connection only when its unit has no other, with no key entry", () => {
    const connections = [adminConnection(1, { status: "Disabled" }), adminConnection(2, { status: "Draft" }), adminConnection(3, { rooftopId: north.rooftopId, status: "Disabled" })];
    const [sms] = cards(overview("DealerOwned", "Managed"), connections, []);
    expect(sms?.sections.map((s) => [s.name, s.pill.words, s.takesKeys])).toEqual([
      ["Your whole group", "Waiting for DealerDynamo to switch this on", true],
      ["Example Motors North", "Switched off", false],
    ]);
    expect(sms?.sections[1]?.disabledLine).toBe("DealerDynamo switched this connection off. Contact DealerDynamo if it should be on.");
  });

  it("keep the section of an open form whose connection a read no longer lists", () => {
    const open = adminConnection(1, { status: "Draft" });
    const [sms] = cards(overview("Managed", "Managed"), [], [open]);
    expect(sms?.heading).toBe("Texting: your own Twilio account");
    expect(sms?.sections.map((s) => [s.connection.id, s.present])).toEqual([[open.id, false]]);
  });

  it("say a managed channel that is not in the contract anywhere is not, and nothing about going live or an own provider", () => {
    const emailOnly: ContractCheck = { state: "known", included: (channel) => channel === "Email" };
    const [sms, email] = cards(overview("Managed", "Managed"), [], [], emailOnly);
    expect(sms?.heading).toBe("Texting");
    expect(sms?.pill).toEqual({ tone: "neutral", words: "Not in your contract" });
    expect(sms?.lines).toEqual(["Texting is not in your contract, so there is nothing to set up."]);
    expect(email?.pill).toEqual({ tone: "neutral", words: "Not live at every store yet" });
  });

  it("claim neither way for a managed channel that is not live while the contract is unknown", () => {
    for (const [contract, line] of [
      [{ state: "loading" }, "Checking your contract."],
      [{ state: "failed" }, "We could not check your contract just now."],
    ] as const) {
      const [sms] = cards(overview("Managed", "Managed"), [], [], contract);
      expect(sms?.pill, line).toBeUndefined();
      expect(sms?.lines, line).toEqual(["DealerDynamo runs this account for you, so there are no keys to enter.", line]);
      const [live] = cards(overview("Managed", "Managed", true), [], [], contract);
      expect(live?.pill, line).toEqual({ tone: "good", words: "Live" });
    }
  });
});
