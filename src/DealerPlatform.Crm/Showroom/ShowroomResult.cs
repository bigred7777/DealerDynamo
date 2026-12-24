namespace DealerPlatform.Crm.Showroom;

/// <summary>How a showroom or up-queue change ended (Plan 3 Task 14); the endpoints map each to its HTTP answer.</summary>
public enum ShowroomOutcome
{
    Ok,
    /// <summary>No such visit, or its rooftop is outside the caller's scope (404).</summary>
    NotFound,
    /// <summary>A field is invalid or names someone or something ineligible (400, see <see cref="ShowroomResult.Errors"/>).</summary>
    Invalid,
    /// <summary>A walk-in with no salesperson named found no <c>Available</c> queue member (409 <c>no-salesperson-available</c>).</summary>
    NoSalespersonAvailable,
    /// <summary>The visit already has <c>DepartedAt</c> (409 <c>visit-already-ended</c>).</summary>
    VisitAlreadyEnded,
    /// <summary>Join by someone already in the rooftop's queue (409).</summary>
    AlreadyInQueue,
    /// <summary>Leave, away or back by someone not in the rooftop's queue (409), or a manager moving or removing a non-member (404).</summary>
    NotInQueue,
    /// <summary>A manager's move whose two members are not neighbours in that direction now (409): the queue changed since it was read.</summary>
    QueueChanged,
}

/// <summary>The visit a walk-in logged.</summary>
/// <param name="CustomerCreated">
/// Whether a customer was made for it: false when the caller named one, or when the person typed in matched an existing customer.
/// </param>
public sealed record VisitStarted(Guid VisitId, Guid CustomerId, Guid OpportunityId, Guid SalespersonId, bool CustomerCreated);

/// <param name="Outcome">How it ended.</param>
/// <param name="Errors">Field errors for <see cref="ShowroomOutcome.Invalid"/>.</param>
/// <param name="Visit">The visit a walk-in logged (<see cref="ShowroomService.StartVisitAsync"/> only).</param>
public sealed record ShowroomResult(ShowroomOutcome Outcome, IReadOnlyDictionary<string, string>? Errors = null, VisitStarted? Visit = null)
{
    public static readonly ShowroomResult Ok = new(ShowroomOutcome.Ok);

    public static ShowroomResult Of(ShowroomOutcome outcome) => new(outcome);

    public static ShowroomResult Invalid(string field, string message) =>
        new(ShowroomOutcome.Invalid, new Dictionary<string, string>(StringComparer.Ordinal) { [field] = message });
}

/// <summary>
/// Thrown inside a showroom transaction to end it without committing anything (customer contact points, for one, are written at
/// once): <see cref="Intake.LeadTransaction.RunAsync{T}"/> rolls back and rethrows, and the service returns <see cref="Result"/>.
/// </summary>
internal sealed class ShowroomAbort(ShowroomResult result) : Exception("Showroom change refused: " + result.Outcome)
{
    public ShowroomResult Result { get; } = result;
}
