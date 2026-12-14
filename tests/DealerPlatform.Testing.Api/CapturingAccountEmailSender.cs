using System.Collections.Concurrent;
using DealerPlatform.Identity;

namespace DealerPlatform.Testing.Api;

/// <summary>
/// Test double for <see cref="IAccountEmailSender"/>: keeps every message (with its link) instead of sending it. Password resets are sent from
/// the API's background queue (user management Task 1, fix round 1), so a test awaits them with <see cref="WaitForAsync"/> (no sleeps).
/// </summary>
public sealed class CapturingAccountEmailSender : IAccountEmailSender
{
    private readonly ConcurrentQueue<AccountEmail> _sent = new();
    private readonly List<(Func<AccountEmail, bool> Match, TaskCompletionSource<AccountEmail> Done)> _waiters = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<AccountEmail> Sent => [.. _sent];

    public Task SendAsync(AccountEmail email, CancellationToken ct)
    {
        List<TaskCompletionSource<AccountEmail>> matched = [];
        lock (_lock)
        {
            _sent.Enqueue(email);
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Match(email))
                {
                    matched.Add(_waiters[i].Done);
                    _waiters.RemoveAt(i);
                }
            }
        }
        foreach (var done in matched)
            done.TrySetResult(email);
        return Task.CompletedTask;
    }

    /// <summary>The first message of <paramref name="kind"/> to <paramref name="to"/>: already sent, or the next one to arrive.</summary>
    public Task<AccountEmail> WaitForAsync(AccountEmailKind kind, string to)
    {
        bool Match(AccountEmail e) => e.Kind == kind && string.Equals(e.To, to, StringComparison.OrdinalIgnoreCase);
        lock (_lock)
        {
            if (_sent.FirstOrDefault(Match) is { } sent)
                return Task.FromResult(sent);
            var done = new TaskCompletionSource<AccountEmail>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((Match, done));
            // A guard against a hung test only: a message that never comes fails the test instead of blocking the run.
            return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>The link of the last message of <paramref name="kind"/> sent to <paramref name="to"/> (a security notice has none: throws).</summary>
    public string LastLink(AccountEmailKind kind, string to) =>
        _sent.Last(e => e.Kind == kind && string.Equals(e.To, to, StringComparison.OrdinalIgnoreCase)).Link
        ?? throw new InvalidOperationException("That message carries no link.");
}
