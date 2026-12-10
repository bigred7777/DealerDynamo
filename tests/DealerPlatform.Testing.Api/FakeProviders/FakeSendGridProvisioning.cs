using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DealerPlatform.Testing.Api.FakeProviders;

/// <summary>
/// A stateful fake of SendGrid's provisioning APIs (Plan 4 Task 13), plugged into <see cref="FakeSendGrid.Provisioning"/>: subusers, their API
/// keys (<c>on-behalf-of</c>), domain authentication (create, list, validate) and the signed event webhook settings. Bodies follow the shape of
/// SendGrid's documented v3 resources. Requests are authenticated like SendGrid: the bearer parent key (401 otherwise), and a subuser-scoped
/// call names an existing subuser in <c>on-behalf-of</c>. Domain validation passes when every CNAME is published, in <see cref="Zone"/> (the
/// platform zone) or in <see cref="ExternalDns"/> (a dealer's own DNS). Every key and host is obviously fake (never an <c>SG.</c> string; hosts
/// under <c>.example</c>). Tests change provider-side state through the public members and inject failures with <see cref="Intercept"/>
/// (answer instead of the fake) or <see cref="FailAfterApply"/> (the fake applies the request, then the call fails: an outcome the client cannot
/// know). Error bodies carry fake free text that must never reach a log, a step error or a response.
/// <para>
/// Plan 5 Task 9: a dealer's own account (<see cref="AddDealerAccount"/>) is reached with its own key and never <c>on-behalf-of</c> (401): its
/// domain authentications (kept under <see cref="DealerAccount.DomainScope"/>) and its event webhooks through SendGrid's multiple Event Webhooks
/// API (<c>GET /v3/user/webhooks/event/settings/all</c> with <c>max_allowed</c>, <c>POST /v3/user/webhooks/event/settings</c>, <c>GET</c>/<c>PATCH
/// .../settings/{id}</c> and <c>.../settings/signed/{id}</c>), each operation checked against the key's scopes (403 without). Subusers and API
/// keys are refused (403) for a dealer key. Fix round 1: <c>/v3/scopes</c> reports only names on SendGrid's published API-key list; adding a
/// webhook and deleting a global unsubscribe are governed by <see cref="DealerAccount.AllowWebhookCreate"/> and
/// <see cref="DealerAccount.AllowGlobalSuppressionDelete"/>.
/// </para>
/// </summary>
public sealed class FakeSendGridProvisioning
{
    public const string ParentKey = ApiFactory.SendGridParentApiKey;

    public sealed class Subuser
    {
        public string Username { get; init; } = "";
        public string Email { get; init; } = "";
        public IReadOnlyList<string> Ips { get; init; } = [];
    }

    public sealed class ApiKey
    {
        public string Id { get; init; } = "";
        public string Subuser { get; init; } = "";
        public string Name { get; init; } = "";
        public IReadOnlyList<string> Scopes { get; init; } = [];
        public string Secret { get; init; } = "";
    }

    public sealed class Domain
    {
        public long Id { get; init; }
        public string Subuser { get; init; } = "";
        public string Name { get; init; } = "";
        public List<(string Key, string Host, string Type, string Data)> Records { get; } = [];

        /// <summary>Overrides the published-records check when set.</summary>
        public bool? ForceValid { get; set; }
    }

    public sealed class Webhook
    {
        public string? Url { get; set; }
        public bool Enabled { get; set; }
        public Dictionary<string, bool> Events { get; } = new(StringComparer.Ordinal);
        public bool Signed { get; set; }
        public ECDsa? Key { get; set; }
        public string? PublicKey { get; set; }
    }

    /// <summary>
    /// Plan 5 Task 7: a dealer's own SendGrid account, reached with one of its API keys: <c>GET /v3/scopes</c> lists the key's scopes and
    /// <c>GET /v3/user/username</c> (scope <c>user.username.read</c>) names the account.
    /// </summary>
    public sealed class DealerAccount
    {
        public string Key { get; init; } = "";
        public long UserId { get; init; }
        public string Username { get; init; } = "";
        public List<string> Scopes { get; init; } = [];

        /// <summary>
        /// Plan 5 Task 9: the account's event webhooks (SendGrid's multiple Event Webhooks API, <c>/v3/user/webhooks/event/settings[/{id}]</c>,
        /// <c>/settings/all</c>, <c>/settings/signed/{id}</c>), oldest first. Lock the account to read or change it from a test.
        /// </summary>
        public List<DealerWebhook> EventWebhooks { get; } = [];

        /// <summary>The <c>max_allowed</c> SendGrid reports for the account's plan (1: a single event webhook).</summary>
        public int MaxWebhooks { get; set; } = 5;

        /// <summary>
        /// Fix round 1: whether the account's key may add an event webhook (<c>POST /v3/user/webhooks/event/settings</c>). No published API-key
        /// scope governs it, so it is a switch of its own: allowed by default; false answers 403.
        /// </summary>
        public bool AllowWebhookCreate { get; set; } = true;

        /// <summary>
        /// Fix round 1: whether the account's key may delete a global unsubscribe (<c>DELETE /v3/asm/suppressions/global/{email}</c>); no
        /// published API-key scope covers it. Allowed by default; false answers 403.
        /// </summary>
        public bool AllowGlobalSuppressionDelete { get; set; } = true;

        /// <summary>The account scope its domain authentications are kept under (<see cref="Domain.Subuser"/>).</summary>
        public string DomainScope => "dealer:" + UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Plan 5 Task 9: one event webhook of a dealer's account.</summary>
    public sealed class DealerWebhook
    {
        public string Id { get; init; } = "";
        public string? Url { get; set; }
        public bool Enabled { get; set; }
        public string? FriendlyName { get; set; }
        public Dictionary<string, bool> Events { get; } = new(StringComparer.Ordinal);
        public bool Signed { get; set; }
        public ECDsa? Key { get; set; }
        public string? PublicKey { get; set; }

        /// <summary>SendGrid generates a new signing key pair for the webhook (as when signing is turned off and on again).</summary>
        public void RotateKey()
        {
            var (key, publicKey) = FakeSendGrid.NewEventKey();
            Key = key;
            PublicKey = publicKey;
        }
    }

    /// <summary>
    /// The scopes a dealer-owned key carries by default: the eight the platform requires (Plan 5 Task 7 and 9), plus one other a real key can
    /// carry. Fix round 1: only names from SendGrid's published API-key permission list, so <c>GET /v3/scopes</c> never reports a name an
    /// API key cannot have (webhook create and global unsubscribe delete are switches on the account instead).
    /// </summary>
    public static readonly IReadOnlyList<string> DealerKeyScopes =
    [
        "mail.send", "user.webhooks.event.settings.update", "whitelabel.read", "user.username.read", "user.webhooks.event.settings.read",
        "whitelabel.create", "whitelabel.update", "suppression.bounces.delete", "user.webhooks.event.test.read",
    ];

    /// <summary>Names that are not on SendGrid's published API-key permission list: the fake never reports them from <c>/v3/scopes</c>.</summary>
    public static readonly IReadOnlySet<string> UndocumentedApiKeyScopes =
        new HashSet<string>(StringComparer.Ordinal) { "user.webhooks.event.settings.create", "asm.suppressions.global.delete" };

    /// <summary>Plan 5 Task 9: an event webhook the dealer already has in its account (another system's, unless the URL says otherwise).</summary>
    public DealerWebhook AddDealerWebhook(DealerAccount account, string? url, bool enabled = true, bool signed = false)
    {
        var hook = new DealerWebhook { Id = NewWebhookId(), Url = url, Enabled = enabled, FriendlyName = "Dealer's own" };
        hook.Events["delivered"] = true;
        if (signed)
        {
            hook.Signed = true;
            hook.RotateKey();
        }
        lock (account)
            account.EventWebhooks.Add(hook);
        return hook;
    }

    private string NewWebhookId() => "fake-webhook-" + Interlocked.Increment(ref _next).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Dealer accounts by API key.</summary>
    public ConcurrentDictionary<string, DealerAccount> DealerAccounts { get; } = new(StringComparer.Ordinal);

    /// <summary>A dealer account reached with <paramref name="key"/> (obviously fake), with <paramref name="scopes"/> (default <see cref="DealerKeyScopes"/>).</summary>
    public DealerAccount AddDealerAccount(string key, long userId, IEnumerable<string>? scopes = null)
    {
        var account = new DealerAccount { Key = key, UserId = userId, Username = "fake-dealer-" + userId, Scopes = (scopes ?? DealerKeyScopes).ToList() };
        DealerAccounts[key] = account;
        return account;
    }

    public ConcurrentDictionary<string, Subuser> Subusers { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, ApiKey> ApiKeys { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<long, Domain> Domains { get; } = new();
    public ConcurrentDictionary<string, Webhook> Webhooks { get; } = new(StringComparer.Ordinal);

    /// <summary>The platform zone the validation reads (the provisioning writes it).</summary>
    public FakeDnsZone? Zone { get; set; }

    /// <summary>Records published outside the platform zone (a dealer's own DNS): host → target.</summary>
    public ConcurrentDictionary<string, string> ExternalDns { get; } = new(StringComparer.Ordinal);

    /// <summary>Overrides the records a new domain authentication gets (domain, n) → records; null: SendGrid's usual three CNAMEs.</summary>
    public Func<string, long, List<(string Key, string Host, string Type, string Data)>>? RecordsFor { get; set; }

    /// <summary>Answers a request instead of the fake (null: the fake handles it).</summary>
    public Func<FakeSendGrid.Seen, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>After the fake applied a request, an exception to throw instead of answering (null: answer).</summary>
    public Func<FakeSendGrid.Seen, Exception?>? FailAfterApply { get; set; }

    private long _next = 1000;

    public IEnumerable<ApiKey> KeysOf(string subuser) => ApiKeys.Values.Where(k => k.Subuser == subuser);

    /// <summary>SendGrid generates a new signing key pair for the subuser (as it does when signing is turned off and on again).</summary>
    public void RotateEventKey(string subuser)
    {
        var hook = Webhooks.GetOrAdd(subuser, _ => new Webhook());
        var (key, publicKey) = FakeSendGrid.NewEventKey();
        hook.Key = key;
        hook.PublicKey = publicKey;
    }

    /// <summary>The fake's answer to a provisioning request, or null for anything else (mail sends, suppression calls).</summary>
    public HttpResponseMessage? TryHandle(FakeSendGrid.Seen seen)
    {
        var path = seen.Uri.AbsolutePath;
        if (path is "/v3/scopes" or "/v3/user/username")
            return Intercept?.Invoke(seen) ?? Identity(seen, path);
        // Fix round 1: a dealer key's suppression DELETEs (a platform subuser's still go to FakeSendGrid.Respond).
        if (seen.Method == HttpMethod.Delete && seen.Authorization is { } auth && auth.StartsWith("Bearer ", StringComparison.Ordinal)
            && DealerAccounts.TryGetValue(auth[7..], out var owner)
            && (path.StartsWith("/v3/asm/suppressions/global/", StringComparison.Ordinal) || path.StartsWith("/v3/suppression/bounces/", StringComparison.Ordinal)))
        {
            if (Intercept?.Invoke(seen) is { } interceptedDelete)
                return interceptedDelete;
            if (seen.OnBehalfOf is not null)
                return Error(HttpStatusCode.Unauthorized);
            var allowed = path.StartsWith("/v3/asm/", StringComparison.Ordinal) ? owner.AllowGlobalSuppressionDelete : owner.Scopes.Contains("suppression.bounces.delete");
            return allowed ? new HttpResponseMessage(HttpStatusCode.NoContent) : Error(HttpStatusCode.Forbidden);
        }
        if (!(path.StartsWith("/v3/subusers", StringComparison.Ordinal) || path.StartsWith("/v3/api_keys", StringComparison.Ordinal)
              || path.StartsWith("/v3/whitelabel/domains", StringComparison.Ordinal) || path.StartsWith("/v3/user/webhooks/event/settings", StringComparison.Ordinal)))
            return null;
        if (Intercept?.Invoke(seen) is { } intercepted)
            return intercepted;
        // Plan 5 Task 9: a dealer's own key works in the dealer's own account (never on-behalf-of anyone).
        if (seen.Authorization is { } bearer && bearer.StartsWith("Bearer ", StringComparison.Ordinal) && DealerAccounts.TryGetValue(bearer[7..], out var dealer))
        {
            var answer = Dealer(seen, dealer);
            if (FailAfterApply?.Invoke(seen) is { } dealerFailure)
                throw dealerFailure;
            return answer;
        }
        if (seen.Authorization != "Bearer " + ParentKey)
            return Error(HttpStatusCode.Unauthorized);
        var obo = seen.OnBehalfOf;
        if (obo is not null && !Subusers.ContainsKey(obo))
            return Error(HttpStatusCode.Unauthorized);
        var query = System.Web.HttpUtility.ParseQueryString(seen.Uri.Query);
        var body = seen.Body.Length > 0 ? JsonNode.Parse(seen.Body) as JsonObject : null;
        var get = seen.Method == HttpMethod.Get;
        var post = seen.Method == HttpMethod.Post;
        Match m;
        HttpResponseMessage response;

        if (path == "/v3/subusers")
        {
            if (get)
                response = Json(HttpStatusCode.OK, new JsonArray(Subusers.Values.Where(u => query["username"] is not { } n || u.Username == n)
                    .Select(u => (JsonNode)new JsonObject { ["id"] = 1, ["username"] = u.Username, ["email"] = u.Email, ["disabled"] = false }).ToArray()));
            else if (post)
            {
                var username = (string)body!["username"]!;
                if (Subusers.ContainsKey(username))
                    return Error(HttpStatusCode.BadRequest);
                var ips = body["ips"]!.AsArray().Select(i => (string)i!).ToList();
                if (ips.Count == 0 || string.IsNullOrEmpty((string?)body["password"]) || string.IsNullOrEmpty((string?)body["email"]))
                    return Error(HttpStatusCode.BadRequest);
                Subusers[username] = new Subuser { Username = username, Email = (string)body["email"]!, Ips = ips };
                response = Json(HttpStatusCode.Created, new JsonObject
                {
                    ["username"] = username, ["user_id"] = Interlocked.Increment(ref _next), ["email"] = (string)body["email"]!,
                    ["signup_session_token"] = "", ["authorization_token"] = "", ["credit_allocation"] = new JsonObject { ["type"] = "unlimited" },
                });
            }
            else
                return Error(HttpStatusCode.MethodNotAllowed);
        }
        else if (path == "/v3/api_keys")
        {
            if (obo is null)
                return Error(HttpStatusCode.BadRequest);
            if (get)
                response = Json(HttpStatusCode.OK, new JsonObject
                {
                    ["result"] = new JsonArray(KeysOf(obo).Select(k => (JsonNode)new JsonObject { ["api_key_id"] = k.Id, ["name"] = k.Name }).ToArray()),
                });
            else if (post)
            {
                var id = "fakeKeyId" + Interlocked.Increment(ref _next);
                var key = new ApiKey
                {
                    Id = id, Subuser = obo, Name = (string)body!["name"]!, Scopes = body["scopes"]!.AsArray().Select(s => (string)s!).ToList(),
                    Secret = "fake-sendgrid-subuser-key-" + id,
                };
                ApiKeys[id] = key;
                response = Json(HttpStatusCode.Created, new JsonObject
                {
                    ["api_key"] = key.Secret, ["api_key_id"] = id, ["name"] = key.Name, ["scopes"] = new JsonArray(key.Scopes.Select(s => (JsonNode)s).ToArray()),
                });
            }
            else
                return Error(HttpStatusCode.MethodNotAllowed);
        }
        else if ((m = Regex.Match(path, "^/v3/api_keys/([^/]+)$")).Success && seen.Method == HttpMethod.Delete)
        {
            var id = Uri.UnescapeDataString(m.Groups[1].Value);
            if (!ApiKeys.TryGetValue(id, out var key) || key.Subuser != obo)
                return Error(HttpStatusCode.NotFound);
            ApiKeys.TryRemove(id, out _);
            response = new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        else if (path == "/v3/whitelabel/domains")
        {
            if (obo is null)
                return Error(HttpStatusCode.BadRequest);
            if (get)
                response = Json(HttpStatusCode.OK, new JsonArray(Domains.Values.Where(d => d.Subuser == obo && (query["domain"] is not { } n || d.Name == n))
                    .Select(d => (JsonNode)DomainJson(d)).ToArray()));
            else if (post)
            {
                var name = (string)body!["domain"]!;
                if (body["automatic_security"]?.GetValue<bool>() != true)
                    return Error(HttpStatusCode.BadRequest);
                var id = Interlocked.Increment(ref _next);
                var domain = new Domain { Id = id, Subuser = obo, Name = name };
                domain.Records.AddRange(RecordsFor?.Invoke(name, id) ??
                [
                    ("mail_cname", $"em{id}.{name}", "cname", $"u{id}.wl.sendgrid.example"),
                    ("dkim1", $"s1._domainkey.{name}", "cname", $"s1.domainkey.u{id}.wl.sendgrid.example"),
                    ("dkim2", $"s2._domainkey.{name}", "cname", $"s2.domainkey.u{id}.wl.sendgrid.example"),
                ]);
                Domains[id] = domain;
                response = Json(HttpStatusCode.Created, DomainJson(domain));
            }
            else
                return Error(HttpStatusCode.MethodNotAllowed);
        }
        else if ((m = Regex.Match(path, "^/v3/whitelabel/domains/([0-9]+)/validate$")).Success && post)
        {
            if (!Domains.TryGetValue(long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), out var domain) || domain.Subuser != obo)
                return Error(HttpStatusCode.NotFound);
            var results = new JsonObject();
            foreach (var r in domain.Records)
                results[r.Key] = new JsonObject { ["valid"] = Published(r.Host, r.Data), ["reason"] = Published(r.Host, r.Data) ? null : "(fake reason text)" };
            response = Json(HttpStatusCode.OK, new JsonObject { ["id"] = domain.Id, ["valid"] = IsValid(domain), ["validation_results"] = results });
        }
        else if (path == "/v3/user/webhooks/event/settings/signed")
        {
            if (obo is null)
                return Error(HttpStatusCode.BadRequest);
            var hook = Webhooks.GetOrAdd(obo, _ => new Webhook());
            if (seen.Method == HttpMethod.Patch)
            {
                hook.Signed = body!["enabled"]!.GetValue<bool>();
                if (hook.Signed && hook.PublicKey is null)
                    RotateEventKey(obo);
            }
            else if (!get)
                return Error(HttpStatusCode.MethodNotAllowed);
            response = Json(HttpStatusCode.OK, new JsonObject { ["public_key"] = hook.Signed ? hook.PublicKey : "" });
        }
        else if (path == "/v3/user/webhooks/event/settings")
        {
            if (obo is null)
                return Error(HttpStatusCode.BadRequest);
            var hook = Webhooks.GetOrAdd(obo, _ => new Webhook());
            if (seen.Method == HttpMethod.Patch)
            {
                foreach (var (name, value) in body!)
                {
                    if (name == "url")
                        hook.Url = (string?)value;
                    else if (name == "enabled")
                        hook.Enabled = value!.GetValue<bool>();
                    else
                        hook.Events[name] = value!.GetValue<bool>();
                }
            }
            else if (!get)
                return Error(HttpStatusCode.MethodNotAllowed);
            var settings = new JsonObject { ["enabled"] = hook.Enabled, ["url"] = hook.Url };
            foreach (var (name, on) in hook.Events)
                settings[name] = on;
            response = Json(HttpStatusCode.OK, settings);
        }
        else
            return Error(HttpStatusCode.NotFound);

        if (FailAfterApply?.Invoke(seen) is { } failure)
            throw failure;
        return response;
    }

    /// <summary>
    /// Plan 5 Task 9: a request with a dealer account's key. Each operation needs its scope (403 otherwise): domain authentication
    /// (<c>whitelabel.read</c>, <c>.create</c>, <c>.update</c> for validate) and the event webhooks (<c>user.webhooks.event.settings.read</c>,
    /// <c>.create</c>, <c>.update</c>, signing included). Subusers and API keys are refused (403): a dealer key never manages them here, and
    /// <c>on-behalf-of</c> is refused (401): the account has no subusers of ours.
    /// </summary>
    private HttpResponseMessage Dealer(FakeSendGrid.Seen seen, DealerAccount account)
    {
        if (seen.OnBehalfOf is not null)
            return Error(HttpStatusCode.Unauthorized);
        var path = seen.Uri.AbsolutePath;
        if (path.StartsWith("/v3/subusers", StringComparison.Ordinal) || path.StartsWith("/v3/api_keys", StringComparison.Ordinal))
            return Error(HttpStatusCode.Forbidden);
        var query = System.Web.HttpUtility.ParseQueryString(seen.Uri.Query);
        var body = seen.Body.Length > 0 ? JsonNode.Parse(seen.Body) as JsonObject : null;
        var get = seen.Method == HttpMethod.Get;
        var post = seen.Method == HttpMethod.Post;
        var patch = seen.Method == HttpMethod.Patch;
        bool Has(string scope) => account.Scopes.Contains(scope);
        var scope = account.DomainScope;
        Match m;

        if (path == "/v3/whitelabel/domains")
        {
            if (get)
                return Has("whitelabel.read")
                    ? Json(HttpStatusCode.OK, new JsonArray(Domains.Values.Where(d => d.Subuser == scope && (query["domain"] is not { } n || d.Name == n))
                        .Select(d => (JsonNode)DomainJson(d)).ToArray()))
                    : Error(HttpStatusCode.Forbidden);
            if (!post)
                return Error(HttpStatusCode.MethodNotAllowed);
            if (!Has("whitelabel.create"))
                return Error(HttpStatusCode.Forbidden);
            var name = (string)body!["domain"]!;
            if (body["automatic_security"]?.GetValue<bool>() != true)
                return Error(HttpStatusCode.BadRequest);
            var id = Interlocked.Increment(ref _next);
            var domain = new Domain { Id = id, Subuser = scope, Name = name };
            domain.Records.AddRange(RecordsFor?.Invoke(name, id) ??
            [
                ("mail_cname", $"em{id}.{name}", "cname", $"u{id}.wl.sendgrid.example"),
                ("dkim1", $"s1._domainkey.{name}", "cname", $"s1.domainkey.u{id}.wl.sendgrid.example"),
                ("dkim2", $"s2._domainkey.{name}", "cname", $"s2.domainkey.u{id}.wl.sendgrid.example"),
            ]);
            Domains[id] = domain;
            return Json(HttpStatusCode.Created, DomainJson(domain));
        }
        if ((m = Regex.Match(path, "^/v3/whitelabel/domains/([0-9]+)/validate$")).Success && post)
        {
            if (!Has("whitelabel.update"))
                return Error(HttpStatusCode.Forbidden);
            if (!Domains.TryGetValue(long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), out var domain) || domain.Subuser != scope)
                return Error(HttpStatusCode.NotFound);
            var results = new JsonObject();
            foreach (var r in domain.Records)
                results[r.Key] = new JsonObject { ["valid"] = Published(r.Host, r.Data), ["reason"] = Published(r.Host, r.Data) ? null : "(fake reason text)" };
            return Json(HttpStatusCode.OK, new JsonObject { ["id"] = domain.Id, ["valid"] = IsValid(domain), ["validation_results"] = results });
        }

        lock (account)
        {
            if (path == "/v3/user/webhooks/event/settings/all")
            {
                if (!get)
                    return Error(HttpStatusCode.MethodNotAllowed);
                return Has("user.webhooks.event.settings.read")
                    ? Json(HttpStatusCode.OK, new JsonObject
                    {
                        ["max_allowed"] = account.MaxWebhooks,
                        ["webhooks"] = new JsonArray(account.EventWebhooks.Select(w => (JsonNode)WebhookJson(w)).ToArray()),
                    })
                    : Error(HttpStatusCode.Forbidden);
            }
            if (path == "/v3/user/webhooks/event/settings" && post)
            {
                if (!account.AllowWebhookCreate)
                    return Error(HttpStatusCode.Forbidden);
                if (account.EventWebhooks.Count >= account.MaxWebhooks)
                    return Error(HttpStatusCode.BadRequest);
                var hook = new DealerWebhook { Id = NewWebhookId() };
                Apply(hook, body!);
                account.EventWebhooks.Add(hook);
                return Json(HttpStatusCode.Created, WebhookJson(hook));
            }

            // The per-webhook routes; the legacy routes without an id act on the oldest webhook (as SendGrid's do).
            var signed = path.StartsWith("/v3/user/webhooks/event/settings/signed", StringComparison.Ordinal);
            var rest = path[(signed ? "/v3/user/webhooks/event/settings/signed" : "/v3/user/webhooks/event/settings").Length..];
            if (rest.Length > 0 && !rest.StartsWith('/'))
                return Error(HttpStatusCode.NotFound);
            var id = rest.Length > 1 ? Uri.UnescapeDataString(rest[1..]) : null;
            var target = id is null ? account.EventWebhooks.FirstOrDefault() : account.EventWebhooks.FirstOrDefault(w => w.Id == id);
            if (!get && !patch)
                return Error(HttpStatusCode.MethodNotAllowed);
            if (!Has(get ? "user.webhooks.event.settings.read" : "user.webhooks.event.settings.update"))
                return Error(HttpStatusCode.Forbidden);
            if (target is null)
                return Error(HttpStatusCode.NotFound);
            if (signed)
            {
                if (patch)
                {
                    target.Signed = body!["enabled"]!.GetValue<bool>();
                    if (target.Signed && target.PublicKey is null)
                        target.RotateKey();
                }
                return Json(HttpStatusCode.OK, new JsonObject { ["id"] = target.Id, ["public_key"] = target.Signed ? target.PublicKey : "" });
            }
            if (patch)
                Apply(target, body!);
            return Json(HttpStatusCode.OK, WebhookJson(target));
        }
    }

    private static void Apply(DealerWebhook hook, JsonObject body)
    {
        foreach (var (name, value) in body)
        {
            if (name == "url")
                hook.Url = (string?)value;
            else if (name == "enabled")
                hook.Enabled = value!.GetValue<bool>();
            else if (name == "friendly_name")
                hook.FriendlyName = (string?)value;
            else
                hook.Events[name] = value!.GetValue<bool>();
        }
    }

    private static JsonObject WebhookJson(DealerWebhook w)
    {
        var json = new JsonObject { ["id"] = w.Id, ["enabled"] = w.Enabled, ["url"] = w.Url, ["friendly_name"] = w.FriendlyName };
        foreach (var (name, on) in w.Events)
            json[name] = on;
        json["created_date"] = "2026-01-01T00:00:00Z";
        json["updated_date"] = "2026-01-01T00:00:00Z";
        return json;
    }

    /// <summary>Plan 5 Task 7: <c>GET /v3/scopes</c> and <c>GET /v3/user/username</c> for a dealer account's key (401 for any other key).</summary>
    private HttpResponseMessage Identity(FakeSendGrid.Seen seen, string path)
    {
        if (seen.Method != HttpMethod.Get)
            return Error(HttpStatusCode.MethodNotAllowed);
        var key = seen.Authorization is { } a && a.StartsWith("Bearer ", StringComparison.Ordinal) ? a[7..] : null;
        if (key is null || !DealerAccounts.TryGetValue(key, out var account))
            return Error(HttpStatusCode.Unauthorized);
        if (path == "/v3/scopes")
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["scopes"] = new JsonArray(account.Scopes.Where(x => !UndocumentedApiKeyScopes.Contains(x)).Select(x => (JsonNode)x).ToArray()),
            });
        return account.Scopes.Contains("user.username.read")
            ? Json(HttpStatusCode.OK, new JsonObject { ["username"] = account.Username, ["user_id"] = account.UserId })
            : Error(HttpStatusCode.Forbidden);
    }

    private bool Published(string host, string data) =>
        (Zone?.Lookup(host) is { } zoned && zoned == data) || (ExternalDns.TryGetValue(host, out var external) && external == data);

    public bool IsValid(Domain domain) => domain.ForceValid ?? domain.Records.All(r => Published(r.Host, r.Data));

    private JsonObject DomainJson(Domain d)
    {
        var dns = new JsonObject();
        foreach (var r in d.Records)
            dns[r.Key] = new JsonObject { ["valid"] = Published(r.Host, r.Data), ["type"] = r.Type, ["host"] = r.Host, ["data"] = r.Data };
        return new JsonObject
        {
            ["id"] = d.Id, ["user_id"] = 1, ["subdomain"] = "em" + d.Id, ["domain"] = d.Name, ["username"] = d.Subuser, ["ips"] = new JsonArray(),
            ["custom_spf"] = false, ["default"] = false, ["legacy"] = false, ["automatic_security"] = true, ["valid"] = IsValid(d), ["dns"] = dns,
        };
    }

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    /// <summary>SendGrid's error body; the text is fake and must never reach a log, a code or a response.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status) =>
        new(status) { Content = new StringContent("""{"errors":[{"field":null,"message":"(fake error text)"}]}""", Encoding.UTF8, "application/json") };
}
