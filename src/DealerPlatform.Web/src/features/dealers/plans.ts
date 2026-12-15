/**
 * The plans a new dealer can start on. There is no endpoint that lists plans, so this copies what the server accepts, which is
 * decided in two places that must agree:
 * - the seeded plan rows, `ReferenceData.Plans` (src/DealerPlatform.Data/Seed/ReferenceData.cs), and
 * - the plan-to-module mapping inside `platform.usp_CreateTenantV2` (src/DealerPlatform.Data/Sql/Repeatable/119_usp_create_tenant_v2.sql),
 *   which refuses a plan it has no modules for ("Unknown plan."). Its predecessor `platform.usp_CreateTenant`
 *   (110_usp_create_tenant.sql) holds a second copy of the mapping that must stay in step with 119 until people data encryption
 *   Task 7 makes it refuse every call.
 * config/planCodes.test.ts reads ReferenceData.cs and the 110 copy and fails when this list differs from the codes in both.
 */
export interface PlanOption {
  /** The value sent to the server. */
  code: string;
  /** What staff see: the plan's name and what it includes. */
  label: string;
}

export const planOptions: readonly PlanOption[] = [
  { code: "crm", label: "CRM" },
  { code: "crm-web", label: "CRM and websites" },
  { code: "dms", label: "Full DMS (CRM, websites and dealer management)" },
];
