// Fails when src/api/schema.d.ts is out of date with openapi/v1.json: regenerates the types into a temporary file and compares.
// A Node script rather than shell, so it runs the same on Linux, macOS and Windows.
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const snapshot = join(root, "openapi", "v1.json");
const committed = join(root, "src", "api", "schema.d.ts");

const require = createRequire(import.meta.url);
const packageJsonPath = require.resolve("openapi-typescript/package.json");
const { bin } = JSON.parse(readFileSync(packageJsonPath, "utf8"));
const cli = join(dirname(packageJsonPath), typeof bin === "string" ? bin : bin["openapi-typescript"]);

const workDir = mkdtempSync(join(tmpdir(), "dp-check-api-"));
const generated = join(workDir, "schema.d.ts");
// Failures set process.exitCode instead of calling process.exit, so the finally block always removes the temporary folder.
try {
  const run = spawnSync(process.execPath, [cli, snapshot, "-o", generated], { cwd: root, encoding: "utf8" });
  if (run.error !== undefined || run.status !== 0) {
    process.stderr.write(run.error?.message ?? `${run.stdout ?? ""}${run.stderr ?? ""}`);
    console.error("\ncheck:api: openapi-typescript failed.");
    process.exitCode = 1;
  } else {
    // Compare without line-ending differences (a Windows checkout may convert the committed file to CRLF).
    const normalize = (text) => text.replace(/\r\n/g, "\n");
    const expected = normalize(readFileSync(generated, "utf8"));
    let actual;
    try {
      actual = normalize(readFileSync(committed, "utf8"));
    } catch {
      actual = undefined;
    }

    if (actual === expected) {
      console.log("check:api: src/api/schema.d.ts is up to date with openapi/v1.json.");
    } else {
      console.error("check:api: src/api/schema.d.ts does not match openapi/v1.json. Run `npm run gen:api` and commit the result.");
      process.exitCode = 1;
    }
  }
} finally {
  rmSync(workDir, { recursive: true, force: true });
}
