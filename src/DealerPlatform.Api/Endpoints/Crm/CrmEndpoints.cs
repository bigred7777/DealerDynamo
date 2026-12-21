namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Maps every CRM endpoint (ruling R7). Each Plan 3 task adds its own <c>Map…Endpoints</c> call here; the module's services come
/// from <c>services.AddCrm(configuration)</c> (DealerPlatform.Crm).
/// </summary>
public static class CrmEndpoints
{
    public static IEndpointRouteBuilder MapCrmEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapCustomerEndpoints();
        app.MapRoutingRuleEndpoints();
        app.MapIntakeEndpoints();
        app.MapLeadEndpoints();
        app.MapOpportunityEndpoints();
        app.MapActivityEndpoints();
        app.MapTaskEndpoints();
        app.MapTemplateEndpoints();
        app.MapMessageEndpoints();
        app.MapMessageWebhookEndpoints();
        app.MapProviderWebhookEndpoints();
        app.MapRevocationEndpoints();
        app.MapSalesProcessEndpoints();
        app.MapShowroomEndpoints();
        app.MapAppointmentEndpoints();
        app.MapCampaignEndpoints();
        app.MapUnsubscribeEndpoints();
        app.MapDashboardEndpoints();
        app.MapCrmLookupEndpoints();
        app.MapMyDayEndpoints();
        return app;
    }
}
