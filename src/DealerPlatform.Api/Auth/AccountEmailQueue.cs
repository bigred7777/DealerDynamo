using System.Threading.Channels;
using DealerPlatform.Identity;

namespace DealerPlatform.Api.Auth;

/// <summary>An account email waiting in <see cref="AccountEmailQueue"/>. Holds the link (a token) in memory only; prints its kind only.</summary>
public sealed class QueuedAccountEmail(AccountEmail email)
{
    public AccountEmail Email { get; } = email ?? throw new ArgumentNullException(nameof(email));

    public override string ToString() => $"QueuedAccountEmail {{ Kind = {Email.Kind} }}";
}

/// <summary>
/// User management Task 1, fix round 1: account emails sent outside the request, so a response never waits on the provider (forgot-password
/// would otherwise answer an existing address as slowly as SendGrid and an unknown one at once). A bounded in-memory queue: when it is full,
/// or closed on shutdown, the email is dropped and a fixed reason is logged (the kind only: never the address or the link). Nothing is
/// persisted: an email still queued when the process dies is lost (the person asks again). Sent by <see cref="AccountEmailQueueWorker"/>.
/// </summary>
public sealed partial class AccountEmailQueue(ILogger<AccountEmailQueue> logger, int capacity = AccountEmailQueue.DefaultCapacity)
{
    public const int DefaultCapacity = 500;

    private readonly Channel<QueuedAccountEmail> _channel = Channel.CreateBounded<QueuedAccountEmail>(
        new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    private volatile bool _closed;

    internal ChannelReader<QueuedAccountEmail> Reader => _channel.Reader;

    /// <summary>Queues <paramref name="email"/> and returns at once: true when queued, false when dropped (full or closed; logged).</summary>
    public bool TryEnqueue(AccountEmail email)
    {
        ArgumentNullException.ThrowIfNull(email);
        if (_channel.Writer.TryWrite(new QueuedAccountEmail(email)))
            return true;
        if (_closed)
            LogDroppedClosed(logger, email.Kind);
        else
            LogDroppedFull(logger, email.Kind);
        return false;
    }

    /// <summary>Takes no more emails (shutdown); those already queued are still read.</summary>
    internal void Complete()
    {
        _closed = true;
        _channel.Writer.TryComplete();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "An account email of kind {Kind} was dropped: the send queue is full.")]
    private static partial void LogDroppedFull(ILogger logger, AccountEmailKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An account email of kind {Kind} was dropped: the API is shutting down.")]
    private static partial void LogDroppedClosed(ILogger logger, AccountEmailKind kind);
}

/// <summary>
/// Sends what <see cref="AccountEmailQueue"/> holds, one at a time, through <see cref="IAccountEmailSender"/> with
/// <see cref="CancellationToken.None"/>. A failure is logged with the exception type only (its message may name the recipient) and the next
/// email goes. On shutdown the queue is closed and drained for at most <see cref="DefaultDrainTimeout"/> (or the host's own shutdown time,
/// whichever is shorter); what is left after that is not sent.
/// </summary>
public sealed partial class AccountEmailQueueWorker(
    AccountEmailQueue queue, IAccountEmailSender sender, ILogger<AccountEmailQueueWorker> logger, TimeSpan? drainTimeout = null)
    : IHostedService, IDisposable
{
    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _drainTimeout = drainTimeout ?? DefaultDrainTimeout;
    private readonly CancellationTokenSource _drainOver = new();
    private Task _loop = Task.CompletedTask;
    private bool _disposed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Not a BackgroundService: its loop is started with the stopping token and never runs at all when the host stops at once, which
        // would skip the drain.
        var drainOver = _drainOver.Token; // taken once: still usable after Dispose
        _loop = Task.Run(() => RunAsync(drainOver), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken drainOver)
    {
        // On shutdown the queue is completed and drained: the loop ends when it is empty or the drain time is over. Each email is handled
        // under its own guard, so nothing one email does (a failing send, or a logger that throws while reporting it) ends the loop; should
        // the loop still end any other way, that is logged once at Critical (final review A4).
        try
        {
            while (await queue.Reader.WaitToReadAsync(drainOver))
            {
                while (!drainOver.IsCancellationRequested && queue.Reader.TryRead(out var item))
                    await SendOneAsync(item);
            }
        }
        catch (OperationCanceledException) when (drainOver.IsCancellationRequested)
        {
            // The drain time is over: what is still queued is not sent.
        }
        catch (Exception)
        {
            try
            {
                LogLoopEnded(logger);
            }
            catch (Exception)
            {
                // Nothing else can be done here: the logger itself is failing.
            }
        }
    }

    private async Task SendOneAsync(QueuedAccountEmail item)
    {
        try
        {
            await sender.SendAsync(item.Email, CancellationToken.None);
        }
        catch (Exception e)
        {
            try
            {
                LogNotSent(logger, item.Email.Kind, e.GetType().Name);
            }
            catch (Exception)
            {
                // A logger that throws must not stop the next email.
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Complete();
        // Idempotent, and harmless after Dispose (WebApplicationFactory may dispose the services before it stops the host): then the drain is
        // already over.
        CancellationTokenSource bounded;
        lock (_drainOver)
        {
            if (_disposed)
                return;
            _drainOver.CancelAfter(_drainTimeout);
            bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _drainOver.Token);
        }
        using (bounded)
            await _loop.WaitAsync(bounded.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public void Dispose()
    {
        lock (_drainOver)
        {
            if (_disposed)
                return;
            _disposed = true;
            _drainOver.Cancel();
            _drainOver.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A queued account email of kind {Kind} was not sent ({ErrorType}).")]
    private static partial void LogNotSent(ILogger logger, AccountEmailKind kind, string errorType);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The account email queue stopped unexpectedly: queued account emails are no longer sent until the API restarts.")]
    private static partial void LogLoopEnded(ILogger logger);
}
