using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Testing.Api;

/// <summary>
/// The API on a real Kestrel listener (localhost, a random port, TLS with a throwaway self-signed certificate, HTTP/1.1 and HTTP/2 with
/// ALPN, as production serves browsers), and WebSocket clients that choose the HTTP version of the handshake: HTTP/1.1 (Upgrade, 101) or
/// HTTP/2 (extended CONNECT, RFC 8441, 200). TestServer's WebSocket client never speaks HTTP/2, so only this exercises what a browser does
/// against the production build. The certificate is accepted by these clients only.
/// </summary>
public static class KestrelHubs
{
    private static readonly Lazy<X509Certificate2> Certificate = new(CreateCertificate);

    /// <summary>Starts <paramref name="api"/> on Kestrel (call before anything else uses it) and returns its https base address.</summary>
    public static Uri Start(ApiFactory api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = HttpProtocols.Http1AndHttp2;
            listen.UseHttps(Certificate.Value);
        }));
        api.StartServer();
        var address = api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        // Kestrel reports 127.0.0.1; the cookies and the same-origin check use the host name the clients use.
        return new UriBuilder(address) { Host = "localhost" }.Uri;
    }

    private static SocketsHttpHandler Handler(CookieContainer? cookies) => new()
    {
        UseCookies = cookies is not null,
        CookieContainer = cookies ?? new CookieContainer(),
        AllowAutoRedirect = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            // The throwaway test certificate, and nothing else.
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null && certificate.GetCertHashString() == Certificate.Value.GetCertHashString(),
        },
    };

    /// <summary>An HTTP/1.1-or-2 client on <paramref name="baseAddress"/> with this cookie container (for signing in).</summary>
    public static HttpClient NewClient(Uri baseAddress, CookieContainer cookies) => new(Handler(cookies)) { BaseAddress = baseAddress };

    /// <summary>The outcome of a raw WebSocket handshake: the status code, and the open socket when it was accepted.</summary>
    public sealed record Handshake(HttpStatusCode Status, WebSocket? Socket, IReadOnlyDictionary<string, IEnumerable<string>>? Headers) : IDisposable
    {
        public bool Accepted => Socket is { State: WebSocketState.Open };

        public void Dispose() => Socket?.Dispose();
    }

    /// <summary>Pass as the origin of <see cref="HandshakeAsync"/> to send no Origin header at all.</summary>
    public const string NoOrigin = "";

    /// <summary>
    /// A WebSocket handshake to <paramref name="path"/> over <paramref name="version"/> (1.1 or 2.0, exactly), with the cookies. The
    /// origin is the page's own unless given; <see cref="NoOrigin"/> sends none.
    /// </summary>
    public static async Task<Handshake> HandshakeAsync(
        Uri baseAddress, string path, Version version, CookieContainer? cookies, string? origin = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        var socket = Socket(baseAddress, version, cookies, origin ?? Origin(baseAddress), headers);
        using var invoker = new HttpMessageInvoker(Handler(null));
        try
        {
            await socket.ConnectAsync(WebSocketUri(baseAddress, path), invoker, ct);
            return new Handshake(socket.HttpStatusCode, socket, socket.HttpResponseHeaders);
        }
        catch (WebSocketException)
        {
            var refused = new Handshake(socket.HttpStatusCode, null, socket.HttpResponseHeaders);
            socket.Dispose();
            return refused;
        }
    }

    /// <summary>A started SignalR connection to <paramref name="path"/> whose WebSocket handshake uses <paramref name="version"/>.</summary>
    public static async Task<Listener> ConnectAsync(Uri baseAddress, string path, Version version, CookieContainer cookies)
    {
        var invoker = new HttpMessageInvoker(Handler(null));
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(baseAddress, path), HttpTransportType.WebSockets, o =>
            {
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (_, ct) =>
                {
                    var socket = Socket(baseAddress, version, cookies, Origin(baseAddress), null);
                    await socket.ConnectAsync(WebSocketUri(baseAddress, path), invoker, ct);
                    return socket;
                };
            })
            .Build();
        connection.Closed += _ =>
        {
            invoker.Dispose();
            return Task.CompletedTask;
        };
        var listener = new Listener(connection);
        await connection.StartAsync();
        return listener;
    }

    /// <summary>
    /// A raw HTTP/1.1 request written on the TLS connection as is (HttpClient rewrites a CONNECT to authority form): the status line and
    /// the body of the answer. The connection is closed after the answer.
    /// </summary>
    public static async Task<(int Status, string Body)> RawHttp11Async(Uri baseAddress, string method, string path, CookieContainer? cookies, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(baseAddress.Host, baseAddress.Port, ct);
        await using var tls = new SslStream(tcp.GetStream(), false);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = baseAddress.Host,
            ApplicationProtocols = [SslApplicationProtocol.Http11],
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null && certificate.GetCertHashString() == Certificate.Value.GetCertHashString(),
        }, ct);
        var cookie = cookies?.GetCookieHeader(baseAddress) is { Length: > 0 } c ? $"Cookie: {c}\r\n" : "";
        var request = $"{method} {path} HTTP/1.1\r\nHost: {baseAddress.Authority}\r\nOrigin: {Origin(baseAddress)}\r\n{cookie}Content-Length: 0\r\nConnection: close\r\n\r\n";
        await tls.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request), ct);
        await tls.FlushAsync(ct);
        using var reader = new StreamReader(tls, System.Text.Encoding.UTF8);
        var answer = await reader.ReadToEndAsync(ct);
        var status = int.Parse(answer.Split(' ', 3)[1], System.Globalization.CultureInfo.InvariantCulture);
        var body = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) is var at and >= 0 ? answer[(at + 4)..] : "";
        return (status, body);
    }

    /// <summary>The page's own origin (what a browser sends from the production build).</summary>
    public static string Origin(Uri baseAddress) => baseAddress.GetLeftPart(UriPartial.Authority);

    private static Uri WebSocketUri(Uri baseAddress, string path) => new UriBuilder(new Uri(baseAddress, path)) { Scheme = "wss" }.Uri;

    private static ClientWebSocket Socket(Uri baseAddress, Version version, CookieContainer? cookies, string? origin, IReadOnlyDictionary<string, string>? headers)
    {
        var socket = new ClientWebSocket();
        socket.Options.HttpVersion = version;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        socket.Options.CollectHttpResponseDetails = true;
        if (cookies?.GetCookieHeader(baseAddress) is { Length: > 0 } cookie)
            socket.Options.SetRequestHeader("Cookie", cookie);
        if (!string.IsNullOrEmpty(origin))
            socket.Options.SetRequestHeader("Origin", origin);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            socket.Options.SetRequestHeader(name, value);
        return socket;
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }
}
