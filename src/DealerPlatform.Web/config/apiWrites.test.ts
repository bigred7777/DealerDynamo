// @vitest-environment node
import { fileURLToPath } from "node:url";
import { ESLint } from "eslint";
import { describe, expect, it } from "vitest";

// Screens write only through the client useAppMutation hands to a mutation function, which is bound to the session mutate() was
// called in. ESLint keeps the write-capable clients (`api`, `apiForSession`) out of every file but the few that sign in, sign out
// or implement the client. These checks run the project's own ESLint configuration on small sources at real file paths.
const root = fileURLToPath(new URL("..", import.meta.url));
const eslint = new ESLint({ cwd: root });

async function restrictedImports(filePath: string, source: string): Promise<string[]> {
  const [result] = await eslint.lintText(source, { filePath });
  return (result?.messages ?? []).filter((message) => message.ruleId === "no-restricted-imports").map((message) => message.message);
}

const screen = "src/app/Shell.tsx";
const useApi = (path: string) => `import { api } from "${path}";\nvoid api;\n`;

describe("ESLint keeps the write-capable API clients out of screens", () => {
  it("a screen cannot import api or apiForSession", async () => {
    const messages = await restrictedImports(screen, 'import { api, apiForSession } from "../api/client";\nvoid api;\nvoid apiForSession;\n');
    expect(messages).toHaveLength(2);
    expect(messages[0]).toContain("useAppMutation");
    expect(messages[0]).toContain("readApi");
  }, 60_000);

  it("a screen in a feature folder cannot either, however the path is written", async () => {
    expect(await restrictedImports("src/features/placeholder/DealerUserPlaceholderPage.tsx", useApi("../../api/client"))).toHaveLength(1);
    expect(await restrictedImports(screen, useApi("../api/client.ts"))).toHaveLength(1);
    expect(await restrictedImports(screen, 'import { api as client } from "../api/client";\nvoid client;\n')).toHaveLength(1);
    expect(await restrictedImports(screen, 'import * as client from "../api/client";\nvoid client;\n')).toHaveLength(1);
  }, 60_000);

  it("a screen can import the read-only client and the types", async () => {
    const source = 'import { readApi, type ApiClient } from "../api/client";\nvoid readApi;\nexport type T = ApiClient;\n';
    expect(await restrictedImports(screen, source)).toEqual([]);
  }, 60_000);

  it("the sign-in pages, sign-out and the client's own folder can import api", async () => {
    expect(await restrictedImports("src/features/auth/SignInPage.tsx", useApi("../../api/client"))).toEqual([]);
    expect(await restrictedImports("src/app/AuthProvider.tsx", useApi("../api/client"))).toEqual([]);
    expect(await restrictedImports("src/api/useAppMutation.ts", 'import { apiForSession } from "./client";\nvoid apiForSession;\n')).toEqual([]);
  }, 60_000);

  it("useMutation stays restricted everywhere, the allowed files included", async () => {
    const source = 'import { useMutation } from "@tanstack/react-query";\nvoid useMutation;\n';
    expect(await restrictedImports(screen, source)).toHaveLength(1);
    expect(await restrictedImports("src/features/auth/SignInPage.tsx", source)).toHaveLength(1);
  }, 60_000);
});
