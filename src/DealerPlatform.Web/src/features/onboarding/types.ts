import type { components } from "../../api/schema";

/** `GET /ops/tenants/{tenantId}/onboarding`: every track with its units and steps. */
export type OnboardingOverview = components["schemas"]["OpsOverviewView"];
export type TrackView = components["schemas"]["OpsTrackView"];
/** One unit of a track: the whole group (`rooftopId: null`) or a store. */
export type UnitView = components["schemas"]["OpsUnitView"];
/** One step as the server stores it (`NotStarted` with null `id` and `rowVersion` when it has no row yet). */
export type StepView = components["schemas"]["OpsStepView"];
export type ServerStepStatus = StepView["status"];
/** What a provisioning action answers: the step as stored after it, and the ids it created. */
export type ProvisioningView = components["schemas"]["ProvisioningView"];
export type Connection = components["schemas"]["OpsConnectionView"];

/** The server's onboarding tracks (`OnboardingTrack`), by name as the GET writes them. */
export type OnboardingTrack = "SmsBrand" | "SmsRooftop" | "EmailGroup" | "EmailRooftopDomain" | "EmailGroupDomain";

/** The two messaging channels, as the connections list names them. */
export type Channel = "Sms" | "Email";
