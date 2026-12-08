using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace DealerPlatform.Testing.Api.FakeProviders;

/// <summary>
/// A fake SendGrid v3 API (Plan 4 Task 11): an <see cref="HttpMessageHandler"/> that records every request (method, URL, Authorization,
/// <c>on-behalf-of</c> and the body) and answers from <see cref="Respond"/>: by default 202 with an <c>X-Message-Id</c> for
/// <c>POST /v3/mail/send</c> and 204 for anything else (suppression DELETEs). No live calls. <see cref="Factory"/> hands it to the adapter as
/// its <see cref="IHttpClientFactory"/>. Every key here is obviously fake (the repo is public): never an <c>SG.</c> string. The signed event
/// webhook's ECDSA key pair is generated per test (<see cref="NewEventKey"/>), never stored.
/// </summary>
public sealed class FakeSendGrid : HttpMessageHandler
{
    public const string Subuser = "fake-subuser-0001";

    /// <summary>One request as SendGrid would have seen it.</summary>
    public sealed record Seen(HttpMethod Method, Uri Uri, string? Authorization, string? OnBehalfOf, string Body);

    public ConcurrentQueue<Seen> Requests { get; } = new();

    /// <summary>The answer to a request; may throw to simulate a transport failure.</summary>
    public Func<Seen, HttpResponseMessage> Respond { get; set; } = seen => seen.Method == HttpMethod.Post
        ? Accepted("fakeXMessageId0000000001")
        : new HttpResponseMessage(HttpStatusCode.NoContent);

    public IHttpClientFactory Factory => new ClientFactory(this);

    /// <summary>
    /// Plan 4 Task 13: when set, provisioning requests (subusers, API keys, domain authentication, event webhook settings) are answered by this
    /// stateful fake; sends and suppression calls still go to <see cref="Respond"/>.
    /// </summary>
    public FakeSendGridProvisioning? Provisioning { get; set; }

    /// <summary>SendGrid's answer to an accepted send: 202, empty body, the message id in <c>X-Message-Id</c>.</summary>
    public static HttpResponseMessage Accepted(string? messageId)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new ByteArrayContent([]) };
        if (messageId is not null)
            response.Headers.TryAddWithoutValidation("X-Message-Id", messageId);
        return response;
    }

    /// <summary>SendGrid's error body (e.g. 400 for a bad address); the text is fake and must never reach a log or a code.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status) =>
        new(status) { Content = new StringContent("""{"errors":[{"message":"(fake error text)","field":"from.email","help":null}]}""", Encoding.UTF8, "application/json") };

    /// <summary>A fresh P-256 key pair for the signed event webhook: the private key (to sign) and the public key as SendGrid shows it (base64 DER SPKI).</summary>
    public static (ECDsa Key, string PublicKeyBase64) NewEventKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>SendGrid's event webhook signature: base64 DER ECDSA-SHA256 over the timestamp's UTF-8 bytes followed by the raw body.</summary>
    public static string Sign(ECDsa key, string timestamp, byte[] body)
    {
        var data = Encoding.UTF8.GetBytes(timestamp).Concat(body).ToArray();
        return Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    /// <summary>A Unix-seconds timestamp header value.</summary>
    public static string Timestamp(DateTimeOffset at) => at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var onBehalfOf = request.Headers.TryGetValues("on-behalf-of", out var values) ? string.Join(",", values) : null;
        var seen = new Seen(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), onBehalfOf, body);
        Requests.Enqueue(seen);
        if (Provisioning?.TryHandle(seen) is { } provisioned)
            return provisioned;
        return Respond(seen);
    }

    private sealed class ClientFactory(FakeSendGrid handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
