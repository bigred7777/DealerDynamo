import type { components, paths } from "../../api/schema";

/** The CRM screens' types, read from the generated schema (never written by hand). */
type Schemas = components["schemas"];

export type MeRooftop = Schemas["MeRooftop"];
export type MyDay = Schemas["MyDay"];
export type MyDayLead = Schemas["MyDayLead"];
export type MyDayReply = Schemas["MyDayReply"];
export type LeadListItem = Schemas["LeadListItem"];
export type LeadDetail = Schemas["LeadDetail"];
export type Customer360 = Schemas["Customer360"];
export type CustomerListItem = Schemas["CustomerListItem"];
export type PagedCustomers = Schemas["PagedResultOfCustomerListItem"];
export type CustomerCreateRequest = Schemas["CustomerCreateCustomerRequest"];
export type CustomerEmailView = Schemas["CustomerEmailView"];
export type CustomerPhoneView = Schemas["CustomerPhoneView"];
export type CustomerConsentView = Schemas["CustomerConsentView"];
export type CustomerLeadView = Schemas["CustomerLeadView"];
export type CustomerOpportunityView = Schemas["CustomerOpportunityView"];
export type CustomerVehicleView = Schemas["CustomerVehicleView"];
export type CustomerDealView = Schemas["CustomerDealView"];
export type CustomerRepairOrderView = Schemas["CustomerRepairOrderView"];
export type TimelineItem = Schemas["TimelineItem"];
export type TaskItem = Schemas["TaskItem"];
export type AppointmentItem = Schemas["AppointmentItem"];
export type AssignablePerson = Schemas["AssignablePerson"];
export type LeadSourceOption = Schemas["LeadSourceOption"];
export type SendingTemplate = Schemas["SendingTemplate"];
export type OpportunityDetail = Schemas["OpportunityDetail"];
export type UpQueueEntry = Schemas["UpQueueEntry"];
export type BoardVisit = Schemas["BoardVisit"];
export type OpenVisits = Schemas["OpenVisits"];
export type StartVisitRequest = Schemas["ShowroomStartVisitRequest"];
export type StartVisitResponse = Schemas["ShowroomStartVisitResponse"];
export type HandOverRequest = Schemas["ShowroomHandOverRequest"];
export type CrmDashboard = Schemas["CrmDashboard"];

/** The 200 answer of a GET path, for the pages that read lists. */
export type GetAnswer<Path extends keyof paths> = paths[Path] extends { get: { responses: { 200: { content: { "application/json": infer T } } } } }
  ? T
  : never;
