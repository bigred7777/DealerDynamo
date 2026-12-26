using System.Text.RegularExpressions;
using DealerPlatform.Data.Crm;
using DealerPlatform.Security.People;

namespace DealerPlatform.Crm.Showroom;

/// <summary>
/// The two notes a showroom visit leaves on the customer's timeline (CRM return visits Task 2): its salesperson was called, and it was handed
/// over. The stored body names people by id (<c>{user:&lt;id&gt;}</c>), because the database holds no person's name in plain form (people data
/// encryption); whoever answers activity bodies fills the names in with <see cref="PeopleIn"/> and <see cref="Read"/>.
/// <para>
/// They are system notes: no <c>UserId</c>, because a note with one counts as an answer to the customer
/// (<see cref="Messaging.ReplyWaiting"/>). That also tells them from what a person typed, which is never changed on reading: a logged
/// activity always has its author.
/// </para>
/// </summary>
public static partial class VisitNotes
{
    /// <summary>The <see cref="Activity.Outcome"/> of the note a call leaves; the one-minute call window is read from it.</summary>
    public const string CalledOutcome = "visit_called";

    /// <summary>The <see cref="Activity.Outcome"/> of the note a handover leaves.</summary>
    public const string HandedOverOutcome = "visit_handed_over";

    public static string Called(Guid actor, Guid salesperson) => Token(actor) + CalledEnding(salesperson);

    /// <summary>How the stored body of every call to <paramref name="salesperson"/> ends, whoever made it.</summary>
    public static string CalledEnding(Guid salesperson) => $" asked {Token(salesperson)} to come back to the customer.";

    /// <param name="from">Null: the visit had no salesperson.</param>
    /// <param name="to">Who has the visit now.</param>
    public static string HandedOver(Guid? from, Guid to) =>
        from is { } earlier ? $"The visit was handed from {Token(earlier)} to {Token(to)}." : $"The visit was handed to {Token(to)}.";

    /// <summary>The people a stored activity's body names by id; none for anything but these two notes. Read their names in one go.</summary>
    public static IEnumerable<Guid> PeopleIn(Guid? userId, string? outcome, string? body) =>
        IsVisitNote(userId, outcome) && body is not null ? PersonToken().Matches(body).Select(m => Guid.Parse(m.Groups[1].Value)) : [];

    /// <summary>
    /// The body as it is shown: these two notes with <paramref name="names"/> filled in (<see cref="PeopleDirectory.UnavailableName"/> for
    /// somebody not in them), any other body as it is stored.
    /// </summary>
    public static string? Read(Guid? userId, string? outcome, string? body, IReadOnlyDictionary<Guid, string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return IsVisitNote(userId, outcome) && body is not null
            ? PersonToken().Replace(body, m => names.TryGetValue(Guid.Parse(m.Groups[1].Value), out var name) ? name : PeopleDirectory.UnavailableName)
            : body;
    }

    private static bool IsVisitNote(Guid? userId, string? outcome) => userId is null && outcome is CalledOutcome or HandedOverOutcome;

    private static string Token(Guid user) => $"{{user:{user:D}}}";

    [GeneratedRegex(@"\{user:([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\}")]
    private static partial Regex PersonToken();
}
