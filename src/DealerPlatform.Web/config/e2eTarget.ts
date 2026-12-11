// Where the end-to-end suite may run, kept free of Playwright imports so it can be unit-tested (config/e2eTarget.test.ts).

/** The override for running the suite against a host that is not this machine. */
export const allowRemoteVariable = "DP_E2E_ALLOW_REMOTE";

const localHosts = new Set(["localhost", "127.0.0.1", "[::1]"]);

/**
 * The address `value` (from `variable`), checked: the suite creates dealers that cannot be deleted, so it runs only against this
 * machine (`localhost`, `127.0.0.1` or `::1`) unless `DP_E2E_ALLOW_REMOTE=1` is set. Throws, naming the variable, otherwise.
 */
export function localTarget(value: string, variable: string, env: Readonly<Record<string, string | undefined>>): string {
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    throw new Error(`${variable} ("${value}") is not a URL. Set it as https://localhost:port.`);
  }
  if (localHosts.has(url.hostname.toLowerCase()) || env[allowRemoteVariable] === "1") return value;
  throw new Error(
    `${variable} points at ${url.hostname}, which is not this machine. The end-to-end suite creates test dealers that cannot be deleted, ` +
      `so it runs only against localhost, 127.0.0.1 or ::1. Set ${allowRemoteVariable}=1 to run it there anyway.`,
  );
}
