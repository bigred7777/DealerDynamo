using System.Collections.Concurrent;
using DealerPlatform.Identity;

namespace DealerPlatform.Platform.Tests.Identity;

/// <summary>Test double for <see cref="IAccountEmailSender"/>: keeps every message (with its link) instead of sending it.</summary>
public sealed class CapturingAccountEmailSender : IAccountEmailSender
{
    private readonly ConcurrentQueue<AccountEmail> _sent = new();

    public IReadOnlyList<AccountEmail> Sent => [.. _sent];

    public Task SendAsync(AccountEmail email, CancellationToken ct)
    {
        _sent.Enqueue(email);
        return Task.CompletedTask;
    }

    /// <summary>The link of the last message of <paramref name="kind"/> sent to <paramref name="to"/>.</summary>
    public string LastLink(AccountEmailKind kind, string to) =>
        _sent.Last(e => e.Kind == kind && string.Equals(e.To, to, StringComparison.OrdinalIgnoreCase)).Link;
}
