// @vitest-environment node
import { existsSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { ESLint } from "eslint";
import { describe, expect, it } from "vitest";

/**
 * Chat (src/features/chat) reads the time only from the injected `now` (`systemNow` in the app, a fixed clock in tests), like the other
 * areas whose screens depend on the date: ESLint refuses the real clock there. The probes lint samples at real file paths.
 */
const root = fileURLToPath(new URL("..", import.meta.url));

describe("ESLint keeps the real clock out of chat", () => {
  const eslint = new ESLint({ cwd: root });
  const slow = 120_000;

  async function clockMessages(filePath: string, source: string): Promise<string[]> {
    expect(existsSync(join(root, filePath)), filePath).toBe(true);
    const [result] = await eslint.lintText(source, { filePath });
    const messages = result?.messages ?? [];
    expect(messages.filter((message) => message.fatal === true)).toEqual([]);
    return messages.filter((message) => message.ruleId === "no-restricted-syntax").map((message) => message.message);
  }

  it("Chat_files_have_no_real_clock", async () => {
    for (const file of ["src/features/chat/chatModel.ts", "src/features/chat/parts/ConversationView.tsx"]) {
      expect(await clockMessages(file, "export const now = new Date();\n")).toEqual(["Read the time from the injected `now` clock."]);
      expect(await clockMessages(file, "export const now = Date.now();\n")).toEqual(["Read the time from the injected `now` clock."]);
    }
    expect(await clockMessages("src/features/chat/chatModel.ts", 'export const at = new Date("2026-12-10T15:00:00Z");\n')).toEqual([]);
  }, slow);
});
