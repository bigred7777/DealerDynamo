import { execFileSync } from "node:child_process";
import { allowRemoteVariable } from "../../config/e2eTarget";

/**
 * Raw set-up in the local stack's database, for a state the product itself never allows (account recovery Task 5: a dealership whose only
 * administrator is deactivated; People always keeps one Active administrator). It runs `sqlcmd` inside the AppHost's SQL Server container
 * (`docker exec`), signed in with the container's own administrator password, which the container holds in its environment
 * (`MSSQL_SA_PASSWORD`): nothing secret is read, written or passed here. Local stack only, like the whole suite (config/e2eTarget.ts).
 *
 * - DP_E2E_SQL_CONTAINER: the container's name, when it is not the AppHost's `sql-...` container this finds by itself (the one holding
 *   the AppHost's `...-sql-data` volume).
 * - DP_E2E_ALLOW_REMOTE=1 (a suite pointed at another machine): refused. The container is on this machine, so its database is not the one
 *   the suite is talking to.
 *
 * Call `rawSetupAvailable()` first (before creating anything), so a missing Docker or container fails the spec at once, not halfway.
 */

/** How long one `docker` call may take before it is stopped and the test fails (a blocked query must not hang the run). */
const dockerTimeoutMs = 60_000;

/** Runs `docker` with `args`; a call that times out or fails throws `what` with the reason, never the command line. */
function docker(args: string[], what: string): string {
  try {
    return execFileSync("docker", args, { encoding: "utf8", timeout: dockerTimeoutMs, killSignal: "SIGKILL" });
  } catch (error) {
    const failure = error as { code?: string; signal?: string | null; status?: number | null };
    let reason: string;
    if (failure.code === "ETIMEDOUT" || failure.signal === "SIGKILL")
      reason = `it did not finish within ${String(dockerTimeoutMs / 1000)} seconds`;
    else if (typeof failure.status === "number") reason = `docker ended with exit code ${String(failure.status)}`;
    else if (failure.code === "ENOENT") reason = "docker could not be run (ENOENT). Is Docker installed, running and on PATH?";
    else reason = `docker could not be run (${failure.code ?? "unknown error"})`;
    throw new Error(`${what} failed: ${reason.endsWith("?") ? reason : `${reason}.`}`);
  }
}

/** Throws when the suite was pointed at another machine: the raw set-up reaches only this machine's container. */
function refuseRemote(): void {
  if (process.env[allowRemoteVariable] === "1") {
    throw new Error(
      `The raw database set-up works only against the local stack: it changes this machine's SQL Server container, not the database of ` +
        `the machine ${allowRemoteVariable}=1 points the suite at. Run this spec against the local stack, without ${allowRemoteVariable}.`,
    );
  }
}

/** The AppHost's SQL Server container. */
function sqlContainer(): string {
  refuseRemote();
  const configured = process.env["DP_E2E_SQL_CONTAINER"];
  if (configured !== undefined && configured !== "") return configured;
  const listed = docker(
    ["ps", "--format", '{{.Names}}\t{{.Label "com.microsoft.developer.usvc-dev.mountsLabel"}}'],
    "Listing the containers",
  );
  const found = listed
    .split("\n")
    .map((line) => line.split("\t"))
    .filter(([name, mounts]) => name?.startsWith("sql-") === true && /dealerplatform\.apphost-[^,]*-sql-data/i.test(mounts ?? ""))
    .map(([name]) => name ?? "");
  if (found.length !== 1) {
    throw new Error(
      `Expected one running AppHost SQL Server container (sql-..., with the AppHost's sql-data volume), found ${String(found.length)}. ` +
        "Is `aspire run` up? Otherwise set DP_E2E_SQL_CONTAINER to its name.",
    );
  }
  return found[0] ?? "";
}

/** Runs `query` against the DealerPlatform database as the container's administrator and returns what it printed (no headers). */
function runSql(query: string): string {
  return docker(
    [
      "exec",
      sqlContainer(),
      "bash",
      "-c",
      // The password stays inside the container: expanded by its own shell, never on this machine's command line. -t 30: a query that
      // waits on a lock longer than 30 seconds is stopped by sqlcmd itself (the docker timeout above is the backstop). -I: QUOTED_IDENTIFIER ON,
      // which sqlcmd leaves OFF by default and SQL Server requires for any write to a table with a filtered index (platform.User had one from
      // people data encryption Task 1 to Task 7; other tables have them, so the switch stays).
      '/opt/mssql-tools18/bin/sqlcmd -C -b -I -t 30 -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -d DealerPlatform -h -1 -W -Q "$0"',
      query,
    ],
    "The raw database set-up",
  ).trim();
}

/**
 * Checks, before a spec creates anything, that the raw set-up can run: the suite targets this machine, `docker` runs, and exactly one
 * AppHost SQL Server container is found (or DP_E2E_SQL_CONTAINER names one that is running). Throws the same plain reasons as the set-up.
 */
export function rawSetupAvailable(): void {
  const container = sqlContainer();
  docker(["exec", container, "true"], "Reaching the SQL Server container");
}

const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * Deactivates the Active person `userId` of the dealership `tenantId` straight in the database, as if done long ago by means this suite
 * cannot reproduce: no audit row, no History entry, no cache eviction (call it before the person signs in). The person is found by id: since
 * people data encryption Task 7 the database holds no plain address to find them by (the caller passes `adminUserId` from the create-dealer
 * answer). The row-level security policy is satisfied the way the API does it, with the dealership pinned in SESSION_CONTEXT. Fails unless
 * exactly one row changed.
 */
export function deactivateByRawSetup(tenantId: string, userId: string): void {
  if (!guid.test(tenantId)) throw new Error("Not a dealer id.");
  if (!guid.test(userId)) throw new Error("Not a person id.");
  const changed = runSql(
    "SET NOCOUNT ON; " +
      `DECLARE @tenant uniqueidentifier = '${tenantId}'; ` +
      `DECLARE @user uniqueidentifier = '${userId}'; ` +
      "EXEC sys.sp_set_session_context @key = N'TenantId', @value = @tenant; " +
      "UPDATE platform.[User] SET Status = N'Disabled' WHERE TenantId = @tenant AND Id = @user AND Status = N'Active'; " +
      "SELECT @@ROWCOUNT;",
  );
  if (changed !== "1") throw new Error(`The raw deactivation changed ${changed} rows, not 1.`);
}
