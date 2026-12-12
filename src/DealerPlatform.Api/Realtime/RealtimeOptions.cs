namespace DealerPlatform.Api.Realtime;

/// <summary>Settings of the notifications hub (section <c>Realtime</c>; non-secret).</summary>
public sealed class RealtimeOptions
{
    public const string SectionName = "Realtime";

    /// <summary>
    /// Origins (<c>scheme://host[:port]</c>) allowed to open the hub. Empty (the default) means same origin only: the request's own
    /// scheme and host, which behind a proxy needs forwarded headers configured (<c>Hosting:KnownProxies</c> / <c>Hosting:KnownNetworks</c>) or an explicit list here.
    /// </summary>
    public string[] AllowedOrigins { get; set; } = [];

    /// <summary>
    /// How often a live connection re-checks its security stamp and that its user and tenant are still active (read uncached from SQL);
    /// a connection whose user was disabled or whose tenant was suspended is closed at the next check.
    /// </summary>
    public TimeSpan RevalidationInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The longest a dealership connection waits at connect for its user's permissions (chat plan Task 5: whether it joins the support
    /// group). On timeout or failure it goes on without the support group.
    /// </summary>
    public TimeSpan PermissionReadTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
