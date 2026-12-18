import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { allowRemoteVariable } from "../../config/e2eTarget";

/**
 * Raw access to the local stack's database: a set-up for a state the product itself never allows (account recovery Task 5: a dealership
 * whose only administrator is deactivated; People always keeps one Active administrator), and a read-only search for a person's plain name
 * and address (people data encryption Task 9). It runs `sqlcmd` inside the AppHost's SQL Server container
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
function docker(args: string[], what: string, timeoutMs = dockerTimeoutMs): string {
  try {
    return execFileSync("docker", args, { encoding: "utf8", timeout: timeoutMs, killSignal: "SIGKILL", maxBuffer: 16 * 1024 * 1024 });
  } catch (error) {
    const failure = error as { code?: string; signal?: string | null; status?: number | null };
    let reason: string;
    if (failure.code === "ETIMEDOUT" || failure.signal === "SIGKILL")
      reason = `it did not finish within ${String(timeoutMs / 1000)} seconds`;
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

/**
 * Runs `query` against the DealerPlatform database as the container's administrator and returns what it printed (no headers). `seconds`:
 * how long sqlcmd lets the query run (the docker call gets 30 seconds more).
 */
function runSql(query: string, what = "The raw database set-up", seconds = 30): string {
  return docker(
    [
      "exec",
      sqlContainer(),
      "bash",
      "-c",
      // The password stays inside the container: expanded by its own shell, never on this machine's command line. -t: a query that
      // runs longer than `seconds` (30 for a set-up) is stopped by sqlcmd itself (the docker timeout above is the backstop). -I: QUOTED_IDENTIFIER ON,
      // which sqlcmd leaves OFF by default and SQL Server requires for any write to a table with a filtered index (platform.User had one from
      // people data encryption Task 1 to Task 7; other tables have them, so the switch stays).
      '/opt/mssql-tools18/bin/sqlcmd -C -b -I -t "$1" -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -d DealerPlatform -h -1 -W -Q "$0"',
      query,
      String(seconds),
    ],
    what,
    (seconds + 30) * 1000,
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

/** What the search accepts: letters, marks, digits, space and . ' + @ % \ _ - (no `$`: sqlcmd would read `$(...)` as a variable). */
const searchableText = /^[\p{L}\p{M}\p{N} .'+@%\\_-]{6,200}$/u;

/** `text` as JSON string content with every character but ASCII letters and digits written `\uXXXX`, so the SQL sent stays ASCII. */
function asciiJson(text: string): string {
  return Array.from(text)
    .flatMap((ch) => (ch.length === 2 ? [ch.charAt(0), ch.charAt(1)] : [ch]))
    .map((unit) => (/^[A-Za-z0-9]$/.test(unit) ? unit : `\\u${unit.charCodeAt(0).toString(16).padStart(4, "0").toUpperCase()}`))
    .join("");
}

/** The same, every character escaped (letters too): a JSON string whose raw text contains no part of `text` at all. */
function fullyEscapedJson(text: string): string {
  return Array.from(text)
    .flatMap((ch) => (ch.length === 2 ? [ch.charAt(0), ch.charAt(1)] : [ch]))
    .map((unit) => `\\u${unit.charCodeAt(0).toString(16).padStart(4, "0").toUpperCase()}`)
    .join("");
}

/** The result of one search: the number of matching values per `schema.table.column` (only those with matches). Names and counts, never a value. */
export interface SearchResult {
  total: number;
  byColumn: Record<string, number>;
}

/**
 * People data encryption Task 9: searches the local stack's database, read only, for any of `texts` in plain form, with the dealership
 * `tenantId` in SESSION_CONTEXT (row-level security satisfied as the API does it). Searched:
 * - every text column (`char`, `nchar`, `varchar`, `nvarchar`, `text`, `ntext`, `xml`, `sql_variant`, chosen by the column's base system
 *   type, so a column of an alias type over one of them is searched too) of every table of the database: rows of the dealership
 *   where the table has a `TenantId` column (whether row-level security covers it or not, as `identity.Invite`), every row otherwise. Each
 *   value is matched as it is stored and, where it is JSON, decoded: every key and every value of every nested object and array
 *   (`OPENJSON`), because the application's JSON writer escapes `+`, `<`, `>`, apostrophes and every non-ASCII letter (`\u00EB`), while
 *   the rewritten change-log rows hold unescaped markers. Case and accents are ignored (`Latin1_General_100_CI_AI`);
 * - every `binary` and `varbinary` column of `platform.User` and of schema `identity`, for the UTF-16 and the UTF-8 bytes of each text (the
 *   ciphertexts must not hold the plain value). Bytes are compared as they are: pass the spellings to look for.
 *
 * Returns the number of matching values per column. Before answering, it checks in the same statement that the search could have found
 * something, and throws (naming only the check) if not: the dealership has people under its SESSION_CONTEXT; at least one column was
 * searched; and five made-up values exist
 * only inside the query (nothing is written anywhere): the first text plain, as JSON with every character escaped (found only by
 * decoding), the same nested two levels down (found only by descending), and its UTF-16 and UTF-8 bytes (found only by the byte search).
 * It also checks that the texts reached SQL Server unchanged (a hash of what it decoded). These checks prove the search's machinery, not that
 * a given table's real rows were read: a caller that needs that asserts a hit in that table's column (people-encryption.spec.ts does, for
 * the change log). Only the suite's own made-up values may be passed
 * (`searchableText`); nothing searched for is ever printed, not even on failure.
 */
export function searchDealershipForText(tenantId: string, texts: string[]): SearchResult {
  if (!guid.test(tenantId)) throw new Error("Not a dealer id.");
  if (texts.length === 0) throw new Error("Nothing to search for.");
  for (const text of texts) if (!searchableText.test(text)) throw new Error("Not a test value.");
  const needles = `[${texts.map((t) => `"${asciiJson(t)}"`).join(",")}]`;
  const first = texts[0] ?? "";
  const controlJson = `{"a":"${fullyEscapedJson(first)}"}`;
  const nestedJson = `{"a":[{"b":["${fullyEscapedJson(first)}"]}]}`;
  const expectedHash = createHash("sha256").update(Buffer.from(texts.join("\n"), "utf16le")).digest("hex").toUpperCase();

  const output = runSql(
    `
SET NOCOUNT ON;
DECLARE @tenant uniqueidentifier = '${tenantId}';
DECLARE @needles nvarchar(max) = N'${needles}';
DECLARE @first nvarchar(max) = JSON_VALUE(@needles, '$[0]');
EXEC sys.sp_set_session_context @key = N'TenantId', @value = @tenant;

DECLARE @textQuery nvarchar(max) = N'
  WITH nodes AS (
      SELECT s.rid, j.[key] AS k, j.[value] AS val, j.[type] AS ty
      FROM src s CROSS APPLY OPENJSON(CASE WHEN ISJSON(s.v) = 1 THEN s.v END) j
      UNION ALL
      SELECT n.rid, c.[key], c.[value], c.[type]
      FROM nodes n CROSS APPLY OPENJSON(CASE WHEN n.ty IN (4, 5) THEN n.val END) c),
  cand AS (
      SELECT rid, v AS x FROM src
      UNION ALL SELECT rid, k FROM nodes
      UNION ALL SELECT rid, val FROM nodes WHERE ty NOT IN (4, 5))
  SELECT @hits = COUNT(DISTINCT c.rid)
  FROM cand c CROSS JOIN OPENJSON(@needles) nd
  WHERE CHARINDEX(nd.[value] COLLATE Latin1_General_100_CI_AI, c.x COLLATE Latin1_General_100_CI_AI) > 0
  OPTION (MAXRECURSION 100);';
DECLARE @binaryMatch nvarchar(max) = N'
  EXISTS (SELECT 1 FROM OPENJSON(@needles) nd
          WHERE CHARINDEX(CAST(nd.[value] AS varbinary(max)), b) > 0
             OR CHARINDEX(CAST(CAST(nd.[value] COLLATE Latin1_General_100_CI_AS_SC_UTF8 AS varchar(max)) AS varbinary(max)), b) > 0)';
DECLARE @params nvarchar(200) = N'@needles nvarchar(max), @tenant uniqueidentifier, @ctl nvarchar(max), @hits int OUTPUT';
DECLARE @hits int, @sql nvarchar(max), @ctl nvarchar(max);

-- The checks that the search can see: the hash of the decoded texts, people under the dealership's context, five made-up values.
SELECT 'HASH|' + CONVERT(varchar(64), HASHBYTES('SHA2_256', CAST(
    (SELECT STRING_AGG(CAST([value] AS nvarchar(max)), NCHAR(10)) WITHIN GROUP (ORDER BY CAST([key] AS int)) FROM OPENJSON(@needles))
    AS varbinary(max))), 2);
SELECT 'PEOPLE|' + CAST((SELECT COUNT(*) FROM platform.[User] WHERE TenantId = @tenant) AS varchar(12));
SET @sql = N'WITH src AS (SELECT CAST(1 AS bigint) AS rid, CAST(@ctl AS nvarchar(max)) AS v), ' + STUFF(@textQuery, 1, CHARINDEX(N'nodes AS', @textQuery) - 1, N'');
SET @ctl = @first;
EXEC sys.sp_executesql @sql, @params, @needles = @needles, @tenant = @tenant, @ctl = @ctl, @hits = @hits OUTPUT;
SELECT 'CONTROL|plain|' + CAST(@hits AS varchar(12));
SET @ctl = N'${controlJson}';
EXEC sys.sp_executesql @sql, @params, @needles = @needles, @tenant = @tenant, @ctl = @ctl, @hits = @hits OUTPUT;
SELECT 'CONTROL|escaped JSON|' + CAST(@hits AS varchar(12));
SET @ctl = N'${nestedJson}';
EXEC sys.sp_executesql @sql, @params, @needles = @needles, @tenant = @tenant, @ctl = @ctl, @hits = @hits OUTPUT;
SELECT 'CONTROL|nested JSON|' + CAST(@hits AS varchar(12));
SET @sql = N'SELECT @hits = COUNT(*) FROM (VALUES (CAST(@ctl AS varbinary(max)))) x(b) WHERE ' + @binaryMatch;
EXEC sys.sp_executesql @sql, @params, @needles = @needles, @tenant = @tenant, @ctl = @first, @hits = @hits OUTPUT;
SELECT 'CONTROL|UTF-16 bytes|' + CAST(@hits AS varchar(12));
SET @sql = N'SELECT @hits = COUNT(*) FROM (VALUES (CAST(CAST(@ctl COLLATE Latin1_General_100_CI_AS_SC_UTF8 AS varchar(max)) AS varbinary(max)))) x(b) WHERE ' + @binaryMatch;
EXEC sys.sp_executesql @sql, @params, @needles = @needles, @tenant = @tenant, @ctl = @first, @hits = @hits OUTPUT;
SELECT 'CONTROL|UTF-8 bytes|' + CAST(@hits AS varchar(12));

-- The real search.
DECLARE @schema sysname, @table sysname, @column sysname, @binary bit, @perTenant bit, @searched int = 0;
-- By the column's base system type (sys.types row of c.system_type_id): an alias type over nvarchar is an nvarchar column here.
DECLARE columns CURSOR LOCAL FAST_FORWARD FOR
    SELECT s.name, t.name, c.name, IIF(ty.name IN (N'binary', N'varbinary'), 1, 0),
           IIF(EXISTS (SELECT 1 FROM sys.columns tc WHERE tc.object_id = t.object_id AND tc.name = N'TenantId'), 1, 0)
    FROM sys.tables t
    JOIN sys.schemas s ON s.schema_id = t.schema_id
    JOIN sys.columns c ON c.object_id = t.object_id
    JOIN sys.types ty ON ty.user_type_id = c.system_type_id
    WHERE t.is_ms_shipped = 0
      AND (ty.name IN (N'char', N'nchar', N'varchar', N'nvarchar', N'text', N'ntext', N'xml', N'sql_variant')
           OR (ty.name IN (N'binary', N'varbinary') AND ((s.name = N'platform' AND t.name = N'User') OR s.name = N'identity')))
    ORDER BY s.name, t.name, c.column_id;
OPEN columns;
FETCH NEXT FROM columns INTO @schema, @table, @column, @binary, @perTenant;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF @binary = 1
        SET @sql = N'SELECT @hits = COUNT(*) FROM (SELECT CAST(' + QUOTENAME(@column) + N' AS varbinary(max)) AS b FROM '
            + QUOTENAME(@schema) + N'.' + QUOTENAME(@table) + IIF(@perTenant = 1, N' WHERE TenantId = @tenant', N'') + N') x WHERE ' + @binaryMatch;
    ELSE
        SET @sql = N'WITH src AS (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS rid, CAST(' + QUOTENAME(@column) + N' AS nvarchar(max)) AS v FROM '
            + QUOTENAME(@schema) + N'.' + QUOTENAME(@table) + IIF(@perTenant = 1, N' WHERE TenantId = @tenant', N'') + N'), '
            + STUFF(@textQuery, 1, CHARINDEX(N'nodes AS', @textQuery) - 1, N'');
    EXEC sys.sp_executesql @sql, @params, @needles = @needles, @tenant = @tenant, @ctl = NULL, @hits = @hits OUTPUT;
    SET @searched += 1;
    IF @hits > 0
        SELECT 'HIT|' + @schema + N'.' + @table + N'.' + @column + N'|' + CAST(@hits AS nvarchar(12));
    FETCH NEXT FROM columns INTO @schema, @table, @column, @binary, @perTenant;
END;
CLOSE columns;
DEALLOCATE columns;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
SELECT 'COLUMNS|' + CAST(@searched AS varchar(12));
SELECT 'DONE|';
`,
    "The database search",
    240,
  );

  const lines = output.split("\n").map((line) => line.trim());
  if (!lines.includes("DONE|")) throw new Error("The database search did not finish.");
  if (!lines.includes(`HASH|${expectedHash}`)) throw new Error("The texts did not reach the database unchanged.");
  const people = Number(lines.find((line) => line.startsWith("PEOPLE|"))?.slice("PEOPLE|".length) ?? "0");
  if (!(people > 0)) throw new Error("The database search sees no person of the dealership: SESSION_CONTEXT is not in effect.");
  const columns = Number(lines.find((line) => line.startsWith("COLUMNS|"))?.slice("COLUMNS|".length) ?? "0");
  if (!(columns > 0)) throw new Error("The database search searched no column.");
  for (const control of ["plain", "escaped JSON", "nested JSON", "UTF-16 bytes", "UTF-8 bytes"]) {
    const line = lines.find((l) => l.startsWith(`CONTROL|${control}|`));
    if (line === undefined || Number(line.split("|")[2]) !== 1) throw new Error(`The database search is blind to ${control}.`);
  }
  const byColumn: Record<string, number> = {};
  let total = 0;
  for (const line of lines.filter((l) => l.startsWith("HIT|"))) {
    const [, column, count] = line.split("|");
    const hits = Number(count);
    byColumn[column ?? "?"] = hits;
    total += hits;
  }
  return { total, byColumn };
}
