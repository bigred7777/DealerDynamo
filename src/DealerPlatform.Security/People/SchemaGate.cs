namespace DealerPlatform.Security.People;

/// <summary>What this process knows about the database's schema.</summary>
public enum SchemaState
{
    /// <summary>Not compared yet, or the database could not be asked.</summary>
    NotVerified,

    /// <summary>Every migration of this build is applied. Never taken back once the host has started.</summary>
    Current,

    /// <summary>The database is out of date for this build: the process stops.</summary>
    Refused,
}

/// <summary>
/// The outcome of the start-up check of the database's schema (<c>DealerPlatform.Identity.Schema.SchemaStartupCheck</c>), read by the health
/// check <c>schema</c>, by the API (which serves nothing before <see cref="SchemaState.Current"/>), for the exit code, and by
/// <see cref="PeopleSchemaStartupCheck"/>, which also marks its own refusal here. One per process.
/// </summary>
public sealed class SchemaGate
{
    private volatile int _state = (int)SchemaState.NotVerified;

    public SchemaState State
    {
        get => (SchemaState)_state;
        set => _state = (int)value;
    }

    public bool IsCurrent => State == SchemaState.Current;
}
