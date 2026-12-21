import { describe, expect, it } from "vitest";
import { workspaceWords } from "./workspaceWords";

/** Every string the words module can produce, with sample values. */
function allWords(value: unknown): string[] {
  if (typeof value === "string") return [value];
  if (typeof value === "function") {
    const fn = value as (...args: unknown[]) => unknown;
    const samples: unknown[][] = [["Sms", "Outbound"], ["Email", "Inbound"], [90], [undefined], ["Harbor Motors", "Sms"]];
    return samples.flatMap((args) => {
      try {
        return allWords(fn(...args));
      } catch {
        return [];
      }
    });
  }
  if (typeof value === "object" && value !== null) return Object.values(value).flatMap(allWords);
  return [];
}

describe("workspaceWords", () => {
  it("say store never rooftop, and use no em or en dash", () => {
    const words = allWords(workspaceWords);
    expect(words.length).toBeGreaterThan(80);
    for (const word of words) {
      expect(word).not.toMatch(/rooftop/i);
      expect(word).not.toMatch(/[\u2013\u2014]/);
    }
  });

  // Final review B Minor 16: the template preview's merge-field words are feature text, kept here with the rest.
  it("hold the merge-field words of the template preview", () => {
    expect(workspaceWords.composer.mergeFields).toEqual({
      "customer.firstname": "[first name]",
      "customer.lastname": "[last name]",
      "salesperson.name": "[your name]",
      "salesperson.email": "[your email]",
      "rooftop.name": "[store name]",
      "rooftop.phone": "[store phone]",
      "vehicle.year": "[vehicle year]",
      "vehicle.make": "[vehicle make]",
      "vehicle.model": "[vehicle model]",
      "appointment.start": "[appointment time]",
    });
  });
});
