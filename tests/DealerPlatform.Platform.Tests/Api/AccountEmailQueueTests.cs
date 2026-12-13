using DealerPlatform.Api.Auth;
using DealerPlatform.Identity;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management Task 1, fix round 1: forgot-password sends outside the request, through a bounded in-memory queue and a hosted service, so
/// its response time never tells an existing address from an unknown one. No real waits: senders block on a TaskCompletionSource.
/// </summary>
public sealed class AccountEmailQueueTests
{
    private const string Recipient = "pat.lee@example.com";
    private const string Link = "https://app.dealer.example/account/reset-password?email=pat.lee%40example.com&token=FAKE-TOKEN-a1b2c3d4";

    private static AccountEmail Reset(string to = Recipient) => new(AccountEmailKind.PasswordReset, to, Link);

    private static (ILoggerFactory Factory, CapturingLoggerProvider Logs) Logging()
    {
        var logs = new CapturingLoggerProvider();
        return (LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace)), logs);
    }

    private static void AssertNothingLeaked(CapturingLoggerProvider logs)
    {
        var text = string.Join("\n", logs.Entries.Select(e => e.AllText));
        Assert.DoesNotContain("FAKE-TOKEN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("pat.lee", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fake failure text", text, StringComparison.Ordinal);
    }

    /// <summary>Records each send and its token; blocks while <see cref="Gate"/> is not completed.</summary>
    private sealed class GatedSender : IAccountEmailSender
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(AccountEmail Email, CancellationToken Token)> Calls { get; } = [];
        public Func<AccountEmail, Exception?> Fail { get; init; } = _ => null;
        public Task Entered => _entered.Task;

        public async Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add((email, ct));
            _entered.TrySetResult();
            await Gate.Task;
            if (Fail(email) is { } e)
                throw e;
        }
    }

    [Fact]
    public void The_queue_answers_at_once_and_drops_with_a_fixed_reason_when_full()
    {
        var (loggers, logs) = Logging();
        var queue = new AccountEmailQueue(loggers.CreateLogger<AccountEmailQueue>(), capacity: 2);

        Assert.True(queue.TryEnqueue(Reset()));
        Assert.True(queue.TryEnqueue(Reset("sam.ortiz@example.com")));
        Assert.False(queue.TryEnqueue(Reset("lee.chen@example.com")));

        var line = Assert.Single(logs.Entries, l => l.Level >= LogLevel.Warning);
        Assert.Equal("An account email of kind PasswordReset was dropped: the send queue is full.", line.Message);
        Assert.DoesNotContain("lee.chen", line.AllText, StringComparison.OrdinalIgnoreCase);
        AssertNothingLeaked(logs);
    }

    [Fact]
    public async Task The_worker_sends_each_queued_email_with_no_cancellation()
    {
        var (loggers, _) = Logging();
        var queue = new AccountEmailQueue(loggers.CreateLogger<AccountEmailQueue>());
        var sender = new GatedSender();
        sender.Gate.SetResult();
        var captured = new DealerPlatform.Testing.Api.CapturingAccountEmailSender();
        using var worker = new AccountEmailQueueWorker(queue, new Both(sender, captured), loggers.CreateLogger<AccountEmailQueueWorker>());
        await worker.StartAsync(CancellationToken.None);

        Assert.True(queue.TryEnqueue(Reset()));
        var sent = await captured.WaitForAsync(AccountEmailKind.PasswordReset, Recipient);

        Assert.Equal(Link, sent.Link);
        var call = Assert.Single(sender.Calls);
        Assert.False(call.Token.CanBeCanceled);
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_failed_send_is_logged_by_type_only_and_the_next_one_still_goes()
    {
        var (loggers, logs) = Logging();
        var queue = new AccountEmailQueue(loggers.CreateLogger<AccountEmailQueue>());
        var failing = new GatedSender { Fail = e => e.To == Recipient ? new InvalidOperationException($"fake failure text for {Recipient}") : null };
        failing.Gate.SetResult();
        var captured = new DealerPlatform.Testing.Api.CapturingAccountEmailSender();
        using var worker = new AccountEmailQueueWorker(queue, new Both(failing, captured), loggers.CreateLogger<AccountEmailQueueWorker>());
        await worker.StartAsync(CancellationToken.None);

        Assert.True(queue.TryEnqueue(Reset()));
        Assert.True(queue.TryEnqueue(Reset("sam.ortiz@example.com")));
        // Sends are one at a time, in order: once the second is through, the first one's failure has been logged.
        await captured.WaitForAsync(AccountEmailKind.PasswordReset, "sam.ortiz@example.com");

        var line = Assert.Single(logs.Entries, l => l.Level >= LogLevel.Warning);
        Assert.Equal("A queued account email of kind PasswordReset was not sent (InvalidOperationException).", line.Message);
        Assert.Null(line.Exception);
        AssertNothingLeaked(logs);
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task On_stop_the_queue_is_drained()
    {
        var (loggers, _) = Logging();
        var queue = new AccountEmailQueue(loggers.CreateLogger<AccountEmailQueue>());
        var captured = new DealerPlatform.Testing.Api.CapturingAccountEmailSender();
        using var worker = new AccountEmailQueueWorker(queue, captured, loggers.CreateLogger<AccountEmailQueueWorker>());
        for (var i = 0; i < 5; i++)
            Assert.True(queue.TryEnqueue(Reset($"person{i}@example.com")));

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(5, captured.Sent.Count);
        Assert.False(queue.TryEnqueue(Reset()));
    }

    [Fact]
    public async Task The_drain_is_bounded_when_a_send_hangs()
    {
        var (loggers, logs) = Logging();
        var queue = new AccountEmailQueue(loggers.CreateLogger<AccountEmailQueue>());
        var hanging = new GatedSender();
        using var worker = new AccountEmailQueueWorker(queue, hanging, loggers.CreateLogger<AccountEmailQueueWorker>(), drainTimeout: TimeSpan.Zero);
        await worker.StartAsync(CancellationToken.None);
        Assert.True(queue.TryEnqueue(Reset()));
        Assert.True(queue.TryEnqueue(Reset("sam.ortiz@example.com")));
        await hanging.Entered;

        // Returns although the send never finishes (drain time zero: no waiting).
        await worker.StopAsync(CancellationToken.None);

        Assert.Single(hanging.Calls);
        hanging.Gate.SetResult();
        AssertNothingLeaked(logs);
    }

    [Fact]
    public async Task Stopping_after_dispose_or_twice_is_harmless()
    {
        // WebApplicationFactory can dispose the services before it stops the host (found by SpaHostingTests in the full run).
        var (loggers, _) = Logging();
        var queue = new AccountEmailQueue(loggers.CreateLogger<AccountEmailQueue>());
        var worker = new AccountEmailQueueWorker(queue, new DealerPlatform.Testing.Api.CapturingAccountEmailSender(), loggers.CreateLogger<AccountEmailQueueWorker>());
        await worker.StartAsync(CancellationToken.None);

        worker.Dispose();
        await worker.StopAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);
        worker.Dispose();
    }

    /// <summary>A logger whose every call throws, as a broken logging pipeline can.</summary>
    private sealed class ThrowingLoggerProvider : ILoggerProvider
    {
        public int Calls;

        public ILogger CreateLogger(string categoryName) => new Throwing(this);

        public void Dispose() { }

        private sealed class Throwing(ThrowingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                Interlocked.Increment(ref owner.Calls);
                throw new InvalidOperationException("fake logging failure");
            }
        }
    }

    [Fact]
    public async Task A_logger_that_throws_while_reporting_a_failed_send_does_not_stop_the_next_email()
    {
        var throwing = new ThrowingLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(throwing).SetMinimumLevel(LogLevel.Trace));
        var queue = new AccountEmailQueue(loggers.CreateLogger<AccountEmailQueue>());
        var failing = new GatedSender { Fail = e => e.To == Recipient ? new InvalidOperationException("fake failure text") : null };
        failing.Gate.SetResult();
        var captured = new DealerPlatform.Testing.Api.CapturingAccountEmailSender();
        using var worker = new AccountEmailQueueWorker(queue, new Both(failing, captured), loggers.CreateLogger<AccountEmailQueueWorker>());
        await worker.StartAsync(CancellationToken.None);

        Assert.True(queue.TryEnqueue(Reset()));
        Assert.True(queue.TryEnqueue(Reset("sam.ortiz@example.com")));
        Assert.True(queue.TryEnqueue(Reset("lee.chen@example.com")));

        // A bound, not a wait: without the guard the loop has ended and these never come.
        await captured.WaitForAsync(AccountEmailKind.PasswordReset, "lee.chen@example.com").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(3, failing.Calls.Count);
        Assert.True(throwing.Calls >= 1); // the failed send was reported (and the report threw)
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void Queued_and_account_emails_never_print_the_address_or_the_link()
    {
        var email = Reset();
        var queued = new QueuedAccountEmail(email);

        foreach (var text in new[] { email.ToString(), queued.ToString() })
        {
            Assert.Contains("PasswordReset", text, StringComparison.Ordinal);
            Assert.DoesNotContain("FAKE-TOKEN", text, StringComparison.Ordinal);
            Assert.DoesNotContain("pat.lee", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Calls <paramref name="first"/>, then records in <paramref name="second"/> whether or not the first threw.</summary>
    private sealed class Both(IAccountEmailSender first, IAccountEmailSender second) : IAccountEmailSender
    {
        public async Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            try
            {
                await first.SendAsync(email, ct);
            }
            finally
            {
                await second.SendAsync(email, ct);
            }
        }
    }
}
