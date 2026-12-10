/**
 * Windows zone ids confirmed present in `sys.time_zone_info` of the SQL Server image the server tests pin
 * (tests/DealerPlatform.Testing/SqlServerFixture.cs: mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04), checked on
 * 10 Dec 2026 with `SELECT name, current_utc_offset, is_currently_dst FROM sys.time_zone_info WHERE name IN (...)`. Only the ids
 * the new-dealer form offers (or might) are listed. If the form gains a zone, check it against that image first and add it here.
 */
export const verifiedSqlServerTimeZones: readonly string[] = [
  "Alaskan Standard Time",
  "Aleutian Standard Time",
  "Atlantic Standard Time",
  "Canada Central Standard Time",
  "Central Standard Time",
  "Eastern Standard Time",
  "Hawaiian Standard Time",
  "Mountain Standard Time",
  "Newfoundland Standard Time",
  "Pacific Standard Time",
  "SA Pacific Standard Time",
  "SA Western Standard Time",
  "US Eastern Standard Time",
  "US Mountain Standard Time",
  "Yukon Standard Time",
];
