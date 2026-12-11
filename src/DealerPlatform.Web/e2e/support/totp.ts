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
