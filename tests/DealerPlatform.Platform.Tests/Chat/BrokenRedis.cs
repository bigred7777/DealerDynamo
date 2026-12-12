using StackExchange.Redis;

namespace DealerPlatform.Platform.Tests.Chat;

/// <summary>
/// Chat plan Task 3: an <see cref="IConnectionMultiplexer"/> whose database throws from every call, as an unreachable Redis does: either a
/// <see cref="RedisTimeoutException"/> (a <see cref="TimeoutException"/>) or a <see cref="RedisConnectionException"/> (a
/// <see cref="RedisException"/>), so both branches of a "Redis is down" catch are exercised.
/// </summary>
internal class BrokenRedis : System.Reflection.DispatchProxy
{
    public const string Timeout = "timeout";
    public const string Connection = "connection";

    private string _failure = Timeout;
    private IDatabase? _database;

    public static IConnectionMultiplexer Create(string failure)
    {
        var multiplexer = Create<IConnectionMultiplexer, BrokenRedis>();
        var database = Create<IDatabase, BrokenRedis>();
        ((BrokenRedis)(object)database)._failure = failure;
        ((BrokenRedis)(object)multiplexer)._failure = failure;
        ((BrokenRedis)(object)multiplexer)._database = database;
        return multiplexer;
    }

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IConnectionMultiplexer.GetDatabase) && _database is not null)
            return _database;
        Exception failure = _failure == Connection
            ? new RedisConnectionException(ConnectionFailureType.UnableToConnect, "test: Redis unreachable")
            : new RedisTimeoutException("test: simulated timeout", CommandStatus.Unknown);
        // Async members fail the way StackExchange.Redis does: a faulted task.
        if (targetMethod?.ReturnType is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var fromException = typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!.MakeGenericMethod(type.GetGenericArguments()[0]);
            return fromException.Invoke(null, [failure]);
        }
        if (targetMethod?.ReturnType == typeof(Task))
            return Task.FromException(failure);
        throw failure;
    }
}
