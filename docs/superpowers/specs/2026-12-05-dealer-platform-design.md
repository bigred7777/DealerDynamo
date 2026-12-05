# Dealer Platform: Design

*Multi-tenant CRM + Dealer Websites + DMS for automotive dealerships, modeled after DealerSocket*
*Date: 2026-12-05 · Status: draft for approval*

---

## 1. Intent

Build a SaaS platform sold to automotive dealerships and dealer groups that covers the three systems a dealership runs on, in the spirit of DealerSocket's suite:

1. **CRM**: capture every lead (website, third-party sites, phone, walk-in), work it through to a sold vehicle, and keep the customer coming back for service and their next car.
2. **Dealer Websites**: branded, inventory-driven sites per rooftop that turn shoppers into CRM leads.
3. **DMS (Dealer Management System)**: the operational and financial back office: vehicle inventory and costing, deal structuring and F&I, service repair orders, parts, and double-entry accounting.

The three products share one data foundation (customers, vehicles, deals), so a lead from the website becomes a CRM opportunity, becomes a desked deal, becomes a sold unit with its accounting postings, and the customer then shows up in the service lane, without re-keying anything.

**Delivery style (decided by the user):** a "big bang" write of the whole platform, starting with the complete database model.

## 2. Goals, non-goals, anti-goals

### Goals
- One multi-tenant platform serving many dealer groups, each with one or more rooftops (stores).
- A complete database model for all three products, designed up front so later work never forces a re-model.
- Hard tenant isolation that a dealer's IT/compliance reviewer would accept.
- Accounting integrity: every financial event (vehicle sale, RO close, parts sale, vehicle purchase) posts balanced journal entries atomically with the business change.
- Dealer websites fast enough for SEO and good on mobile, with leads reaching the CRM within seconds.
- Roles and workflows that match how a dealership actually operates (sales floor, BDC, desk, F&I, service drive, parts counter, office).

### Non-goals (v1)
- Native mobile apps (staff UI is responsive web).
- Building our own credit bureau, lender-portal or OEM connections; v1 defines integration points (adapters + events) and stubs them.
- Payroll/HR, full fixed-asset accounting, consolidated multi-company financial statements beyond group-level reporting.
- Digital retailing / online checkout end-to-end (payment calculator and "start your deal" lead form only).
- Recreating DealerSocket's UI pixel for pixel. We model its *capabilities and workflows*, not its branding.

### Anti-goals (a failure even if it "works")
- Any path where one tenant can read or write another tenant's data.
- Unbalanced or editable-after-posting accounting entries.
- Leads silently lost (a website form that returns success but never reaches the CRM).
- Customer PII (SSN, DOB, driver's license, credit applications) stored unencrypted or visible to roles that don't need it.

## 3. Constraints

- **Stack (user decided):** ASP.NET Core, SQL Server, RabbitMQ, Redis.
- **Regulatory context (US dealerships):** FTC Safeguards Rule (GLBA): encryption of customer financial data, access controls, audit logging; FCRA/Red Flags for credit pulls; OFAC checks on buyers; TCPA consent for calls/texts; CAN-SPAM for email; state-specific deal paperwork and taxes. The data model must carry consent, audit and encryption from day one.
- **Lead format:** the industry standard for vehicle leads is **ADF/XML** (Auto-lead Data Format), usually delivered by email or HTTP POST. Intake must accept it.
- **Inventory syndication:** dealers push inventory to third-party marketplaces (Cars.com, AutoTrader, CarGurus, Facebook) via feeds; the model must support outbound feeds.

## 4. Approaches considered

| | Approach | Trade-offs | Outcome |
|---|---|---|---|
| **A** | **One database, shared tables with `TenantId` on every tenant-owned row, isolation enforced by database Row-Level Security; one modular codebase** | Atomic transactions across CRM → deal → inventory → GL; one migration for all tenants; easy group reporting. Isolation depends on RLS being correct everywhere (mitigated by automated tests); noisy-neighbor risk at scale (mitigated by partitioning/sharding later). | **Chosen** |
| B | One database, a schema per tenant | Strongest logical separation, easy per-tenant export. Migrations run N times; group-wide reporting crosses schemas; degrades past a few hundred rooftops. | Rejected |
| C | Separate services and databases per product (CRM / Web / DMS) | Independent scaling and deployment. Selling a car spans all three → distributed transactions and sync from day one; heavy ops burden before the first customer. | Rejected |

The user picked approach A and chose SQL Server, RabbitMQ and Redis, then confirmed ASP.NET Core.

## 5. Architecture

### 5.1 Stack
| Concern | Choice | Decided by |
|---|---|---|
| Backend | ASP.NET Core on **.NET 10 (LTS)** | User (ASP.NET Core); .NET 10 LTS is my call |
| Database | **SQL Server** (2022+ / Azure SQL compatible) | User |
| Messaging | **RabbitMQ** | User |
| Cache / ephemeral state | **Redis** | User |
| ORM | EF Core (with raw SQL for RLS setup, reporting views, ledger posting procs where useful) | My call |
| Staff UI | React + TypeScript SPA | My call |
| Dealer websites | Server-rendered ASP.NET Core (Razor), Redis-cached | My call |
| Packaging | Containers; cloud-neutral (Azure / AWS / on-prem) | My call |

### 5.2 Shape: modular monolith + workers

```
                    ┌──────────────────────────────────────────────┐
  Staff (React) ──▶ │  Platform API (ASP.NET Core)                 │
                    │  modules: Platform · CRM · Inventory · Sales │
                    │  · F&I · Service · Parts · Accounting · Web  │
                    └──────────┬───────────────────────┬───────────┘
                               │ SQL (RLS via          │ outbox rows
                               │ SESSION_CONTEXT)      ▼
  Shoppers ──▶ Website Host ──▶│               Outbox Relay ──▶ RabbitMQ
   (Razor, Redis cache)        ▼                                  │
                         SQL Server ◀──── Workers (consumers) ◀───┘
  Lead providers ──▶ Lead Intake API / ADF email ──▶ RabbitMQ
```

- **Platform API**: one deployable; each module owns its schema and exposes services. Modules may read other modules' tables only through defined query services, never by writing to them directly.
- **Website Host**: separate deployable, read-mostly, serves all tenant sites by hostname; posts leads to the intake endpoint.
- **Workers**: separate deployable(s) consuming RabbitMQ: lead processing, notifications (email/SMS), feed syndication, website cache invalidation, scheduled jobs (follow-up task generation, service reminders), integration adapters.
- **Outbox Relay**: polls `platform.OutboxMessage` and publishes to RabbitMQ; marks messages dispatched.

### 5.3 Tenancy model

```
Tenant (the customer account / dealer group)
 └─ Rooftop (a physical store / franchise point; has its own DMS company, GL, inventory)
      └─ Department (New Sales, Used Sales, F&I, Service, Parts, Body Shop, Office)
User ─ belongs to a Tenant; granted Roles scoped to one or more Rooftops
```

- Every tenant-owned table has `TenantId UNIQUEIDENTIFIER NOT NULL`. Rooftop-owned tables also have `RooftopId`.
- **Customers are tenant-wide** (shared across the group's rooftops) so a customer who buys at store A and services at store B is one record. **Inventory, deals, ROs, GL are rooftop-scoped.**
- A single SQL Server database serves many tenants. The design keeps `TenantId` as the leading column of clustered keys and indexes so tenants can later be moved to separate databases (sharding by tenant) without a model change.

### 5.4 Isolation and security

- **Row-Level Security**: a schema-bound predicate function `security.fn_TenantPredicate(@TenantId)` compares against `SESSION_CONTEXT(N'TenantId')`. One `SECURITY POLICY` per schema adds a **FILTER** predicate (reads) and **BLOCK** predicates (AFTER INSERT / AFTER UPDATE) on every tenant-owned table.
- **Setting context**: on every connection open, a DbConnection interceptor runs `sp_set_session_context @key=N'TenantId', @value=..., @read_only=1` (plus `UserId`, `RooftopIds` for auditing). Read-only prevents the app from changing tenant mid-connection; pooled connections are reset per request.
- **Rooftop scoping** is enforced in the application layer (authorization policies + query filters) rather than RLS, because a user's set of permitted rooftops varies by role; RLS is the tenant wall, app policy is the rooftop wall.
- **Platform operators** (our support staff) use a separate role and connection path with explicit, audited tenant impersonation; no "bypass RLS" in normal app code.
- **Sensitive PII** (SSN, DOB, driver's license number, credit app income fields, bank info) stored in a separate `crm.CustomerSensitive` / `fi.CreditApplication` table, encrypted at the column level with **Always Encrypted** (or app-level envelope encryption with per-tenant keys). Only F&I and authorized roles can read; every read is audited.
- **Audit**: `platform.AuditLog` (who, what entity, before/after JSON, when, IP) written for all changes to deals, accounting, permissions and sensitive reads. SQL Server temporal tables on key financial tables (`sales.Deal`, `accounting.JournalEntry` headers) for point-in-time history.
- **Auth**: OpenID Connect / OAuth 2.0 (ASP.NET Core Identity or an external IdP such as Entra ID / Auth0; builder's call), MFA required for staff (Safeguards Rule), optional SSO per tenant.

### 5.5 Messaging (RabbitMQ)

- **Transactional outbox**: business change + `platform.OutboxMessage` row in one SQL transaction; relay publishes. Consumers are **idempotent** via `platform.InboxMessage` (message id dedupe).
- **Exchanges**: one topic exchange per domain (`crm`, `inventory`, `sales`, `service`, `parts`, `accounting`, `web`, `integration`); routing key `{domain}.{event}`; every message carries `TenantId`, `RooftopId`, `CorrelationId`.
- **Key events**: `crm.lead.received`, `crm.lead.assigned`, `crm.opportunity.status_changed`, `inventory.vehicle.created|updated|priced|sold`, `sales.deal.desked|contracted|funded|unwound`, `service.ro.opened|closed`, `parts.ticket.closed`, `accounting.period.closed`, `web.site.published`.
- **Retry**: per-queue retry with delayed requeue (TTL + dead-letter exchange), then a parking queue with alerting. No message is dropped silently.
- Client library: `RabbitMQ.Client` directly with a thin internal abstraction (my call; avoids taking on a commercial-licensed bus framework).

### 5.6 Caching and ephemeral state (Redis)

- Website: rendered fragments and inventory search results keyed `t:{tenant}:r:{rooftop}:...`; invalidated by `inventory.*` and `web.site.published` events.
- Tenant settings / branding / feature flags (read-through, evicted on change).
- Sessions for website shoppers (saved vehicles, payment calculator state).
- Rate limiting on public lead forms and intake API.
- Distributed locks: deal editing (one desk manager at a time), RO line editing, stock-number generation.
- Real-time: SignalR backplane for live showroom board, lead alerts, deal-status updates.

## 6. Database model

Conventions for every table unless noted:
- `Id UNIQUEIDENTIFIER` (sequential GUID generated in app) primary key; clustered index on `(TenantId, Id)` or on a natural tenant-leading key.
- `TenantId` on all tenant-owned tables; `RooftopId` where rooftop-scoped.
- `CreatedAt`, `CreatedBy`, `UpdatedAt`, `UpdatedBy` (UTC `DATETIME2`), `RowVersion ROWVERSION` for optimistic concurrency.
- Soft delete (`IsDeleted`) on CRM and web entities; **no deletes** on financial records (reversals only).
- Money as `DECIMAL(19,4)`; quantities `DECIMAL(18,4)`.
- Lookup values that tenants customize (lead sources, deal types, op codes, pay types) live in tenant tables, not enums.

### 6.1 `platform`: tenancy, identity, cross-cutting

| Table | Purpose / key columns |
|---|---|
| `Tenant` | Name, Status (Trial/Active/Suspended), PlanId, BillingAccountRef, DefaultTimeZone |
| `Rooftop` | TenantId, Name, DealerCode, OEM franchises, Address, TimeZone, TaxJurisdictionId, Phone, Website host |
| `Franchise` | RooftopId, Make (e.g. Toyota), OEM dealer number |
| `Department` | RooftopId, Type (NewSales, UsedSales, FI, Service, Parts, Body, Office) |
| `User` | TenantId, IdentityProviderSubject, Name, Email, Phone, Status, EmployeeNumber |
| `Role` | TenantId (null = system role), Name |
| `Permission` / `RolePermission` | Fine-grained permissions (e.g. `deal.desk`, `customer.sensitive.read`, `gl.post`) |
| `UserRooftopRole` | UserId, RooftopId, RoleId |
| `Team` / `TeamMember` | Sales teams, BDC teams |
| `TenantSetting` | Key/value JSON settings per tenant/rooftop |
| `FeatureFlag` | Per-tenant module enablement (CRM / Web / DMS can be sold separately) |
| `Plan`, `Subscription` | SaaS plan, modules, rooftop count, billing status |
| `AuditLog` | EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, Ip, At |
| `OutboxMessage` | Type, RoutingKey, PayloadJson, OccurredAt, DispatchedAt, Attempts |
| `InboxMessage` | MessageId, Consumer, ProcessedAt (idempotency) |
| `Attachment` | Polymorphic file metadata (blob URI, content type, owner entity) |
| `NumberSequence` | Per rooftop sequences: stock #, deal #, RO #, invoice #, check # |

### 6.2 `crm`: customers, leads, sales process, marketing

| Table | Purpose / key columns |
|---|---|
| `Customer` | TenantId, Type (Individual/Business), FirstName, LastName, CompanyName, PreferredContactMethod, PreferredLanguage, PrimaryRooftopId, OwnerUserId, LifecycleStage (Prospect/Customer/Lost), Source |
| `CustomerSensitive` | CustomerId, SSN (encrypted), DOB (encrypted), DriverLicense# / State / Expiry (encrypted) |
| `CustomerAddress` / `CustomerPhone` / `CustomerEmail` | Multiple per customer, with Type and IsPrimary |
| `CustomerRelationship` | Co-buyer, spouse, business contact links |
| `ContactConsent` | CustomerId, Channel (Call/SMS/Email), Status (OptIn/OptOut), Source, CapturedAt, EvidenceRef (TCPA/CAN-SPAM) |
| `Household` | Groups customers at one address for marketing and ownership |
| `CustomerVehicle` | CustomerId, VehicleId, Relationship (Owner/Driver/Previous), From/To dates; the "garage" |
| `LeadSource` | TenantId, Name, Category (Internet/Phone/WalkIn/Referral/Event/Service/Marketing), Provider, Cost per lead |
| `Lead` | RooftopId, CustomerId, LeadSourceId, Type (Sales/Service/Parts/Finance), Status, ReceivedAt, RawPayloadId, VehicleOfInterestId / desired make/model/year text, TradeInDescription, AssignedUserId, BdcUserId, FirstResponseAt, DuplicateOfLeadId |
| `LeadRawPayload` | Original ADF/XML or JSON as received (for disputes and reprocessing) |
| `Opportunity` | RooftopId, CustomerId, LeadId, Stage (New → Contacted → Appointment Set → Showed → Demo → Write-up → Sold / Lost), SalespersonId, ManagerId, ExpectedCloseDate, LostReason, DealId (once desked) |
| `OpportunityVehicle` | Vehicles of interest (stock vehicles or desired specs) |
| `ShowroomVisit` | RooftopId, CustomerId, OpportunityId, Arrived/Departed, SalespersonId, UpType (Fresh/Be-back/Appointment), Outcome; the showroom log / "up" board |
| `UpQueue` | Salesperson rotation for walk-ins (rooftop, order, status) |
| `Appointment` | RooftopId, CustomerId, Type (Sales/Service/Delivery), ScheduledStart/End, UserId, Status (Scheduled/Confirmed/Showed/NoShow) |
| `Activity` | Polymorphic timeline: Call, Email, SMS, Note, Visit, Task completion; Direction, Outcome, Duration, RecordingRef, linked Customer/Opportunity/Lead |
| `Task` | AssignedUserId, Due, Type, Priority, Status, linked entity, generated-by ProcessStepId |
| `SalesProcess` / `SalesProcessStep` | Tenant-configured follow-up cadences ("Internet lead: call within 5 min, email day 1, text day 2…"); step type, offset, template |
| `ProcessEnrollment` | Lead/Opportunity enrolled in a process, current step, paused/stopped reason |
| `MessageTemplate` | Email/SMS templates with merge fields, per tenant/rooftop |
| `Conversation` / `Message` | Two-way SMS and email threads; provider message ids; delivery status |
| `Campaign` / `CampaignAudience` / `CampaignSend` | Marketing campaigns (equity mining, lease-end, service-to-sales, birthday), segment definition JSON, send results |
| `Segment` | Saved customer filters |
| `Referral` | Referring customer → new lead |
| `Survey` / `SurveyResponse` | CSI / post-sale and post-service surveys |

### 6.3 `inventory`: vehicles (shared by CRM, Web, DMS)

| Table | Purpose / key columns |
|---|---|
| `Vehicle` | TenantId, VIN (unique per tenant), Year, Make, Model, Trim, BodyStyle, Engine, Transmission, Drivetrain, FuelType, ExteriorColor, InteriorColor, Doors, MSRP (original), DecodedJson. *One row per physical vehicle ever known: stock units, trade-ins, customer-owned service vehicles.* |
| `VehicleOption` | Factory options/packages from VIN decode or manual entry |
| `StockUnit` | RooftopId, VehicleId, StockNumber, Condition (New/Used/CPO/Demo/Loaner), Status (InTransit/InStock/Recon/Available/OnHold/Sold/Delivered/Wholesaled), AcquiredAt, AcquisitionType (Factory/Trade/Auction/Purchase/Lease return), Odometer, Lot location, KeyTag, DaysInStock (computed) |
| `StockUnitCost` | StockUnitId, CostType (Invoice/Holdback/Freight/Recon/Pack/Advertising), Amount, GL linkage; the vehicle's cost basis |
| `StockUnitPrice` | StockUnitId, PriceType (Internet/Retail/Wholesale/MSRP/Floor), Amount, EffectiveFrom; price history |
| `ReconOrder` | StockUnitId → service RO for reconditioning; status tracking |
| `VehiclePhoto` / `VehicleMedia` | Ordered photos, video, 360 spin URIs |
| `VehicleDescription` | Marketing comments, highlighted features |
| `Appraisal` | Trade/acquisition appraisal: VehicleId, AppraiserUserId, Condition report JSON, ACV, Recon estimate, Market data refs, Offer, ExpiresAt |
| `FloorPlanLine` / `FloorPlanUnit` | Floor plan lender, unit financed, curtailment schedule, payoff |
| `InventoryFeed` / `InventoryFeedRun` | Outbound syndication destinations (Cars.com, AutoTrader, CarGurus, Facebook, OEM), mapping config, last run result |
| `IncentiveProgram` | OEM rebates/incentives by make/model/region/date (for desking and websites) |

### 6.4 `sales`: desking and deals (DMS core)

| Table | Purpose / key columns |
|---|---|
| `Deal` | RooftopId, DealNumber, OpportunityId, Type (Retail/Lease/Cash/Wholesale/Fleet), Status (Quote → Pending → Contracted → Booked → Funded → Delivered; Unwound), SaleDate, DeliveryDate, SalespersonIds (split), SalesManagerId, FIManagerId, LockedAt (temporal) |
| `DealBuyer` | DealId, CustomerId, Role (Buyer/CoBuyer/Guarantor) |
| `DealVehicle` | DealId, StockUnitId, SellingPrice, Discount, Rebates applied |
| `DealTrade` | DealId, VehicleId, AppraisalId, Allowance, ACV, Payoff, PayoffLender, LienHolder → becomes a new StockUnit on booking |
| `DealProposal` | Desking worksheet versions: price, down payment, term, rate, money factor, residual, payment; multiple "pencils" shown to customer |
| `DealFee` | Doc fee, title, registration, dealer-installed accessories |
| `DealTax` | Tax lines by jurisdiction, rate, taxable base |
| `DealFinancing` | LenderId, Term, APR / BuyRate / SellRate (reserve), Amount financed, Payment, FirstPaymentDate, Lease residual, money factor, miles/year |
| `DealProduct` | F&I products sold (VSC, GAP, maintenance, tire & wheel): ProductId, Price, Cost, Term, Provider contract # |
| `DealCommission` | Per salesperson / F&I manager commission calc and splits |
| `DealGross` | Computed front gross, back gross, total gross (materialized for reporting) |
| `DealDocument` | Generated forms (buyer's order, RISC, odometer statement, privacy notice), e-sign status |
| `DealChecklist` | Delivery/funding checklist items (stips received, title, insurance proof) |
| `TaxJurisdiction` / `TaxRule` | State/county/city tax rates and rules for vehicle sales |
| `FeeSchedule` | Tenant/rooftop default fees by state and deal type |

### 6.5 `fi`: finance and insurance

| Table | Purpose / key columns |
|---|---|
| `Lender` | Name, Type (Bank/Captive/CreditUnion/BHPH), Contact, Funding address, Reserve caps |
| `LenderProgram` | Rates/terms/advance limits by credit tier, residuals for leases |
| `CreditApplication` | DealId/CustomerId, encrypted income, employment, residence, consent timestamp |
| `CreditReport` | Bureau, score, pulled at, permissible purpose, reference to stored report (encrypted), Red Flags result |
| `ComplianceCheck` | OFAC result, Red Flags, identity verification, adverse action notices |
| `LenderSubmission` | Application sent to lender (via RouteOne/Dealertrack adapter later), decision, stipulations, contract-in-transit status |
| `Product` / `ProductRate` | F&I product catalog with cost and suggested retail by term/mileage |
| `Menu` / `MenuPresentation` | F&I menu presented to customer, selections, declinations (compliance record) |

### 6.6 `service`: service drive, repair orders, scheduling

| Table | Purpose / key columns |
|---|---|
| `ServiceAppointment` | RooftopId, CustomerId, VehicleId, AdvisorId, Scheduled, Concerns, Transport (Waiter/DropOff/Loaner/Shuttle), Status |
| `RepairOrder` | RooftopId, RONumber, CustomerId, VehicleId, AdvisorId, OpenedAt, PromisedAt, ClosedAt, OdometerIn/Out, Status (Open/WorkInProgress/WaitingParts/Ready/Closed/Void), Tag # |
| `ROLine` | ROId, LineNumber, Complaint/Cause/Correction (3 Cs), OpCodeId, PayType (Customer/Warranty/Internal/Service contract), TechnicianId, Status |
| `ROLabor` | ROLineId, TechnicianId, ActualHours, FlagHours (sold), LaborRate, Amount |
| `ROPart` | ROLineId, PartId, Qty, Cost, Sale, from Parts module |
| `ROSublet` | Outside work, vendor, cost, sale |
| `ROFee` | Shop supplies, hazmat, disposal |
| `MultiPointInspection` / `InspectionItem` | MPI results (green/yellow/red), photos/video, recommended work → declined services feed CRM |
| `DeclinedService` | Recommended but declined work, for follow-up marketing |
| `OpCode` | Tenant/rooftop operation codes, description, default hours, pay type |
| `LaborRate` | By pay type, department, effective date |
| `Technician` | UserId, skill level, pay plan (flat-rate/hourly), team |
| `TechTimePunch` | Clock on/off ROs (efficiency/productivity reporting) |
| `WarrantyClaim` | ROLine → OEM claim submission, status, paid amount |
| `ServiceContractClaim` | Claim against third-party VSC |
| `LoanerAgreement` / `LoanerVehicle` | Loaner fleet tracking |
| `ServiceReminder` | Due-based reminders (mileage/time) → Campaigns |
| `Recall` / `VehicleRecall` | Open recalls by VIN |

### 6.7 `parts`: parts inventory and counter

| Table | Purpose / key columns |
|---|---|
| `Manufacturer` / `PartCatalog` | OEM price files: part number, description, list, cost, supersessions |
| `Part` | RooftopId, PartNumber, ManufacturerId, Description, Bin location, Source/Class, Cost, List, StockingStatus |
| `PartStock` | PartId, OnHand, OnOrder, Reserved, Min/Max, last sale date (per rooftop) |
| `PartTransaction` | Every quantity change: Receive, Sale, RO issue, Return, Adjustment, Transfer; qty, unit cost (perpetual inventory ledger) |
| `PartsTicket` / `PartsTicketLine` | Counter and wholesale sales: customer, lines, tax, totals |
| `PurchaseOrder` / `PurchaseOrderLine` | Stock and special orders to OEM or vendors |
| `Receiving` / `ReceivingLine` | Packing slip receipt against POs |
| `SpecialOrder` | Customer special-order parts tied to RO/customer, deposit, notification |
| `PhysicalInventory` / `PhysicalCount` | Cycle counts and annual counts with variance |
| `Vendor` | Shared with accounting AP |

### 6.8 `accounting`: double-entry general ledger

| Table | Purpose / key columns |
|---|---|
| `AccountingCompany` | One per rooftop (legal entity / dealer number); fiscal year, base currency |
| `Account` | Chart of accounts: Number, Name, Type (Asset/Liability/Equity/Income/COGS/Expense), Department, OEM statement line mapping, IsControlAccount, ControlType (Customer/Vendor/StockUnit/Employee) |
| `FiscalPeriod` | Year, Period, Start, End, Status (Open/Closed/Locked) |
| `JournalSource` | Source codes (Vehicle Sale, RO, Parts, Cash Receipt, AP, Payroll import, Adjusting) |
| `JournalEntry` | CompanyId, Number, SourceId, SourceDocumentType/Id (Deal, RO, PartsTicket…), PostingDate, PeriodId, Description, Status (Posted; never edited), ReversesEntryId |
| `JournalLine` | EntryId, AccountId, Debit, Credit, ControlNumber (stock #, customer #, vendor #), Department, Memo. **CHECK + posting proc guarantee Σdebit = Σcredit per entry.** |
| `AccountBalance` | Period balances per account/department (maintained on post for fast statements) |
| `PostingRule` | Tenant-configurable mapping of business events → accounts (e.g. new-vehicle sale → sales account by model line, COGS, inventory relief, F&I income, receivable from lender) |
| `CustomerReceivable` / `Receipt` / `ReceiptApplication` | A/R: contracts-in-transit, customer balances, cashiering |
| `Vendor` / `VendorInvoice` / `VendorInvoiceLine` / `Payment` | A/P and check runs |
| `BankAccount` / `BankTransaction` / `BankReconciliation` | Cash and reconciliation |
| `Schedule` | Control-account schedules (contracts in transit, used inventory, floor plan) |
| `FinancialStatement` / `StatementLine` | OEM-format monthly financial statement mapping and outputs |

Posting principle: business modules never write `JournalLine` directly. They raise a domain command (e.g. `PostDeal(dealId)`) handled by the accounting module **inside the same SQL transaction**, which resolves `PostingRule`s and writes a balanced entry or fails the whole transaction.

### 6.9 `web`: dealer websites

| Table | Purpose / key columns |
|---|---|
| `Site` | TenantId, RooftopId (or group site with multiple rooftops), Name, Status (Draft/Published), ThemeId, DefaultLocale |
| `SiteDomain` | Hostname, IsPrimary, TLS status, redirect rules |
| `Theme` | Platform-provided templates (layout, components); tenants pick and brand |
| `SiteBranding` | Logo, colors, fonts, OEM brand compliance settings |
| `Page` / `PageVersion` | CMS pages (home, about, specials, service, finance), structured blocks JSON, SEO meta, published version |
| `NavigationMenu` / `MenuItem` | Header/footer navigation |
| `Special` | Vehicle and service specials with start/end dates, disclaimers |
| `Banner` / `Promotion` | Homepage slides, OEM incentives display |
| `Form` / `FormField` | Lead forms (contact, test drive, trade-in value, credit app, service appointment); each maps to a Lead type and LeadSource |
| `FormSubmission` | Raw submission, IP, consent text shown, resulting LeadId |
| `Redirect` | 301 rules (SEO migration from previous provider) |
| `SeoSetting` | Per page/type title templates, schema.org options, sitemap config |
| `ShopperSession` / `SavedVehicle` | Anonymous visitor tracking, favorites, linked to Customer once identified |
| `PaymentCalculatorConfig` | Default rates/terms/disclaimers shown on VDPs |

Inventory pages (search results / vehicle detail) are rendered from `inventory` tables directly; no copy of inventory lives in `web`.

### 6.10 `integration`: outside systems

| Table | Purpose |
|---|---|
| `IntegrationConnection` | Per-tenant connection to an external system (lead provider, OEM, credit bureau, lender network, telephony, SMS, email, VIN decoder, market pricing), credentials ref (in a secret store, not the DB), status |
| `IntegrationRun` / `IntegrationLog` | Sync history, errors, payload refs |
| `ExternalReference` | Maps our entity ids ↔ external ids (e.g. OEM dealer ids, lender app ids) |
| `InboundEmailAddress` | Per-rooftop lead-intake email addresses for ADF/XML |

### 6.11 Key cross-module flows

1. **Website lead → CRM**: form submit → Website Host validates/rate-limits (Redis) → writes `web.FormSubmission` + outbox `crm.lead.received` → worker matches/dedupes customer, creates `Lead`, routes by rules (round-robin / BDC), enrolls in `SalesProcess`, pushes real-time alert (SignalR). Third-party ADF/XML arrives via email or HTTP and joins the same queue.
2. **Sale**: Opportunity → `Deal` desked with proposals → F&I (credit app, menu, products) → Contracted → **Book**: one transaction marks `StockUnit` Sold, creates trade-in `StockUnit`, posts GL entry, updates `Opportunity` to Sold, writes outbox `sales.deal.booked` → workers update website cache, syndication feeds, CSI survey schedule, service reminders.
3. **Service**: appointment → RO opened → MPI → declined services → RO closed → GL posted, parts relieved → outbox `service.ro.closed` → CRM activity, CSI survey, service-to-sales equity alert if customer is in a good trade position.
4. **Acquisition**: trade/auction/purchase → `Appraisal` → `StockUnit` + cost → recon RO → Available → syndicated and live on website.

## 7. What v1 of each product includes

**CRM**: lead intake (web forms, ADF/XML email + HTTP, manual entry, phone log), dedupe and routing, opportunities and pipeline, showroom log and up queue, tasks and follow-up processes, two-way email/SMS with consent enforcement, appointments, activity timeline, customer 360 (vehicles owned, deals, ROs), basic campaigns (equity, service reminders), manager dashboards (lead response time, appointment/show/close rates, salesperson activity).

**Websites**: theme-based sites per rooftop/group, custom domains, home + inventory search (SRP) + vehicle detail (VDP) + specials + service scheduling + finance application + contact pages, payment calculator, lead forms wired to CRM, SEO basics (sitemaps, schema.org Vehicle markup, redirects), CMS for pages and specials, Redis-cached rendering.

**DMS**: vehicle inventory with costing and pricing, appraisals, desking with multiple proposals, taxes/fees, F&I menu and products, deal booking with GL posting, service appointments and ROs with MPI, technician time, parts inventory/counter/POs with perpetual inventory, general ledger, A/R (contracts in transit, receipts), A/P (vendor invoices, checks), period close, standard reports (sales journal, gross by deal, service/parts sales, trial balance, schedules).

**Platform**: tenant/rooftop onboarding, users/roles/permissions, module enablement per subscription, audit log, platform-operator console.

## 8. Left to the builder

- Exact project/solution layout, module boundaries in code, naming conventions.
- Choice of identity provider (ASP.NET Core Identity vs. external IdP), as long as OIDC + MFA.
- Always Encrypted vs. app-level envelope encryption for sensitive columns.
- UI component library, design system, exact screens.
- Whether reporting uses SQL views, a read replica, or a separate reporting store, as long as reports don't load the OLTP primary heavily.
- Specific third-party providers (SMS, email, VIN decode, telephony); define adapters behind interfaces and stub them.
- Test strategy details, with one mandatory piece: an automated **tenant-isolation test suite** that, for every tenant-owned table, verifies tenant A cannot read/insert/update tenant B rows through RLS.

## 9. Scale targets (confirmed by user)

- **~500 rooftops in year one, ~2,000 by year two**, on a single SQL Server database (scaled up, with read replicas for reporting) with tenant-leading keys so the largest tenants can be moved to their own database later without a model change.
- Load testing is part of v1: RLS predicates on heavy reporting queries, website pages under Redis cache, lead-intake throughput, and outbox relay lag.

## 10. Scope calls for open questions (my calls; user may override)

The builder review raised five questions the user has not yet answered. Until they do, these are the working decisions:

1. **Production-grade, live-store intent.** OFAC, Red Flags and credit-bureau pulls are built behind adapters with **one real provider each** in v1, since they're legally required on financed deals. Lender e-contracting (RouteOne/Dealertrack) and OEM warranty submission are defined as adapters with first implementations in the next phase; until then the deal records lender decisions entered manually and warranty claims are tracked, not transmitted.
2. **Launch footprint.** Tax, fee and form rules are data-driven so any state can be added as configuration; v1 ships with rules and forms for **one launch state** (to be named) and a franchise-neutral chart of accounts. OEM financial-statement formats are added per OEM as mapping data (`accounting.StatementLine`), starting with one OEM.
3. **Data conversion is in scope as a toolkit**, not per-vendor extractors: a `conversion` staging schema plus validated importers (CSV/Excel) for opening GL balances, open A/R and A/P, inventory with cost basis, parts on hand, customers, vehicles and service history. Imported history keeps legacy numbers in `ExternalReference`. Vendor-specific extract tools (CDK, Reynolds) come later.
4. **Standalone CRM / Websites** get a generic inbound sync in v1 (scheduled inventory file feed and an import API for deals/ROs), which covers the common "DMS exports a nightly file" setup. Direct CDK/Reynolds API connectors come later.
5. **"Big bang" means build order**: the full database model first, then all three products built against it. Go-live is recommended with a **pilot rooftop** before general availability. Team size and deadline are not set and don't change the design.

## 11. Assumptions I made (for the user to check)

- **First target market is US dealerships** (US taxes, regulations, ADF/XML). International would change taxes, accounting and compliance.
- **The first release is meant to run real dealerships**, not just demo, which is why accounting integrity, encryption and audit are in the base model. (The user asked for a "big bang" build and has not said "demo only".)
- **Each rooftop is its own accounting company**; dealer groups get group-level reporting, not consolidated financial statements, in v1.
- **CRM, Websites and DMS can be sold separately** (feature flags per tenant), as DealerSocket does, so the CRM must also work for a dealer whose DMS is someone else's (integration points defined, not built).

## 12. Revisions after independent review (2026-12-05)

The live design doc (Claude Doc "Dealer Platform Design") is the source of truth; these changes were applied there and in Plan 1:

- Rooftops map many-to-one to an accounting company; the GL, periods and journal numbers are per accounting company, not per rooftop.
- Roles are always tenant-owned, copied from global role templates at onboarding (no shared system-role rows).
- Pre-tenant lookups (hostname, login identity, inbound email/SMS/webhooks) use routing tables reached only through resolve procedures; domains route only after verification.
- The outbox and inbox stay under RLS; only the relay role reads across tenants. Operators list tenants via a platform role and act in a tenant only through audited impersonation.
- Database grants come from an explicit per-table manifest; the ledger is writable only through the posting procedure.
- VIN is optional (unique per tenant when present); stock statuses add Transferred and Voided.
- Parts on hand may go negative.
- Deal funded/delivered/booked are milestone dates, not a linear status (spot delivery precedes funding).
- Contact consent is recorded per phone number or email address (TCPA).
