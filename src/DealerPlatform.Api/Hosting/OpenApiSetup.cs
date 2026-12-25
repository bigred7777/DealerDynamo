using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Chat;
using DealerPlatform.Api.Endpoints;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Api.Endpoints.Chat;
using DealerPlatform.Api.Endpoints.Crm;
using DealerPlatform.Api.Endpoints.Ops;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Showroom;
using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using CrmAppointmentStatus = DealerPlatform.Data.Crm.AppointmentStatus;
using CrmTaskStatus = DealerPlatform.Data.Crm.TaskStatus;
using CustomerActivityView = DealerPlatform.Api.Endpoints.Crm.CustomerEndpoints.ActivityView;

namespace DealerPlatform.Api.Hosting;

/// <summary>How an endpoint uses <c>If-Match</c> (<see cref="IfMatch"/>), for the OpenAPI document.</summary>
public enum IfMatchUse
{
    /// <summary>Always required: without it the endpoint answers 428.</summary>
    Required,

    /// <summary>
    /// Optional: not needed to create (or for a row that does not exist yet), required once the row exists (428), always checked when sent (412).
    /// </summary>
    Optional,
}

/// <summary>Endpoint metadata read by the OpenAPI document only: the endpoint takes <c>If-Match</c> (see <see cref="IfMatchUse"/>).</summary>
public sealed record IfMatchMetadata(IfMatchUse Use);

/// <summary>Endpoint metadata read by the OpenAPI document only: the responses with these statuses carry an <c>ETag</c> header.</summary>
public sealed record ETagMetadata(IReadOnlyList<int> Statuses);

/// <summary>
/// Endpoint metadata read by the OpenAPI document only (CRM daily work Task 1): this one operation is documented although its route is not under
/// <see cref="OpenApiSetup.DocumentedPrefixes"/>. Set with <see cref="OpenApiSetup.Documented{TBuilder}"/>.
/// </summary>
public sealed record DocumentedOperationMetadata;

/// <summary>
/// Endpoint metadata read by the OpenAPI document only (CRM daily work Task 1): the operation may answer <paramref name="Status"/> as a problem, for the
/// reason <paramref name="Description"/> gives. Set with <see cref="OpenApiSetup.WithProblem{TBuilder}"/>.
/// </summary>
public sealed record ProblemMetadata(int Status, string Description);

/// <summary>
/// Plan 5 Task 12: the OpenAPI document of the console and admin API, <c>GET /openapi/v1.json</c> (Microsoft.AspNetCore.OpenApi), from which the
/// admin console's typed client is generated. Served in Development and Test only (<see cref="IsServed"/>: elsewhere the document service is not
/// even registered and the route does not exist, so it answers 404), anonymously and without tenant resolution, like the health endpoints.
/// <list type="bullet">
/// <item>Exclude by default: only routes under <see cref="DocumentedPrefixes"/> (whole segments), and single operations marked
/// <see cref="Documented{TBuilder}"/> (the CRM operations the dealership screens use), are documented, so a new route elsewhere (public ingress,
/// health, the hub, the rest of the CRM) is never documented by accident.</item>
/// <item>Operation ids are the endpoints' names (<c>WithName</c>, camelCase); a documented endpoint without a name fails the document.</item>
/// <item>Schema ids are the type names; a type nested in an <c>Ops…Endpoints</c> or <c>AdminEndpoints</c> class is prefixed <c>Ops</c> or <c>Admin</c>
/// (the two areas reuse names such as <c>EntitlementView</c>), and one nested in a CRM <c>&lt;Stem&gt;Endpoints</c> class is prefixed <c>&lt;Stem&gt;</c>
/// unless its name already starts with it (the CRM classes reuse <c>StatusRequest</c>, <c>CreatedResponse</c>, ...). Closed generic types are never
/// prefixed (their item type names them). Two types claiming the same id fail the document rather than being renamed silently.</item>
/// <item>Errors: every operation answers <c>application/problem+json</c> with the shared <see cref="ProblemSchemaId"/> schema (RFC 9457 plus the
/// API's extension members), as a <c>default</c> response plus the statuses its conventions imply and those it declares with
/// <see cref="WithProblem{TBuilder}"/>.</item>
/// <item>Conventions: cookie authentication (<see cref="CookieSchemeId"/>), the antiforgery header on unsafe methods, <c>If-Match</c> and
/// <c>ETag</c> where the endpoint declares them (<see cref="WithIfMatch{TBuilder}"/>, <see cref="WithETag{TBuilder}"/>), and the impersonation
/// headers on the tenant routes an operator may impersonate.</item>
/// <item>Credentials (<see cref="ProviderCredentials"/>, passwords, one-time tokens and codes) are write-only, and the document carries no
/// example values at all.</item>
/// </list>
/// Nothing here changes how a request is handled: the metadata it reads (<see cref="IfMatchMetadata"/>, <see cref="ETagMetadata"/>, names, tags,
/// <c>Produces</c>) is ignored at run time.
/// <para>
/// Without a running API or any infrastructure: <c>dotnet msbuild src/DealerPlatform.Api -t:GenerateOpenApiDocument</c> writes the same document
/// to <c>src/DealerPlatform.Api/obj/DealerPlatform.Api.json</c> (or <c>-p:OpenApiDocumentsDirectory=&lt;dir&gt;</c>); see the target in the project
/// file. It is never checked in.
/// </para>
/// </summary>
public static class OpenApiSetup
{
    public const string DocumentName = "v1";

    /// <summary>The document's route (the default pattern of <c>MapOpenApi</c> for <see cref="DocumentName"/>).</summary>
    public const string DocumentPath = "/openapi/v1.json";

    public const string ProblemSchemaId = "Problem";

    public const string CookieSchemeId = "cookie";

    public const string ProblemJson = "application/problem+json";

    /// <summary>The tag of every documented CRM operation.</summary>
    public const string CrmTag = "Crm";

    /// <summary>The allow-list: the route prefixes (whole segments) the document describes. Everything else is excluded.</summary>
    public static readonly IReadOnlyList<string> DocumentedPrefixes = ["/ops", "/api/admin", "/api/settings", "/api/me", "/api/account", "/api/chat"];

    /// <summary>The prefixes on which an operator may send the impersonation headers (the tenant routes; <c>/api/me</c> refuses impersonation).</summary>
    private static readonly string[] ImpersonablePrefixes = ["/api/admin", "/api/settings"];

    /// <summary>Request members that carry a secret: write-only in the document (camelCase JSON names).</summary>
    private static readonly Dictionary<Type, string[]> WriteOnlyMembers = new()
    {
        [typeof(ProviderCredentials)] = ["twilioAuthToken", "twilioApiKeySid", "twilioApiKeySecret", "sendGridApiKey"],
        [typeof(AccountEndpoints.LoginRequest)] = ["password"],
        [typeof(AccountEndpoints.AcceptInviteRequest)] = ["token", "password"],
        [typeof(AccountEndpoints.ResetPasswordRequest)] = ["token", "newPassword"],
        [typeof(AccountEndpoints.TwoFactorRequest)] = ["code"],
        [typeof(AccountEndpoints.CodeRequest)] = ["code"],
    };

    private static readonly string[] TenantStatuses = Enum.GetNames<TenantStatus>();
    private static readonly string[] Channels = Enum.GetNames<ProviderChannel>();
    private static readonly string[] ConnectionProviders = [nameof(ProviderKind.Twilio), nameof(ProviderKind.SendGrid)];
    private static readonly string[] StepStatuses = Enum.GetNames<OnboardingStepStatus>();
    private static readonly string[] ConnectionStatuses = Enum.GetNames<ProviderConnectionStatus>();
    private static readonly string[] Ownerships = Enum.GetNames<ConnectionOwnership>();

    // CRM daily work Task 1. Answers list the whole enumeration; requests list what the handler accepts.
    private static readonly string[] LeadTypes = Enum.GetNames<LeadType>();
    private static readonly string[] LeadStatuses = Enum.GetNames<LeadStatus>();
    private static readonly string[] ContactChannels = Enum.GetNames<ContactChannel>();
    private static readonly string[] MessageChannels = [nameof(ContactChannel.Sms), nameof(ContactChannel.Email)];
    private static readonly string[] ConsentStatuses = Enum.GetNames<ConsentStatus>();
    private static readonly string[] OpportunityStages = Enum.GetNames<OpportunityStage>();
    private static readonly string[] CustomerTypes = Enum.GetNames<CustomerType>();
    private static readonly string[] ContactLabels = Enum.GetNames<ContactLabel>();
    private static readonly string[] ActivityKinds = Enum.GetNames<ActivityKind>();
    private static readonly string[] LoggableActivityKinds = ActivityKinds.Where(k => k != nameof(ActivityKind.TaskCompleted)).ToArray();
    private static readonly string[] Directions = Enum.GetNames<Direction>();
    private static readonly string[] TaskTypes = Enum.GetNames<TaskType>();
    private static readonly string[] TaskPriorities = Enum.GetNames<TaskPriority>();
    private static readonly string[] AppointmentTypes = Enum.GetNames<AppointmentType>();
    private static readonly string[] AppointmentStatuses = Enum.GetNames<CrmAppointmentStatus>();
    private static readonly string[] UpTypes = Enum.GetNames<UpType>();

    /// <summary>
    /// Final review A1: string members that carry one of a fixed set of names (an enum's names, or the admin view's account modes), listed as
    /// the member's <c>enum</c> in the document (camelCase JSON names). The runtime types stay strings; only the document changes.
    /// </summary>
    private static readonly Dictionary<Type, Dictionary<string, string[]>> EnumMembers = new()
    {
        [typeof(AdminEndpoints.OverviewView)] = new() { ["status"] = TenantStatuses },
        [typeof(AdminEndpoints.ChannelView)] = new() { ["channel"] = Channels, ["accountMode"] = [AdminEndpoints.ManagedMode, AdminEndpoints.DealerOwnedMode] },
        [typeof(AdminEndpoints.StepView)] = new() { ["status"] = StepStatuses },
        [typeof(AdminEndpoints.UsageView)] = new() { ["channel"] = Channels },
        // Plan 7 Task 1: the dealer view sends "Managed" for a platform connection (AdminEndpoints.ProjectConnection), not the enum name.
        [typeof(AdminEndpoints.ConnectionView)] = new()
        {
            ["channel"] = Channels, ["provider"] = ConnectionProviders, ["ownership"] = [AdminEndpoints.ManagedOwnership, nameof(ConnectionOwnership.Dealer)],
            ["status"] = ConnectionStatuses,
        },
        [typeof(AdminEndpoints.HistoryView)] = new() { ["what"] = AdminEndpoints.HistoryWhat.All },
        [typeof(AdminEndpoints.PersonView)] = new() { ["state"] = AdminEndpoints.PersonState.All },
        // Chat plan Task 2: a conversation is the support one or a direct one.
        [typeof(ChatEndpoints.ChatThreadView)] = new() { ["kind"] = Enum.GetNames<ChatThreadKind>() },
        // Chat plan Task 3: what colleagues see, and what a heartbeat says.
        [typeof(ChatEndpoints.ChatColleagueView)] = new() { ["status"] = Enum.GetNames<ChatStatus>() },
        [typeof(ChatEndpoints.SetChatPresence)] = new() { ["state"] = ["active", "away"] },
        [typeof(OpsConnectionEndpoints.ConnectionView)] = new()
        {
            ["channel"] = Channels, ["provider"] = ConnectionProviders, ["ownership"] = Ownerships, ["status"] = ConnectionStatuses,
        },
        [typeof(OpsConnectionEndpoints.OpsCreateConnectionRequest)] = new() { ["channel"] = Channels, ["provider"] = ConnectionProviders, ["ownership"] = Ownerships },
        [typeof(OpsConnectionEndpoints.OpsSetConnectionStatusRequest)] = new()
        {
            ["status"] = [nameof(ProviderConnectionStatus.Active), nameof(ProviderConnectionStatus.Disabled)],
        },
        [typeof(OpsOnboardingEndpoints.StepView)] = new() { ["status"] = StepStatuses },
        [typeof(OpsOnboardingEndpoints.StepWriteView)] = new() { ["status"] = StepStatuses },
        [typeof(OpsOnboardingEndpoints.OpsSetStepRequest)] = new() { ["status"] = StepStatuses.Where(n => n != nameof(OnboardingStepStatus.NotStarted)).ToArray() },
        [typeof(OpsEndpoints.TenantSummary)] = new() { ["status"] = TenantStatuses },
        [typeof(OpsLeadSourceEndpoints.LeadSourceView)] = new() { ["category"] = Enum.GetNames<LeadSourceCategory>() },
        [typeof(OpsTenantListEndpoints.TenantDetail)] = new() { ["status"] = TenantStatuses },
        // Chat plan Task 4: the staff inbox shows each dealer's status; a message is a dealership user's or a staff member's.
        [typeof(OpsChatEndpoints.OpsChatInboxRow)] = new() { ["status"] = TenantStatuses },
        [typeof(OpsChatEndpoints.OpsChatMessageView)] = new() { ["senderKind"] = Enum.GetNames<ChatSenderKind>() },
        [typeof(OpsEndpoints.StatusRequest)] = new() { ["status"] = TenantStatuses },
        // CRM daily work Task 1: the CRM operations the screens use.
        [typeof(LeadEndpoints.LeadListItem)] = new() { ["type"] = LeadTypes, ["status"] = LeadStatuses },
        [typeof(LeadEndpoints.LeadDetail)] = new() { ["type"] = LeadTypes, ["status"] = LeadStatuses },
        [typeof(LeadEndpoints.ManualLeadRequest)] = new() { ["category"] = Enum.GetNames<LeadSourceCategory>(), ["type"] = LeadTypes },
        [typeof(LeadEndpoints.ManualLeadResponse)] = new() { ["outcome"] = Enum.GetNames<LeadProcessingOutcome>() },
        [typeof(LeadEndpoints.ConsentRequest)] = new() { ["channel"] = ContactChannels },
        [typeof(LeadEndpoints.StatusRequest)] = new() { ["status"] = LeadStatuses },
        [typeof(OpportunityEndpoints.OpportunityDetail)] = new() { ["stage"] = OpportunityStages },
        [typeof(OpportunityEndpoints.StageRequest)] = new() { ["stage"] = OpportunityStages },
        [typeof(CustomerEndpoints.CustomerListItem)] = new() { ["type"] = CustomerTypes },
        [typeof(CustomerEndpoints.Customer360)] = new()
        {
            ["type"] = CustomerTypes, ["preferredContactMethod"] = ContactChannels, ["lifecycleStage"] = Enum.GetNames<LifecycleStage>(),
        },
        [typeof(CustomerEndpoints.CreateCustomerRequest)] = new() { ["type"] = CustomerTypes },
        [typeof(CustomerEndpoints.ConsentRequest)] = new() { ["channel"] = ContactChannels, ["status"] = ConsentStatuses },
        [typeof(CustomerEndpoints.ConsentView)] = new() { ["channel"] = ContactChannels, ["status"] = ConsentStatuses, ["basis"] = Enum.GetNames<ConsentBasis>() },
        [typeof(CustomerEndpoints.EmailView)] = new() { ["label"] = ContactLabels },
        [typeof(CustomerEndpoints.PhoneView)] = new() { ["label"] = ContactLabels },
        [typeof(CustomerEndpoints.EmailRequest)] = new() { ["label"] = ContactLabels },
        [typeof(CustomerEndpoints.PhoneRequest)] = new() { ["label"] = ContactLabels },
        [typeof(CustomerEndpoints.LeadView)] = new() { ["type"] = LeadTypes, ["status"] = LeadStatuses },
        [typeof(CustomerEndpoints.OpportunityView)] = new() { ["stage"] = OpportunityStages },
        [typeof(CustomerActivityView)] = new() { ["kind"] = ActivityKinds, ["direction"] = Directions },
        [typeof(CustomerVehicleView)] = new() { ["relationship"] = Enum.GetNames<VehicleRelationship>() },
        [typeof(CustomerDealView)] = new()
        {
            ["type"] = Enum.GetNames<DealerPlatform.Data.Sales.DealType>(), ["status"] = Enum.GetNames<DealerPlatform.Data.Sales.DealStatus>(),
            ["role"] = Enum.GetNames<DealerPlatform.Data.Sales.BuyerRole>(),
        },
        [typeof(CustomerRepairOrderView)] = new() { ["status"] = Enum.GetNames<DealerPlatform.Data.Service.RoStatus>() },
        [typeof(ActivityEndpoints.ActivityRequest)] = new() { ["kind"] = LoggableActivityKinds, ["direction"] = Directions },
        [typeof(TimelineItem)] = new()
        {
            ["type"] = ["Activity", "Message"], ["kind"] = ActivityKinds, ["direction"] = Directions, ["channel"] = ContactChannels,
            ["deliveryStatus"] = Enum.GetNames<DeliveryStatus>(),
        },
        [typeof(TaskEndpoints.TaskItem)] = new() { ["type"] = TaskTypes, ["priority"] = TaskPriorities, ["status"] = Enum.GetNames<CrmTaskStatus>() },
        [typeof(TaskEndpoints.TaskRequest)] = new() { ["type"] = TaskTypes, ["priority"] = TaskPriorities },
        [typeof(AppointmentEndpoints.AppointmentItem)] = new() { ["type"] = AppointmentTypes, ["status"] = AppointmentStatuses },
        [typeof(AppointmentEndpoints.CreateRequest)] = new() { ["type"] = AppointmentTypes },
        [typeof(AppointmentEndpoints.StatusRequest)] = new() { ["status"] = AppointmentStatuses },
        [typeof(MessageEndpoints.SendRequest)] = new() { ["channel"] = MessageChannels },
        // CRM daily work Task 4: the look-ups.
        [typeof(LeadSourceOption)] = new() { ["category"] = Enum.GetNames<LeadSourceCategory>() },
        [typeof(SendingTemplate)] = new() { ["channel"] = MessageChannels },
        // CRM daily work Task 6: My day.
        [typeof(MyDayLead)] = new() { ["type"] = LeadTypes },
        [typeof(MyDayReply)] = new() { ["channel"] = MessageChannels },
        // CRM showroom Task 3: the up queue and the visits.
        [typeof(UpQueueEntry)] = new() { ["status"] = Enum.GetNames<UpQueueStatus>() },
        [typeof(BoardVisit)] = new() { ["upType"] = UpTypes },
        [typeof(ShowroomEndpoints.StartVisitRequest)] = new() { ["upType"] = UpTypes },
        [typeof(ShowroomEndpoints.MoveRequest)] = new() { ["direction"] = ["up", "down"] },
        [typeof(ShowroomEndpoints.HandOverRequest)] = new() { ["to"] = ["next", "me"] },
    };

    /// <summary>CRM daily work Task 6: what a screen must know about an answer that its members' types do not say.</summary>
    private static readonly Dictionary<Type, string> TypeDescriptions = new()
    {
        [typeof(MyDay)] = "The signed-in person's day at a store. today (the store's local date, yyyy-MM-dd), tasks and appointments are null "
                          + "when the store has no time zone set or its value is not a known zone; unowned is null unless the person holds lead.assign at the store. Each list "
                          + "holds at most 10 items; total counts them all.",
        [typeof(MyDayReply)] = "A customer waiting for a reply at the store. leadId is the customer's newest open lead at the store (null when there "
                               + "is none), which is not always the lead whose assignee owns the reply.",
        [typeof(UpQueueEntry)] = "A member of a store's up queue; position 1 is the front. canTakeCustomers: active and holding lead.write at the store. "
                                 + "It says nothing about status: a walk-in with no salesperson named goes to the first member who is Available and can take customers.",
        [typeof(OpenVisits)] = "A store's visits that have not ended, whatever day they arrived, oldest first: at most the "
                               + "200 newest. more: older open visits were left out.",
    };

    /// <summary>Final review A1: query parameters the handler requires (it answers 400 without them), by operation id.</summary>
    private static readonly Dictionary<string, string[]> RequiredQueryParameters = new(StringComparer.Ordinal)
    {
        ["removeThirdPartyConsentSource"] = ["reason"],
        ["opsClearSetting"] = ["rooftopId", "reason"],
        ["clearSetting"] = ["rooftopId"],
        ["getCrmDashboard"] = ["rooftopId", "from", "to"],
        ["listAssignablePeople"] = ["rooftopId"],
        ["listSendingTemplates"] = ["rooftopId", "channel"],
        ["getMyDay"] = ["rooftopId"],
    };

    /// <summary>Which type claimed each schema id (ids must be unique: <see cref="SchemaId"/>).</summary>
    private static readonly ConcurrentDictionary<string, Type> SchemaIds = new(StringComparer.Ordinal);

    /// <summary>Development, or the Test environment (<see cref="StartupValidation.IsDevelopmentOrTest"/>): the only environments with a document.</summary>
    public static bool IsServed(IHostEnvironment environment) => StartupValidation.IsDevelopmentOrTest(environment);

    /// <summary>Whether a route (with or without its leading slash) is under an allow-listed prefix, by whole segments.</summary>
    public static bool IsDocumented(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var normalized = path[0] == '/' ? path : "/" + path;
        return DocumentedPrefixes.Any(p => StartsWithSegments(normalized, p));
    }

    private static bool StartsWithSegments(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (path.Length == prefix.Length || path[prefix.Length] == '/');

    /// <summary>The OpenAPI document service, in Development and Test only.</summary>
    public static IServiceCollection AddPlatformOpenApi(this IServiceCollection services, IHostEnvironment environment)
    {
        if (!IsServed(environment))
            return services;
        services.AddOpenApi(DocumentName, o =>
        {
            o.ShouldInclude = d => IsDocumented(d.RelativePath) || d.ActionDescriptor.EndpointMetadata.OfType<DocumentedOperationMetadata>().Any();
            o.CreateSchemaReferenceId = SchemaId;
            o.AddSchemaTransformer(TransformSchema);
            o.AddOperationTransformer(TransformOperation);
            o.AddDocumentTransformer(TransformDocument);
        });
        return services;
    }

    /// <summary><c>GET /openapi/v1.json</c>, anonymous and without tenant resolution, in Development and Test only (elsewhere no route: 404).</summary>
    public static WebApplication MapPlatformOpenApi(this WebApplication app)
    {
        if (IsServed(app.Environment))
            app.MapOpenApi(DocumentPath).AllowAnonymous().SkipTenantResolution();
        return app;
    }

    /// <summary>Documents the endpoint's use of <c>If-Match</c> (document metadata only; the handler does the checking).</summary>
    public static TBuilder WithIfMatch<TBuilder>(this TBuilder builder, IfMatchUse use) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new IfMatchMetadata(use));

    /// <summary>Documents the <c>ETag</c> header on the responses with <paramref name="statuses"/> (document metadata only).</summary>
    public static TBuilder WithETag<TBuilder>(this TBuilder builder, params int[] statuses) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new ETagMetadata(statuses));

    /// <summary>
    /// Documents this one operation although its route is not under <see cref="DocumentedPrefixes"/> (document metadata only). A prefix would
    /// document every route under it, sensitive data and configuration included; this documents exactly the operations a client uses. The
    /// operation still needs a name (<c>WithName</c>) and its success responses (<c>Produces</c>).
    /// </summary>
    public static TBuilder Documented<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new DocumentedOperationMetadata());

    /// <summary>
    /// Documents a problem answer with <paramref name="status"/> beyond the statuses the conventions imply (document metadata only). One per
    /// status: a later one for the same status, or one for a convention status, replaces its description.
    /// </summary>
    public static TBuilder WithProblem<TBuilder>(this TBuilder builder, int status, string description) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new ProblemMetadata(status, description));

    // ---------------------------------------------------------------- schemas

    /// <summary>The type's name, prefixed by its area when nested in an area's endpoint class; unique per type (a clash throws).</summary>
    internal static string? SchemaId(JsonTypeInfo info)
    {
        var id = OpenApiOptions.CreateDefaultSchemaReferenceId(info);
        // T? shares T's schema; arbitrary JSON (a connection's config) stays inline as an unconstrained schema.
        var type = Nullable.GetUnderlyingType(info.Type) ?? info.Type;
        if (id is null || type == typeof(System.Text.Json.JsonElement))
            return null;
        if (!type.IsGenericType && type.DeclaringType is { } declaring && AreaPrefix(declaring) is { } prefix && !id.StartsWith(prefix, StringComparison.Ordinal))
            id = prefix + id;
        var owner = SchemaIds.GetOrAdd(id, type);
        return owner == type
            ? id
            : throw new InvalidOperationException($"OpenAPI schema id '{id}' is claimed by both {owner.FullName} and {type.FullName}.");
    }

    private static string? AreaPrefix(Type declaring) => declaring.Name switch
    {
        var n when n.StartsWith("Ops", StringComparison.Ordinal) && n.EndsWith(EndpointsSuffix, StringComparison.Ordinal) => "Ops",
        "AdminEndpoints" => "Admin",
        // CRM daily work Task 1: LeadEndpoints.StatusRequest is LeadStatusRequest, AppointmentEndpoints.StatusRequest AppointmentStatusRequest.
        var n when declaring.Namespace == CrmEndpointsNamespace && n.Length > EndpointsSuffix.Length && n.EndsWith(EndpointsSuffix, StringComparison.Ordinal)
            => n[..^EndpointsSuffix.Length],
        _ => null,
    };

    private const string EndpointsSuffix = "Endpoints";

    private static readonly string? CrmEndpointsNamespace = typeof(LeadEndpoints).Namespace;

    private static Task TransformSchema(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken ct)
    {
        // Examples never come from here (the document must not carry a value that looks like a secret); drop any the generator adds.
        schema.Examples = null;
        // Numbers: the web JSON defaults also READ numbers from strings, so the exporter writes "integer or string" with a digits pattern. The
        // API always writes numbers and clients send numbers: document them as numbers (keeping null where it is allowed).
        if (schema.Type is { } type && type.HasFlag(JsonSchemaType.String) && (type.HasFlag(JsonSchemaType.Integer) || type.HasFlag(JsonSchemaType.Number)))
        {
            schema.Type = type & ~JsonSchemaType.String;
            schema.Pattern = null;
        }
        // A secret request member (the property's own schema): write-only, no default.
        if (context.JsonPropertyInfo is { } property && WriteOnlyMembers.TryGetValue(property.DeclaringType, out var members)
            && members.Contains(property.Name, StringComparer.Ordinal))
        {
            schema.WriteOnly = true;
            schema.Default = null;
        }
        // Final review A1: a status-like string member lists its literal values (null too where the member may be null).
        if (context.JsonPropertyInfo is { } named && EnumMembers.TryGetValue(named.DeclaringType, out var enumMembers)
            && enumMembers.TryGetValue(named.Name, out var values))
        {
            var literals = values.Select(v => (JsonNode?)JsonValue.Create(v)).ToList();
            if (schema.Type is { } t && t.HasFlag(JsonSchemaType.Null))
                literals.Add(null);
            schema.Enum = literals!;
        }
        if (context.JsonPropertyInfo is null && context.JsonTypeInfo.Type == typeof(ProviderCredentials))
            schema.Description = "Provider credentials: write-only, never returned, logged or audited.";
        if (context.JsonPropertyInfo is null && TypeDescriptions.TryGetValue(context.JsonTypeInfo.Type, out var typeDescription))
            schema.Description = typeDescription;
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- operations

    private static Task TransformOperation(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        var description = context.Description;
        var metadata = description.ActionDescriptor.EndpointMetadata;
        var method = description.HttpMethod ?? "GET";
        var path = "/" + (description.RelativePath ?? "").TrimStart('/');
        var document = context.Document;

        // Operation id: the endpoint's name, which the generated client uses as its function name.
        operation.OperationId = metadata.OfType<IEndpointNameMetadata>().LastOrDefault()?.EndpointName
            ?? throw new InvalidOperationException($"OpenAPI: {method} {path} is documented but has no endpoint name (add WithName).");

        // A nullable body (T?) is an optional body of T, not "T or the JSON null". A raw JSON body (JsonElement: the customer merge patch,
        // which tells an absent member from a null one) is an open object: any member, none declared.
        var rawJsonBody = description.ParameterDescriptions.Any(p => p.Source == Microsoft.AspNetCore.Mvc.ModelBinding.BindingSource.Body
                                                                     && p.Type == typeof(System.Text.Json.JsonElement));
        if (operation.RequestBody is OpenApiRequestBody { Content: { } bodyContent } body)
            foreach (var media in bodyContent.Values)
            {
                if (media.Schema is OpenApiSchema { OneOf: [OpenApiSchema { Type: JsonSchemaType.Null }, var actual] })
                {
                    media.Schema = actual;
                    body.Required = false;
                }
                if (rawJsonBody)
                    media.Schema = new OpenApiSchema { Type = JsonSchemaType.Object, AdditionalProperties = new OpenApiSchema() };
            }

        var parameters = operation.Parameters ??= [];
        if (RequiredQueryParameters.TryGetValue(operation.OperationId, out var requiredQuery))
            foreach (var parameter in parameters.OfType<OpenApiParameter>().Where(p => p.In == ParameterLocation.Query && requiredQuery.Contains(p.Name, StringComparer.Ordinal)))
                parameter.Required = true;
        var unsafeMethod = !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method));
        if (unsafeMethod)
            parameters.Add(Header(AuthSetup.AntiforgeryHeaderName, required: true,
                "Antiforgery token from GET /api/account/antiforgery; required on every state-changing request."));

        var ifMatch = metadata.OfType<IfMatchMetadata>().LastOrDefault();
        if (ifMatch is not null)
            parameters.Add(Header("If-Match", ifMatch.Use == IfMatchUse.Required, ifMatch.Use == IfMatchUse.Required
                ? "The ETag of your last read of the resource (one strong ETag). Missing: 428; stale or malformed: 412."
                : "The ETag of your last read of the resource; not needed to create it, required once it exists (428); stale or malformed: 412."));

        // Final review A1: under impersonation only GET/HEAD and the endpoints marked AllowImpersonatedWrite run, so an unsafe method without
        // the mark does not advertise the headers (it would answer 403 to them).
        if (ImpersonablePrefixes.Any(p => StartsWithSegments(path, p)) && (!unsafeMethod || metadata.OfType<ImpersonatedWriteMetadata>().Any()))
        {
            parameters.Add(Header(TenantResolutionMiddleware.ImpersonationHeader, required: false,
                "Platform operators only: the tenant to act as (read-only without a session). Anyone else sending it gets 403.", "uuid"));
            parameters.Add(Header(ImpersonationSessions.SessionHeader, required: false,
                "Platform operators only, with X-Impersonate-Tenant: a live impersonation session id (needed to write, and for the admin reads).", "uuid"));
        }

        // Authentication: the session cookie, except on anonymous endpoints.
        var anonymous = metadata.OfType<IAllowAnonymous>().Any();
        operation.Security = anonymous
            ? []
            : [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(CookieSchemeId, document)] = [] }];

        var responses = operation.Responses ??= new OpenApiResponses();

        // Errors: the statuses the conventions imply, then a default; all problem details.
        var errors = new SortedDictionary<int, string>();
        if (unsafeMethod || operation.Parameters.Any(p => p.In == ParameterLocation.Query))
            errors[StatusCodes.Status400BadRequest] = "The request is not valid (problem type validation-failed, field messages in errors), or the antiforgery token is missing or invalid.";
        if (!anonymous)
        {
            errors[StatusCodes.Status401Unauthorized] = "Sign-in required.";
            errors[StatusCodes.Status403Forbidden] = "Not allowed for this account (or a restricted session, or an impersonation it does not allow).";
        }
        if (path.Contains('{', StringComparison.Ordinal))
            errors[StatusCodes.Status404NotFound] = "The resource was not found.";
        if (ifMatch is not null)
        {
            errors[StatusCodes.Status412PreconditionFailed] = "If-Match names another version (or is malformed): read the resource again.";
            errors[StatusCodes.Status428PreconditionRequired] = "If-Match is required.";
        }
        foreach (var problem in metadata.OfType<ProblemMetadata>())
            errors[problem.Status] = problem.Description;
        foreach (var (status, text) in errors)
            responses[status.ToString(System.Globalization.CultureInfo.InvariantCulture)] = ProblemResponse(text, document);
        responses["default"] = ProblemResponse("An error, as RFC 9457 problem details.", document);

        // ETag on the responses that set it (a success, and for a refused dealer key its 400).
        foreach (var status in metadata.OfType<ETagMetadata>().SelectMany(e => e.Statuses))
        {
            var key = status.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!responses.TryGetValue(key, out var existing) || existing is not OpenApiResponse response)
                throw new InvalidOperationException($"OpenAPI: {operation.OperationId} declares an ETag on {status}, which it does not produce.");
            (response.Headers ??= new Dictionary<string, IOpenApiHeader>())["ETag"] = new OpenApiHeader
            {
                Description = "The resource's new version; send it back as If-Match.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            };
        }
        return Task.CompletedTask;
    }

    private static OpenApiParameter Header(string name, bool required, string description, string? format = null) => new()
    {
        Name = name,
        In = ParameterLocation.Header,
        Required = required,
        Description = description,
        Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = format },
    };

    private static OpenApiResponse ProblemResponse(string description, OpenApiDocument? document) => new()
    {
        Description = description,
        Content = new Dictionary<string, OpenApiMediaType>
        {
            [ProblemJson] = new() { Schema = new OpenApiSchemaReference(ProblemSchemaId, document) },
        },
    };

    // ---------------------------------------------------------------- document

    private static Task TransformDocument(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken ct)
    {
        document.Info = new OpenApiInfo
        {
            Title = "DealerDynamo console, admin and CRM API",
            Version = DocumentName,
            Description = "The operator console (/ops), the dealer administration API (/api/admin), settings, the signed-in user, the account endpoints, "
                + "chat, and the CRM operations the dealership screens use. "
                + "Cookie authentication; every state-changing request carries the antiforgery header; errors are RFC 9457 problem details.",
        };
        // No servers entry: the client calls the API on its own origin (and the document never names a host).
        document.Servers = [];
        var components = document.Components ??= new OpenApiComponents();
        (components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>())[CookieSchemeId] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Name = AuthSetup.ApplicationCookieName,
            Description = "The session cookie set by POST /api/account/login (and the two-factor step); sent by the browser.",
        };
        var schemas = components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        RelaxRequestSchemas(document, schemas);
        schemas[ProblemSchemaId] = ProblemSchema(document);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The exporter lists every constructor parameter as required. A response always carries them (null included), but a request body is read
    /// with System.Text.Json's defaults, where a missing member is simply null: so in a schema used only by request bodies, a member that may be
    /// null is not required (the handler's validation says what must be set, with a 400).
    /// </summary>
    private static void RelaxRequestSchemas(OpenApiDocument document, IDictionary<string, IOpenApiSchema> schemas)
    {
        var requests = new HashSet<string>(StringComparer.Ordinal);
        var responses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in (document.Paths ?? []).Values.SelectMany(p => (p.Operations ?? []).Values))
        {
            foreach (var media in (operation.RequestBody?.Content ?? new Dictionary<string, OpenApiMediaType>()).Values)
                Collect(media.Schema, schemas, requests);
            foreach (var response in (operation.Responses ?? []).Values)
                foreach (var media in (response.Content ?? new Dictionary<string, OpenApiMediaType>()).Values)
                    Collect(media.Schema, schemas, responses);
        }
        foreach (var id in requests.Except(responses))
            if (schemas[id] is OpenApiSchema { Required: { } required, Properties: { } properties })
                foreach (var name in required.Where(n => properties.TryGetValue(n, out var member) && member.Type is { } type && type.HasFlag(JsonSchemaType.Null)).ToList())
                    required.Remove(name);
    }

    /// <summary>The component ids <paramref name="schema"/> refers to, transitively.</summary>
    private static void Collect(IOpenApiSchema? schema, IDictionary<string, IOpenApiSchema> schemas, HashSet<string> ids)
    {
        switch (schema)
        {
            case null:
                return;
            case OpenApiSchemaReference { Reference.Id: { } id }:
                if (ids.Add(id) && schemas.TryGetValue(id, out var target))
                    Collect(target, schemas, ids);
                return;
        }
        foreach (var child in (schema.Properties ?? new Dictionary<string, IOpenApiSchema>()).Values
                     .Concat(schema.OneOf ?? []).Concat(schema.AnyOf ?? []).Concat(schema.AllOf ?? [])
                     .Append(schema.Items).Append(schema.AdditionalProperties))
            Collect(child, schemas, ids);
    }

    private static OpenApiSchema ProblemSchema(OpenApiDocument document)
    {
        static OpenApiSchema Text(string description, JsonSchemaType type = JsonSchemaType.String, string? format = null) =>
            new() { Type = type, Format = format, Description = description };

        var properties = new Dictionary<string, IOpenApiSchema>
        {
            ["type"] = Text("The problem type URI (https://dealer-platform/errors/{slug}).", format: "uri"),
            ["title"] = Text("A short, fixed summary of the problem type."),
            ["status"] = Text("The HTTP status code.", JsonSchemaType.Integer, "int32"),
            ["detail"] = Text("What went wrong and what to do; never a submitted value."),
            ["instance"] = Text("The request, when given."),
            ["correlationId"] = Text("The request's correlation id (also the X-Correlation-Id response header).", format: "uuid"),
            ["reasonCode"] = Text("A short machine-readable code refining the type (for example account-changed, provisioning-busy)."),
            ["errors"] = new OpenApiSchema
            {
                Description = "Validation errors: field name to message (validation-failed), or the password rules not met (password-rejected).",
                OneOf =
                [
                    new OpenApiSchema { Type = JsonSchemaType.Object, AdditionalProperties = new OpenApiSchema { Type = JsonSchemaType.String } },
                    new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String } },
                ],
            },
            ["blockingStep"] = Text("Onboarding: the earlier step to finish first (onboarding-out-of-order)."),
            // CRM daily work Task 1: the composer tells the person when a text may go, and why consent refused it.
            ["notBefore"] = Text("quiet-hours: the earliest time the text may be sent, UTC", format: "date-time"),
            ["reason"] = Text("consent refusals: the consent rule's reason code"),
            // User management Task 3: an invitation to an address a person of the dealership already has names that person.
            // Account recovery final fix S10: the staff invitation's refusal names nobody.
            ["personId"] = Text("People: on the dealer's invitation, the person of this dealership who already has the address "
                                + "(person-address-in-use); the staff invitation's refusal never carries it.", format: "uuid"),
            // Staff console Task 15: the webhook refusals of the SendGrid connect action name the hosts as data.
            ["webhookHosts"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Array,
                Description = "Onboarding (webhooks-would-be-replaced, webhook-limit-reached): the webhooks' host names, read in this request; "
                              + "ours = DealerDynamo's own host.",
                Items = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Required = new HashSet<string> { "host", "ours" },
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        ["host"] = Text("A host name, never a URL."), ["ours"] = Text("DealerDynamo's own webhook host.", JsonSchemaType.Boolean),
                    },
                },
            },
        };
        if (document.Components?.Schemas?.ContainsKey("ProvisioningView") == true)
            properties["step"] = new OpenApiSchemaReference("ProvisioningView", document);
        return new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Description = "RFC 9457 problem details (application/problem+json) with the API's extension members.",
            Properties = properties,
            AdditionalProperties = new OpenApiSchema(),
        };
    }
}
