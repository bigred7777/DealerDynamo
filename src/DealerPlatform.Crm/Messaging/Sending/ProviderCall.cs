using System.Runtime.ExceptionServices;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// The outcome of one provider send call, classified (Plan 4 Task 1, shared with system texts in Task 2): exactly one of
/// <see cref="Result"/> (accepted), <see cref="Failure"/> (refused, with <see cref="Thrown"/> to rethrow the original exception) or
/// <see cref="UnknownCause"/> (the outcome cannot be known: nothing may be recorded).
/// </summary>
internal sealed record ProviderCallOutcome(
    ProviderSendResult? Result, ProviderSendException? Failure, ExceptionDispatchInfo? Thrown, Exception? UnknownCause)
{
    public bool IsUnknown => UnknownCause is not null;
}

/// <summary>
/// Runs a provider send and classifies what happened, for every two-phase sender (<see cref="MessageSender"/>,
/// <see cref="SystemSmsSender"/>). The call is made by the caller's delegate, which must pass <see cref="CancellationToken.None"/> to the
/// provider (fix round 1, M1). Classification (I1, ruling R3; fix round 2, N2): see <see cref="IsUnknownOutcome"/>; a
/// <see cref="ProviderSendException"/> keeps its kind; any other exception is <see cref="ProviderFailureKind.Transient"/>
/// (<see cref="MessageSender.UnclassifiedCode"/>).
/// </summary>
internal static class ProviderCall
{
    public static async Task<ProviderCallOutcome> InvokeAsync(Func<Task<ProviderSendResult>> send)
    {
        ArgumentNullException.ThrowIfNull(send);
        try
        {
            return new ProviderCallOutcome(await send(), null, null, null);
        }
        catch (Exception e) when (IsUnknownOutcome(e))
        {
            return new ProviderCallOutcome(null, null, null, e);
        }
        catch (ProviderSendException e)
        {
            return new ProviderCallOutcome(null, e, ExceptionDispatchInfo.Capture(e), null);
        }
        catch (Exception e)
        {
            return new ProviderCallOutcome(
                null, new ProviderSendException(ProviderFailureKind.Transient, MessageSender.UnclassifiedCode, e), ExceptionDispatchInfo.Capture(e), null);
        }
    }

    /// <summary>
    /// Whether a provider exception leaves the outcome unknown (I1, ruling R3): <see cref="ProviderFailureKind.Unknown"/>; any
    /// <see cref="OperationCanceledException"/> (the call never gets a cancellable token, so this is an HTTP timeout or the like); a
    /// <see cref="TimeoutException"/>; an <see cref="IOException"/> (including <see cref="HttpIOException"/>: the connection broke while
    /// writing the request or reading the response, fix round 2, N2); an <see cref="HttpRequestException"/> unless it failed before anything
    /// was sent (name resolution, connecting, TLS, proxy tunnel). When in doubt, unknown.
    /// </summary>
    public static bool IsUnknownOutcome(Exception e) => e switch
    {
        ProviderSendException p => p.Kind == ProviderFailureKind.Unknown,
        OperationCanceledException or TimeoutException or IOException => true,
        HttpRequestException h => h.HttpRequestError is not (HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError),
        _ => false,
    };
}
