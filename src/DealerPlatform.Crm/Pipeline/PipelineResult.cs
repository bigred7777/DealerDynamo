namespace DealerPlatform.Crm.Pipeline;

/// <summary>How a lead or opportunity change ended (Plan 3 Task 9); the endpoints map each to its HTTP answer.</summary>
public enum PipelineOutcome
{
    Ok,
    /// <summary>No such row, or its rooftop is outside the caller's scope (404, never 403).</summary>
    NotFound,
    /// <summary>The <c>If-Match</c> version is no longer current (412).</summary>
    Stale,
    /// <summary>The move is not in the allowed table (409).</summary>
    InvalidTransition,
    /// <summary>A field is missing or names someone ineligible (400, see <see cref="PipelineResult.Errors"/>).</summary>
    Invalid,
    /// <summary>Reopening a lost opportunity without <c>lead.assign</c> at its rooftop (403).</summary>
    Forbidden,
    /// <summary><c>Sold</c> is only set by booking a deal (409 <c>sold-via-deal-booking</c>).</summary>
    SoldViaDealBooking,
    /// <summary>The row's stage does not allow the change: a <c>Sold</c> or <c>Lost</c> opportunity keeps its owner (409 <c>invalid-stage</c>).</summary>
    InvalidStage,
}

/// <param name="Outcome">How it ended.</param>
/// <param name="Errors">Field errors for <see cref="PipelineOutcome.Invalid"/>.</param>
/// <param name="OpportunityMoved">Lead assignment only: the lead's open opportunity was reassigned along with it.</param>
/// <param name="RowVersion">The row's new version after <see cref="PipelineOutcome.Ok"/> (the ETag to answer with).</param>
/// <param name="Id">The id of the row a create made (activities and tasks, Task 10).</param>
public sealed record PipelineResult(
    PipelineOutcome Outcome, IReadOnlyDictionary<string, string>? Errors = null, byte[]? RowVersion = null, bool OpportunityMoved = false, Guid? Id = null)
{
    public static PipelineResult Of(PipelineOutcome outcome) => new(outcome);

    public static PipelineResult Invalid(string field, string message) =>
        new(PipelineOutcome.Invalid, new Dictionary<string, string> { [field] = message });
}
