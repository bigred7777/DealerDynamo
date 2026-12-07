using System.Collections.Concurrent;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// What a stub (Logging) provider accepted on this host instance, keyed by our message id, so its <c>LookupAsync</c> can answer
/// <see cref="SendLookupResult.Found"/> or <see cref="SendLookupResult.NotFound"/> (Plan 4 Task 2). In memory only: another host instance, or
/// this one after a restart, answers NotFound. Bounded: past <see cref="Capacity"/> entries the oldest are forgotten. Ids only, no personal
/// data. Thread-safe.
/// </summary>
internal sealed class StubSendLog
{
    /// <summary>The most sends remembered.</summary>
    public const int Capacity = 10_000;

    private readonly ConcurrentDictionary<Guid, string> _sent = new();
    private readonly ConcurrentQueue<Guid> _order = new();

    public void Record(Guid messageId, string providerMessageId)
    {
        if (_sent.TryAdd(messageId, providerMessageId))
            _order.Enqueue(messageId);
        else
            _sent[messageId] = providerMessageId;
        while (_sent.Count > Capacity && _order.TryDequeue(out var oldest))
            _sent.TryRemove(oldest, out _);
    }

    public SendLookupResult Lookup(Guid messageId) =>
        _sent.TryGetValue(messageId, out var id) ? new SendLookupResult.Found(id) : new SendLookupResult.NotFound();
}
