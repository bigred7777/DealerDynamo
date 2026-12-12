import { createHmac } from "node:crypto";

/**
 * Authenticator codes (RFC 6238: HMAC-SHA1, 30-second steps, 6 digits), the kind the development operator's authenticator app shows.
 * The secret is the base32 setup key from the enrolment page; it is never written in a spec.
 */

const stepSeconds = 30;
const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

/** Decodes a base32 key as authenticator apps accept it: spaces and padding ignored, any case. */
export function base32Decode(key: string): Buffer {
  const clean = key.replace(/[\s=-]/g, "").toUpperCase();
  let bits = 0;
  let value = 0;
  const bytes: number[] = [];
  for (const char of clean) {
    const index = alphabet.indexOf(char);
    if (index < 0) throw new Error("The authenticator key is not base32 (letters A to Z and digits 2 to 7).");
    value = (value << 5) | index;
    bits += 5;
    if (bits >= 8) {
      bytes.push((value >>> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return Buffer.from(bytes);
}

/** The time step a moment falls in. */
export function stepAt(epochMs: number): number {
  return Math.floor(epochMs / 1000 / stepSeconds);
}

/** The 6-digit code of `step` for `key` (RFC 4226 dynamic truncation). */
export function codeForStep(key: string, step: number): string {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const digest = createHmac("sha1", base32Decode(key)).update(counter).digest();
  const offset = (digest[digest.length - 1] ?? 0) & 0x0f;
  const binary = digest.readUInt32BE(offset) & 0x7fffffff;
  return String(binary % 1_000_000).padStart(6, "0");
}

/** Milliseconds from `epochMs` until `step` begins (0 when it already has). */
export function msUntilStep(step: number, epochMs: number): number {
  return Math.max(0, step * stepSeconds * 1000 - epochMs);
}

/** Where the last time step a code was sent for is kept: a file for the long-lived operator, memory for a throwaway account. */
export interface StepStore {
  last(): number;
  save(step: number): void;
}

/** A step store in memory, for an account that lives only as long as one run of the suite (nothing is written to disk). */
export function memoryStepStore(): StepStore {
  let last = 0;
  return {
    last: () => last,
    save: (step) => {
      last = step;
    },
  };
}

/**
 * A code from a time step no earlier sign-in of this account used. Waiting for the clock (at most one 30-second step) is the
 * authenticator's own rule, not a wait for the page: the server accepts each code once.
 */
export async function freshCode(key: string, steps: StepStore): Promise<string> {
  const step = Math.max(stepAt(Date.now()), steps.last() + 1);
  const wait = msUntilStep(step, Date.now());
  if (wait > 0) {
    await new Promise((resolve) => {
      setTimeout(resolve, wait + 250);
    });
  }
  steps.save(step);
  return codeForStep(key, step);
}
