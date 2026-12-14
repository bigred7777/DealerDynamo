import { describe, expect, it } from "vitest";
import * as words from "./peopleWords";
import { aboutMinutes, resetTooManyLine, tooManyLine } from "./peopleWords";

/** Every sentence of the People pages, with "Sam Example" for a name and 1 Dec 2026 for a day. */
function everySentence(): string[] {
  const out: string[] = [];
  const visit = (value: unknown) => {
    if (typeof value === "string") out.push(value);
    else if (typeof value === "function") out.push(String((value as (a: unknown) => unknown)("Sam Example")));
    else if (typeof value === "object" && value !== null) Object.values(value).forEach(visit);
  };
  Object.values(words).forEach(visit);
  return out;
}

describe("peopleWords", () => {
  it("Says_when_to_try_again", () => {
    expect(aboutMinutes(1)).toBe("about a minute");
    expect(aboutMinutes(60)).toBe("about a minute");
    expect(aboutMinutes(61)).toBe("about 2 minutes");
    expect(aboutMinutes(3600)).toBe("about 60 minutes");
    expect(tooManyLine(600)).toBe("Your dealership can send up to 20 invitation emails an hour. Try again in about 10 minutes.");
    expect(tooManyLine(undefined)).toBe("Your dealership can send up to 20 invitation emails an hour. Try again later.");
    expect(resetTooManyLine(30)).toBe("Your dealership can reset two-factor up to 10 times an hour. Try again in about a minute.");
    expect(resetTooManyLine(720)).toBe("Your dealership can reset two-factor up to 10 times an hour. Try again in about 12 minutes.");
    expect(resetTooManyLine(undefined)).toBe("Your dealership can reset two-factor up to 10 times an hour. Try again later.");
  });

  it("Is_in_the_dealers_voice", () => {
    const sentences = everySentence();
    expect(sentences.length).toBeGreaterThan(80);
    for (const sentence of sentences) {
      expect(sentence, sentence).not.toMatch(/[—–]/);
      expect(sentence, sentence).not.toMatch(/Group Admin|tenant|rooftop|user\b|operator|impersonat/i);
    }
  });
});
