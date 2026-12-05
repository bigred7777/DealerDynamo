using RabbitMQ.Client;

namespace DealerPlatform.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    /// <summary>Secret (it carries the credentials): an environment variable or user secrets, never committed config.</summary>
    public string Uri { get; set; } = "";

    public string ClientName { get; set; } = "dealerplatform";

    /// <summary>
    /// The parsed <c>RabbitMq:Uri</c>: an absolute <c>amqp://</c> or <c>amqps://</c> URI. The message names the setting, never the
    /// value (it carries the credentials).
    /// </summary>
    /// <exception cref="InvalidOperationException">The URI is missing or not an AMQP URI.</exception>
    public static System.Uri RequireValidUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(Uri)}' is required: an amqp:// or amqps:// URI (environment variable RabbitMq__Uri or user secrets).");
        if (!System.Uri.TryCreate(uri.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme is not ("amqp" or "amqps"))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(Uri)}' is not valid: expected an absolute amqp:// or amqps:// URI.");
        return parsed;
    }
}

/// <summary>Singleton holder of one auto-recovering connection (created lazily).</summary>
public sealed class RabbitMqConnection(RabbitMqOptions options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;

    public async Task<IConnection> GetAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open) return open;
        await _gate.WaitAsync(ct);
        try
        {
            // A recovering connection is not IsOpen but stays usable once recovered; only create when never created.
            if (_connection is null)
            {
                var factory = new ConnectionFactory
                {
                    // A clear, value-free message instead of a UriFormatException on every retry.
                    Uri = RabbitMqOptions.RequireValidUri(options.Uri),
                    ClientProvidedName = options.ClientName,
                    AutomaticRecoveryEnabled = true,
                    TopologyRecoveryEnabled = true,
                    NetworkRecoveryInterval = TimeSpan.FromSeconds(1),
                };
                _connection = await factory.CreateConnectionAsync(ct);
            }
            return _connection;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
        _gate.Dispose();
    }
}
