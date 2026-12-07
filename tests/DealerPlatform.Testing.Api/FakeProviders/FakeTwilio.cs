using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace DealerPlatform.Testing.Api.FakeProviders;

/// <summary>
/// A fake Twilio REST API (Plan 4 Task 9): an <see cref="HttpMessageHandler"/> that records every request (method, URL, Authorization header
/// and form fields) and answers from <see cref="Respond"/>, by default with <see cref="MessageCreated"/>. No live calls. <see cref="Factory"/>
/// hands it to the adapter as its <see cref="IHttpClientFactory"/>. Every SID and credential here is obviously fake (the repo is public):
/// <c>ACtest…</c>, <c>MGtest…</c>, <c>SMtest…</c>; the bodies follow the shape of Twilio's documented Message resource.
/// </summary>
public sealed class FakeTwilio : HttpMessageHandler
{
    public const string AccountSid = "ACtest00000000000000000000000000";
    public const string MessagingServiceSid = "MGtest00000000000000000000000000";

    /// <summary>One request as Twilio would have seen it.</summary>
    public sealed record Seen(HttpMethod Method, Uri Uri, string? Authorization, IReadOnlyDictionary<string, string> Form);

    public ConcurrentQueue<Seen> Requests { get; } = new();

    /// <summary>The answer to a request; may throw to simulate a transport failure.</summary>
    public Func<Seen, HttpResponseMessage> Respond { get; set; } = _ => Json(HttpStatusCode.Created, MessageCreated("SMtest00000000000000000000000001", segments: 1));

    public IHttpClientFactory Factory => new ClientFactory(this);

    /// <summary>
    /// Plan 4 Task 12: when set, provisioning requests (subaccounts, Trust Hub, A2P, messaging services, numbers) are answered by this stateful
    /// fake; message sends still go to <see cref="Respond"/>.
    /// </summary>
    public FakeTwilioProvisioning? Provisioning { get; set; }

    /// <summary>Twilio's 201 for <c>POST Messages.json</c> (a Messaging Service send: accepted, no <c>from</c> yet; <c>num_segments</c> is a string).</summary>
    public static string MessageCreated(string sid, int segments) => $$"""
        {"account_sid":"{{AccountSid}}","api_version":"2010-04-01","body":"(fake)","date_created":"Mon, 06 Jul 2026 16:00:01 +0000",
         "date_sent":null,"date_updated":"Mon, 06 Jul 2026 16:00:01 +0000","direction":"outbound-api","error_code":null,"error_message":null,
         "from":null,"messaging_service_sid":"{{MessagingServiceSid}}","num_media":"0","num_segments":"{{segments}}","price":null,"price_unit":"USD",
         "sid":"{{sid}}","status":"accepted","to":"+15550000000","uri":"/2010-04-01/Accounts/{{AccountSid}}/Messages/{{sid}}.json"}
        """;

    /// <summary>Twilio's error body (e.g. 400 with code 21610).</summary>
    public static string Error(int code, int status) =>
        $$"""{"code":{{code}},"message":"(fake error text)","more_info":"https://www.twilio.com/docs/errors/{{code}}","status":{{status}}}""";

    /// <summary>One entry of a <c>GET Messages.json</c> page.</summary>
    public static string ListItem(string sid, string from, string to, string body, DateTime createdUtc, string direction = "outbound-api") =>
        $$"""
        {"account_sid":"{{AccountSid}}","body":{{System.Text.Json.JsonSerializer.Serialize(body)}},"date_created":"{{createdUtc.ToString("ddd, dd MMM yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}} +0000",
         "date_sent":null,"direction":"{{direction}}","from":{{(from.Length == 0 ? "null" : "\"" + from + "\"")}},"num_segments":"1","sid":"{{sid}}","status":"queued","to":"{{to}}"}
        """;

    /// <summary>A <c>GET Messages.json</c> page.</summary>
    public static string ListPage(IEnumerable<string> items, string? nextPageUri = null) =>
        $$"""{"messages":[{{string.Join(",", items)}}],"page":0,"page_size":100,"next_page_uri":{{(nextPageUri is null ? "null" : "\"" + nextPageUri + "\"")}}}""";

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.Content is not null)
        {
            var text = await request.Content.ReadAsStringAsync(cancellationToken);
            foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var at = pair.IndexOf('=');
                var key = WebUtility.UrlDecode(at < 0 ? pair : pair[..at]);
                form[key] = WebUtility.UrlDecode(at < 0 ? "" : pair[(at + 1)..]);
            }
        }

        var seen = new Seen(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), form);
        Requests.Enqueue(seen);
        if (Provisioning?.TryHandle(seen) is { } provisioned)
            return provisioned;
        return Respond(seen);
    }

    private sealed class ClientFactory(FakeTwilio handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
