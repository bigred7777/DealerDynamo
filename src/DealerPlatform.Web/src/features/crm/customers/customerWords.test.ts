import { describe, expect, it } from "vitest";
import { customerDisplayName, customerWords } from "./customerWords";

describe("customerDisplayName", () => {
  // The cases of the server's rule (`CustomerNames_Display`, Task 3), with "Customer with no name" where the server has none.
  it.each([
    ["Business", "Avery", "Fleet", "Harbor Fleet LLC", "Harbor Fleet LLC"],
    ["Business", "Avery", "Fleet", null, "Avery Fleet"],
    ["Business", null, null, "  Harbor Fleet LLC ", "Harbor Fleet LLC"],
    ["Individual", " Jordan ", "Sample", null, "Jordan Sample"],
    ["Individual", "Jordan", "Sample", "Harbor Fleet LLC", "Jordan Sample"],
    ["Individual", null, "Sample", null, "Sample"],
    ["Individual", "Jordan", " ", null, "Jordan"],
    ["Individual", null, null, "Harbor Fleet LLC", "Harbor Fleet LLC"],
    ["Individual", " ", "", "  ", "Customer with no name"],
    ["Business", null, null, null, "Customer with no name"],
  ] as const)("%s %j %j %j reads %j", (type, firstName, lastName, companyName, expected) => {
    expect(customerDisplayName({ type, firstName, lastName, companyName })).toBe(expected);
  });
});

describe("customerWords", () => {
  const all: string[] = [];
  const collect = (value: unknown) => {
    if (typeof value === "string") all.push(value);
    else if (typeof value === "function") {
      const said: unknown = (value as (...rest: string[]) => unknown)("X", "Y");
      collect(said);
    } else if (typeof value === "object" && value !== null) Object.values(value).forEach(collect);
  };
  collect(customerWords);

  it("has words to check", () => {
    expect(all.length).toBeGreaterThan(80);
  });

  it("never says rooftop and has no em or en dashes", () => {
    expect(all.filter((text) => /rooftop|\u2014|\u2013/i.test(text))).toEqual([]);
  });

  it("dates read as 18 Dec 2026 where the words carry one", () => {
    expect(customerWords.consent.agreed("Sms", "12 Dec 2026")).toBe("Agreed to texts on 12 Dec 2026");
    expect(customerWords.consent.optedOut("Email", "12 Dec 2026")).toBe("Asked not to get email on 12 Dec 2026");
    expect(customerWords.consent.bounced("10 Dec 2026")).toBe("Email bounced on 10 Dec 2026");
  });
});
