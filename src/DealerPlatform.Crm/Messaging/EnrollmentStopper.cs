using DealerPlatform.Data;

namespace DealerPlatform.Crm.Messaging;

/// <summary>Why cadence steps are being stopped (fixed slugs; safe to log).</summary>
public static class EnrollmentStopReasons
{
    /// <summary>The customer replied (SMS or email).</summary>
    public const string CustomerReplied = "customer-replied";

    /// <summary>The customer opted out (keyword, phrase, staff, or auto-converted flag).</summary>
    public const string OptedOut = "opted-out";
}

/// <summary>
/// <b>Task 13 hook.</b> Stops sales-process (cadence) steps for a customer: called by inbound messaging when the customer replies and
/// when they opt out, always with <c>autoOnly: true</c> (only automated steps stop; tasks for staff stay). Task 13 implements it
/// (<c>Processes.ProcessEnrollmentStopper</c>, registered by <c>AddCrm</c>/<c>AddCrmWorkers</c>) with <c>EnrollmentService.StopAsync</c> over
/// the customer's leads that have an Active enrollment. Runs inside the caller's transaction on the caller's context, so the stop commits with the inbound message or opt-out.
/// </summary>
public interface IEnrollmentStopper
{
    Task StopForCustomerAsync(PlatformDbContext db, Guid customerId, string reason, bool autoOnly, CancellationToken ct);
}

/// <summary>Does nothing: for tests and hosts that do not run sales processes (no longer the default registration since Task 13).</summary>
public sealed class NoOpEnrollmentStopper : IEnrollmentStopper
{
    public Task StopForCustomerAsync(PlatformDbContext db, Guid customerId, string reason, bool autoOnly, CancellationToken ct) => Task.CompletedTask;
}
