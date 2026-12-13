import { describe, expect, it } from "vitest";
import { emailMessages, emailProblem, nameMessages, nameProblem, serverTrim } from "./personRules";

describe("personRules", () => {
  it("A_name_is_1_to_100_characters_after_trimming_without_hidden_characters", () => {
    expect(nameProblem("")).toBe(nameMessages.empty);
    expect(nameProblem("   ")).toBe(nameMessages.empty);
    expect(nameProblem("Sam Example")).toBeUndefined();
    expect(nameProblem(`  ${"a".repeat(100)}  `)).toBeUndefined();
    expect(nameProblem("a".repeat(101))).toBe(nameMessages.tooLong);
    for (const hidden of ["\u0007", "​", "­", " ", " ", "‮"]) {
      expect(nameProblem(`Sam${hidden}Example`)).toBe(nameMessages.hidden);
    }
    // Zero-width non-joiner and joiner are part of Persian and Indic names; the zero-width space is not.
    expect(nameProblem("Sam\u200cExample")).toBeUndefined();
    expect(nameProblem("Sam\u200dExample")).toBeUndefined();
    expect(nameProblem("Sam\u200bExample")).toBe(nameMessages.hidden);
    expect(nameMessages).toEqual({
      empty: "Enter a name.",
      tooLong: "A name is at most 100 characters.",
      hidden: "A name cannot contain hidden or control characters.",
    });
  });

  it("Trims_as_the_server_does", () => {
    // .NET's Trim() also trims U+0085 (next line), which JavaScript's trim() keeps: the page must not refuse what the server accepts.
    expect(serverTrim("\u0085 Sam Example\u0085")).toBe("Sam Example");
    expect(nameProblem("Sam\u0085")).toBeUndefined();
    expect(emailProblem("a@example.com\u0085")).toBeUndefined();
    expect(emailProblem("\u00a0\u3000a@example.com\u2028")).toBeUndefined();
    // Inside, it is still a control character.
    expect(nameProblem("Sam\u0085Example")).toBe(nameMessages.hidden);
  });

  it("An_address_is_one_plain_mailbox_of_at_most_254_bytes", () => {
    expect(emailProblem("")).toBe(emailMessages.empty);
    expect(emailProblem("  ")).toBe(emailMessages.empty);
    for (const ok of [
      "sam@example.com",
      "  sam.example+tag@example.com  ",
      "s@example.co",
      "sam@mail.example.com",
      "sam@123.example.com",
    ]) {
      expect(emailProblem(ok)).toBeUndefined();
    }
    for (const bad of [
      "sam",
      "@example.com",
      "sam@",
      "sam@@example.com",
      "sam@example@example.com",
      '"sam"@example.com',
      "sam@[192.0.2.1]",
      "sam@192.0.2.1",
      "sam@example.com.",
      "sam example@example.com",
      "sam@exam​ple.com",
      "sam­@example.com",
      "sam﻿@example.com",
      "sam@example.com x",
    ]) {
      expect(emailProblem(bad), bad).toBe(emailMessages.invalid);
    }
    // Bytes, not characters: "é" is two bytes in UTF-8, so 254 characters with one "é" are 255 bytes.
    const local = "a".repeat(64);
    const at254 = `${local}@${"b".repeat(185)}.com`;
    expect(new TextEncoder().encode(at254).length).toBe(254);
    expect(emailProblem(at254)).toBeUndefined();
    expect(emailProblem(`${local}@${"b".repeat(184)}é.com`)).toBe(emailMessages.tooLong);
    expect(emailMessages).toEqual({
      empty: "Enter an email address.",
      tooLong: "This address is too long to sign in with.",
      invalid: "Enter a valid email address, like name@example.com.",
    });
  });
});
