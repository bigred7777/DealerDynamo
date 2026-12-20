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
});
