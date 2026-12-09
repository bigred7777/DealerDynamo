using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DealerPlatform.Testing.Api.FakeProviders;

/// <summary>
/// A stateful fake of the Twilio provisioning APIs (Plan 4 Task 12), plugged into <see cref="FakeTwilio.Provisioning"/>: subaccounts
/// (api.twilio.com), Trust Hub customer profiles, trust products, end users, supporting documents, entity assignments and evaluations
/// (trusthub.twilio.com), A2P brands, messaging services, campaigns and sender pools (messaging.twilio.com), addresses, available and incoming
/// phone numbers (api.twilio.com). Bodies follow the shape of Twilio's documented resources and list pages; every SID and credential is
/// obviously fake (<c>ACtest…</c>, <c>BUtest…</c>...), the repo is public. Requests are authenticated like Twilio: the parent's SID and token,
/// or a subaccount's SID and its token (401 with code 20003 otherwise). Tests drive provider-side state changes (approval, rejection) through
/// the public dictionaries, and inject failures with <see cref="Intercept"/> (answer instead of the fake) or <see cref="FailAfterApply"/> (the
/// fake applies the request, then the call fails: an outcome the client cannot know). Plan 5 Task 8: a dealer's own account can be seeded
/// with what it already has (<see cref="AddService"/>, <see cref="AddCampaign"/>, <see cref="AddNumber"/>); messaging services and a service's
/// numbers are listed in pages as Twilio pages them (<c>PageSize</c>, <c>Page</c>, <c>meta.next_page_url</c>), and a service's campaign and
/// numbers are visible only to the account that owns the service.
/// </summary>
public sealed class FakeTwilioProvisioning
{
    public const string ParentSid = "ACtestparent000000000000000000000";
    public const string ParentToken = "fake-parent-token-0000";

    public sealed class Obj
    {
        public string Sid { get; init; } = "";
        public string Account { get; init; } = "";
        public string? FriendlyName { get; set; }
        public string? Status { get; set; }
        public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
        public List<string> Multi { get; } = [];
        public string? ErrorCode { get; set; }
    }

    public ConcurrentDictionary<string, Obj> Accounts { get; } = new();
    public ConcurrentDictionary<string, Obj> CustomerProfiles { get; } = new();
    public ConcurrentDictionary<string, Obj> TrustProducts { get; } = new();
    public ConcurrentDictionary<string, Obj> EndUsers { get; } = new();
    public ConcurrentDictionary<string, Obj> SupportingDocuments { get; } = new();
    public ConcurrentDictionary<string, List<string>> Assignments { get; } = new();
    public ConcurrentDictionary<string, Obj> Addresses { get; } = new();
    public ConcurrentDictionary<string, Obj> Brands { get; } = new();
    public ConcurrentDictionary<string, Obj> Services { get; } = new();
    public ConcurrentDictionary<string, Obj> Campaigns { get; } = new();
    public ConcurrentDictionary<string, Obj> Numbers { get; } = new();
    public ConcurrentDictionary<string, HashSet<string>> Pools { get; } = new();

    /// <summary>
    /// Plan 5 Task 7: API keys (SID → the account they belong to and their secret), Standard keys: a request made with an API key SID and secret
    /// is authenticated as that key's account, for that account's own sub-resources only; the Accounts and Keys resources answer 401 (20003).
    /// SIDs and secrets are obviously fake (<c>fake-api-key-…</c>).
    /// </summary>
    public ConcurrentDictionary<string, (string Account, string Secret)> ApiKeys { get; } = new();

    /// <summary>What an evaluation answers (<c>compliant</c> or <c>noncompliant</c>).</summary>
    public string EvaluationStatus { get; set; } = "compliant";

    /// <summary>Answers a request instead of the fake (null: the fake handles it).</summary>
    public Func<FakeTwilio.Seen, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>After the fake applied a request, an exception to throw instead of answering (null: answer).</summary>
    public Func<FakeTwilio.Seen, Exception?>? FailAfterApply { get; set; }

    /// <summary>Numbers offered by AvailablePhoneNumbers, in order (each offered once bought: removed).</summary>
    public List<string> Available { get; } = [];

    private int _next;

    private string NewSid(string prefix) => prefix + "test" + Interlocked.Increment(ref _next).ToString("D28", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A subaccount the parent already has (e.g. created by an earlier, lost call).</summary>
    public Obj AddAccount(string friendlyName)
    {
        var account = new Obj { Sid = NewSid("AC"), Account = ParentSid, FriendlyName = friendlyName, Status = "active" };
        account.Fields["auth_token"] = "fake-sub-token-" + account.Sid[^6..];
        Accounts[account.Sid] = account;
        return account;
    }

    public IEnumerable<Obj> AccountsNamed(string name) => Accounts.Values.Where(a => a.FriendlyName == name);

    /// <summary>Plan 5 Task 7: a new API key of <paramref name="accountSid"/>: its SID and secret (both obviously fake).</summary>
    public (string Sid, string Secret) AddApiKey(string accountSid)
    {
        var n = Interlocked.Increment(ref _next).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var key = ("fake-api-key-sid-" + n, "fake-api-key-secret-" + n);
        ApiKeys[key.Item1] = (accountSid, key.Item2);
        return key;
    }

    /// <summary>
    /// Plan 5 Task 8: a messaging service a dealer already has in its own account (<paramref name="account"/>), with the webhook URLs it carries
    /// and Twilio's <c>use_inbound_webhook_on_number</c> flag.
    /// </summary>
    public Obj AddService(string account, string friendlyName, string? inboundRequestUrl = null, string? statusCallback = null, bool useInboundWebhookOnNumber = false)
    {
        var service = new Obj { Sid = NewSid("MG"), Account = account, FriendlyName = friendlyName };
        service.Fields["inbound_request_url"] = inboundRequestUrl ?? "";
        service.Fields["status_callback"] = statusCallback ?? "";
        service.Fields[UseInboundWebhookOnNumberField] = useInboundWebhookOnNumber ? "true" : "false";
        Services[service.Sid] = service;
        return service;
    }

    /// <summary>Plan 5 Task 8: the US A2P campaign (Compliance/Usa2p record) of a dealer's service, in <paramref name="status"/> (<c>VERIFIED</c>...).</summary>
    public Obj AddCampaign(string serviceSid, string status)
    {
        var service = Services[serviceSid];
        var campaign = new Obj { Sid = NewSid("QE"), Account = service.Account, Status = status };
        campaign.Fields["service"] = serviceSid;
        campaign.Fields["BrandRegistrationSid"] = NewSid("BN");
        Campaigns[campaign.Sid] = campaign;
        return campaign;
    }

    /// <summary>Plan 5 Task 8: a number the dealer's account owns, in <paramref name="serviceSid"/>'s sender pool when given.</summary>
    public Obj AddNumber(string account, string phone, string? serviceSid = null)
    {
        var number = new Obj { Sid = NewSid("PN"), Account = account, FriendlyName = "(dealer number)" };
        number.Fields["phone_number"] = phone;
        Numbers[number.Sid] = number;
        if (serviceSid is not null)
        {
            var pool = Pools.GetOrAdd(serviceSid, _ => []);
            lock (pool)
                pool.Add(number.Sid);
        }
        return number;
    }

    private const string UseInboundWebhookOnNumberField = "use_inbound_webhook_on_number";

    /// <summary>The fake's answer to a provisioning request, or null for anything else (message sends).</summary>
    public HttpResponseMessage? TryHandle(FakeTwilio.Seen seen)
    {
        var host = seen.Uri.Host;
        if (host is not ("api.twilio.com" or "trusthub.twilio.com" or "messaging.twilio.com"))
            return null;
        var path = seen.Uri.AbsolutePath;
        if (host == "api.twilio.com" && Regex.IsMatch(path, @"^/2010-04-01/Accounts/[^/]+/Messages\.json$"))
            return null;
        if (Intercept?.Invoke(seen) is { } intercepted)
            return intercepted;

        var (user, password) = Basic(seen.Authorization);
        var isParent = user == ParentSid && password == ParentToken;
        var sub = user is not null && Accounts.TryGetValue(user, out var a) && a.Fields["auth_token"] == password ? a : null;
        // Plan 5 Task 7: an API key authenticates as its account.
        var viaApiKey = false;
        if (sub is null && user is not null && ApiKeys.TryGetValue(user, out var apiKey) && apiKey.Secret == password && Accounts.TryGetValue(apiKey.Account, out var keyAccount))
            (sub, viaApiKey) = (keyAccount, true);
        if (!isParent && sub is null)
            return Error(HttpStatusCode.Unauthorized, 20003);
        var account = sub?.Sid ?? ParentSid;
        var query = System.Web.HttpUtility.ParseQueryString(seen.Uri.Query);
        var post = seen.Method == HttpMethod.Post;
        var delete = seen.Method == HttpMethod.Delete;

        HttpResponseMessage response;
        Match m;
        if (host == "api.twilio.com")
        {
            if (path == "/2010-04-01/Accounts.json")
            {
                if (!isParent)
                    return Error(HttpStatusCode.Unauthorized, 20003);
                if (post)
                {
                    var created = AddAccount(seen.Form["FriendlyName"]);
                    response = Json(HttpStatusCode.Created, Account(created));
                }
                else
                    response = List("accounts", Accounts.Values.Where(x => query["FriendlyName"] is not { } f || x.FriendlyName == f).Select(Account));
            }
            else if ((m = Regex.Match(path, @"^/2010-04-01/Accounts/([^/]+)\.json$")).Success)
            {
                // The parent reads any of its subaccounts; an account reads only itself with its token (Plan 5 Task 7). An API key (Standard) may
                // not read the Accounts resource at all: 401 with 20003, as Twilio answers (fix round 1).
                if (!isParent && (viaApiKey || sub!.Sid != m.Groups[1].Value))
                    return Error(HttpStatusCode.Unauthorized, 20003);
                response = Accounts.TryGetValue(m.Groups[1].Value, out var found) ? Json(HttpStatusCode.OK, Account(found)) : Error(HttpStatusCode.NotFound, 20404);
            }
            else if ((m = Regex.Match(path, @"^/2010-04-01/Accounts/([^/]+)/Addresses(?:/([^/]+))?\.json$")).Success)
            {
                if (m.Groups[1].Value != account)
                    return Error(HttpStatusCode.Unauthorized, 20003);
                response = Collection(Addresses, account, m.Groups[2].Success ? m.Groups[2].Value : null, "AD", "addresses", seen, query, post, delete,
                    (o, form) => { foreach (var (k, v) in form) o.Fields[k] = v; }, o => Fields(o));
            }
            else if (viaApiKey && Regex.IsMatch(path, @"^/2010-04-01/Accounts/[^/]+/Keys(?:/[^/]+)?\.json$"))
                // Fix round 1: Standard API keys may not read the Keys resources either.
                return Error(HttpStatusCode.Unauthorized, 20003);
            else if ((m = Regex.Match(path, @"^/2010-04-01/Accounts/([^/]+)/AvailablePhoneNumbers/US/Local\.json$")).Success)
            {
                // Fictional 555 numbers, random so runs sharing one database never collide on the global inbound-address index.
                var offered = Available.Count > 0 ? Available.Take(5).ToList() : ["+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture)];
                response = Json(HttpStatusCode.OK, new Dictionary<string, object?>
                {
                    ["available_phone_numbers"] = offered.Select(p => new Dictionary<string, object?> { ["phone_number"] = p, ["capabilities"] = new { SMS = true } }).ToList(),
                });
            }
            else if ((m = Regex.Match(path, @"^/2010-04-01/Accounts/([^/]+)/IncomingPhoneNumbers\.json$")).Success)
            {
                if (m.Groups[1].Value != account)
                    return Error(HttpStatusCode.Unauthorized, 20003);
                if (post)
                {
                    var number = new Obj { Sid = NewSid("PN"), Account = account, FriendlyName = seen.Form.GetValueOrDefault("FriendlyName") };
                    number.Fields["phone_number"] = seen.Form["PhoneNumber"];
                    Numbers[number.Sid] = number;
                    Available.Remove(seen.Form["PhoneNumber"]);
                    response = Json(HttpStatusCode.Created, Number(number));
                }
                else
                    response = List("incoming_phone_numbers", Numbers.Values.Where(x => x.Account == account && (query["FriendlyName"] is not { } f || x.FriendlyName == f)).Select(Number));
            }
            else
                return Error(HttpStatusCode.NotFound, 20404);
        }
        else if (host == "trusthub.twilio.com")
        {
            if ((m = Regex.Match(path, @"^/v1/(CustomerProfiles|TrustProducts)/([^/]+)/EntityAssignments$")).Success)
            {
                var list = Assignments.GetOrAdd(m.Groups[2].Value, _ => []);
                if (post)
                {
                    var objectSid = seen.Form["ObjectSid"];
                    lock (list)
                        list.Add(objectSid);
                    response = Json(HttpStatusCode.Created, new Dictionary<string, object?> { ["sid"] = NewSid("BV"), ["object_sid"] = objectSid });
                }
                else
                    response = List("results", list.Select(s => new Dictionary<string, object?> { ["sid"] = "BVtest", ["object_sid"] = s }), v1: true);
            }
            else if ((m = Regex.Match(path, @"^/v1/(CustomerProfiles|TrustProducts)/([^/]+)/Evaluations$")).Success)
                response = Json(HttpStatusCode.Created, new Dictionary<string, object?> { ["sid"] = NewSid("EL"), ["status"] = EvaluationStatus, ["results"] = Array.Empty<object>() });
            else if ((m = Regex.Match(path, @"^/v1/(CustomerProfiles|TrustProducts|EndUsers|SupportingDocuments)(?:/([^/]+))?$")).Success)
            {
                var (store, prefix) = m.Groups[1].Value switch
                {
                    "CustomerProfiles" => (CustomerProfiles, "BU"),
                    "TrustProducts" => (TrustProducts, "BU"),
                    "EndUsers" => (EndUsers, "IT"),
                    _ => (SupportingDocuments, "RD"),
                };
                response = Collection(store, account, m.Groups[2].Success ? m.Groups[2].Value : null, prefix, "results", seen, query, post, delete,
                    (o, form) =>
                    {
                        foreach (var (k, v) in form)
                            o.Fields[k] = v;
                        if (form.TryGetValue("Status", out var status))
                            o.Status = status;
                        o.Status ??= prefix == "BU" ? "draft" : null;
                    }, o => Fields(o), v1: true);
            }
            else
                return Error(HttpStatusCode.NotFound, 20404);
        }
        else
        {
            if ((m = Regex.Match(path, @"^/v1/a2p/BrandRegistrations(?:/([^/]+))?$")).Success)
                response = Collection(Brands, account, m.Groups[1].Success ? m.Groups[1].Value : null, "BN", "data", seen, query, post, delete,
                    (o, form) =>
                    {
                        foreach (var (k, v) in form)
                            o.Fields[k] = v;
                        o.Status = "PENDING";
                    }, o => new Dictionary<string, object?>
                    {
                        ["sid"] = o.Sid, ["status"] = o.Status, ["customer_profile_bundle_sid"] = o.Fields.GetValueOrDefault("CustomerProfileBundleSid"),
                        ["a2p_profile_bundle_sid"] = o.Fields.GetValueOrDefault("A2PProfileBundleSid"), ["failure_reason"] = o.ErrorCode is null ? null : "(fake reason with Fake Motors data)",
                        ["errors"] = o.ErrorCode is null ? Array.Empty<object>() : new object[] { new Dictionary<string, object?> { ["code"] = int.Parse(o.ErrorCode, System.Globalization.CultureInfo.InvariantCulture), ["description"] = "(fake text)" } },
                    });
            else if ((m = Regex.Match(path, @"^/v1/Services/([^/]+)/Compliance/Usa2p(?:/([^/]+))?$")).Success)
            {
                var service = m.Groups[1].Value;
                // Plan 5 Task 8: a service of another account is not found (sub-resources are scoped to the caller's account).
                if (!Services.TryGetValue(service, out var owner) || owner.Account != account)
                    return Error(HttpStatusCode.NotFound, 20404);
                response = Collection(Campaigns, account, m.Groups[2].Success ? m.Groups[2].Value : null, "QE", "compliance", seen, query, post, delete,
                    (o, form) =>
                    {
                        o.Fields["service"] = service;
                        foreach (var (k, v) in form)
                            o.Fields[k] = v;
                        o.Status = "IN_PROGRESS";
                    }, o => new Dictionary<string, object?>
                    {
                        ["sid"] = o.Sid, ["campaign_status"] = o.Status, ["messaging_service_sid"] = o.Fields["service"],
                        ["brand_registration_sid"] = o.Fields.GetValueOrDefault("BrandRegistrationSid"),
                        // Plan 4 Task 14: Twilio's documented rate_limits shape, once a test sets the campaign's AT&T MPS (Fields["mps"]).
                        ["rate_limits"] = o.Fields.TryGetValue("mps", out var mps)
                            ? new Dictionary<string, object?>
                            {
                                ["att"] = new Dictionary<string, object?> { ["mps"] = decimal.Parse(mps, System.Globalization.CultureInfo.InvariantCulture), ["msg_class"] = "A" },
                                ["tmobile"] = new Dictionary<string, object?> { ["brand_tier"] = "TOP" },
                            }
                            : null,
                        ["errors"] = o.ErrorCode is null ? Array.Empty<object>() : new object[] { new Dictionary<string, object?> { ["error_code"] = int.Parse(o.ErrorCode, System.Globalization.CultureInfo.InvariantCulture), ["description"] = "(fake text)" } },
                    }, v1: true, filter: o => o.Fields["service"] == service);
            }
            else if ((m = Regex.Match(path, @"^/v1/Services/([^/]+)/PhoneNumbers(?:/([^/]+))?$")).Success)
            {
                // Plan 5 Task 8: scoped to the caller's own services; items carry Twilio's documented members (phone_number when known).
                if (!Services.TryGetValue(m.Groups[1].Value, out var owner) || owner.Account != account)
                    return Error(HttpStatusCode.NotFound, 20404);
                var serviceSid = m.Groups[1].Value;
                var pool = Pools.GetOrAdd(serviceSid, _ => []);
                if (post)
                {
                    var numberSid = seen.Form["PhoneNumberSid"];
                    lock (pool)
                    {
                        if (!pool.Add(numberSid))
                            return Error(HttpStatusCode.Conflict, 21710);
                    }
                    response = Json(HttpStatusCode.Created, new Dictionary<string, object?> { ["sid"] = numberSid });
                }
                else if (m.Groups[2].Success)
                    response = pool.Contains(m.Groups[2].Value) ? Json(HttpStatusCode.OK, PoolNumber(serviceSid, m.Groups[2].Value)) : Error(HttpStatusCode.NotFound, 20404);
                else
                {
                    List<string> sids;
                    lock (pool)
                        sids = pool.Order(StringComparer.Ordinal).ToList();
                    response = Page("phone_numbers", sids.Select(s => (object)PoolNumber(serviceSid, s)), seen.Uri, query);
                }
            }
            else if ((m = Regex.Match(path, @"^/v1/Services(?:/([^/]+))?$")).Success)
                response = Collection(Services, account, m.Groups[1].Success ? m.Groups[1].Value : null, "MG", "services", seen, query, post, delete,
                    (o, form) =>
                    {
                        foreach (var (k, v) in form)
                            o.Fields[k] = v;
                        // Twilio's resource names for what the form sets.
                        if (form.TryGetValue("InboundRequestUrl", out var inbound))
                            o.Fields["inbound_request_url"] = inbound;
                        if (form.TryGetValue("StatusCallback", out var status))
                            o.Fields["status_callback"] = status;
                        if (form.TryGetValue("UseInboundWebhookOnNumber", out var onNumber))
                            o.Fields[UseInboundWebhookOnNumberField] = onNumber;
                    }, ServiceView, v1: true, paged: true);
            else
                return Error(HttpStatusCode.NotFound, 20404);
        }

        if ((post || delete) && FailAfterApply?.Invoke(seen) is { } failure)
            throw failure;
        return response;
    }

    private HttpResponseMessage Collection(
        ConcurrentDictionary<string, Obj> store, string account, string? sid, string prefix, string listKey, FakeTwilio.Seen seen,
        System.Collections.Specialized.NameValueCollection query, bool post, bool delete, Action<Obj, IReadOnlyDictionary<string, string>> apply,
        Func<Obj, object> render, bool v1 = false, Func<Obj, bool>? filter = null, bool paged = false)
    {
        if (sid is null)
        {
            if (post)
            {
                var created = new Obj { Sid = NewSid(prefix), Account = account, FriendlyName = seen.Form.GetValueOrDefault("FriendlyName") };
                apply(created, seen.Form);
                store[created.Sid] = created;
                return Json(HttpStatusCode.Created, render(created));
            }
            var name = query["FriendlyName"];
            var items = store.Values.Where(o => o.Account == account && (filter?.Invoke(o) ?? true) && (name is null || o.FriendlyName == name))
                .OrderBy(o => o.Sid, StringComparer.Ordinal).Select(render);
            return paged ? Page(listKey, items, seen.Uri, query) : List(listKey, items, v1);
        }

        if (!store.TryGetValue(sid, out var found) || found.Account != account)
            return Error(HttpStatusCode.NotFound, 20404);
        if (delete)
        {
            store.TryRemove(sid, out _);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (post)
            apply(found, seen.Form);
        return Json(HttpStatusCode.OK, render(found));
    }

    private static Dictionary<string, object?> Fields(Obj o)
    {
        var d = new Dictionary<string, object?> { ["sid"] = o.Sid, ["friendly_name"] = o.FriendlyName, ["status"] = o.Status, ["account_sid"] = o.Account };
        foreach (var (k, v) in o.Fields)
            d[k] = v;
        return d;
    }

    /// <summary>Plan 5 Task 8: a messaging service as Twilio renders it (<c>use_inbound_webhook_on_number</c> a boolean).</summary>
    private static Dictionary<string, object?> ServiceView(Obj o)
    {
        var d = Fields(o);
        d[UseInboundWebhookOnNumberField] = string.Equals(o.Fields.GetValueOrDefault(UseInboundWebhookOnNumberField), "true", StringComparison.OrdinalIgnoreCase);
        return d;
    }

    /// <summary>Plan 5 Task 8: a sender-pool entry (Twilio's PhoneNumber resource of a messaging service).</summary>
    private Dictionary<string, object?> PoolNumber(string serviceSid, string numberSid) => new()
    {
        ["sid"] = numberSid, ["service_sid"] = serviceSid, ["account_sid"] = Services.TryGetValue(serviceSid, out var s) ? s.Account : null,
        ["phone_number"] = Numbers.TryGetValue(numberSid, out var n) ? n.Fields.GetValueOrDefault("phone_number") : null, ["country_code"] = "US",
        ["capabilities"] = new[] { "SMS" },
    };

    /// <summary>
    /// Plan 5 Task 8: a v1 list page as Twilio pages it: <c>PageSize</c> (default 50) and <c>Page</c> (from 0) select the slice, and
    /// <c>meta.next_page_url</c> is the absolute URL of the next page while there is one.
    /// </summary>
    private static HttpResponseMessage Page(string key, IEnumerable<object> items, Uri uri, System.Collections.Specialized.NameValueCollection query)
    {
        var size = int.TryParse(query["PageSize"], System.Globalization.CultureInfo.InvariantCulture, out var s) && s > 0 ? Math.Min(s, 1000) : 50;
        var page = int.TryParse(query["Page"], System.Globalization.CultureInfo.InvariantCulture, out var p) && p >= 0 ? p : 0;
        var all = items.ToList();
        var slice = all.Skip(page * size).Take(size).ToList();
        var next = (page + 1) * size < all.Count
            ? $"https://{uri.Host}{uri.AbsolutePath}?PageSize={size}&Page={page + 1}"
            : null;
        return Json(HttpStatusCode.OK, new Dictionary<string, object?>
        {
            [key] = slice, ["meta"] = new Dictionary<string, object?> { ["page"] = page, ["page_size"] = size, ["key"] = key, ["next_page_url"] = next },
        });
    }

    private static Dictionary<string, object?> Account(Obj o) => new()
    {
        ["sid"] = o.Sid, ["friendly_name"] = o.FriendlyName, ["status"] = o.Status, ["auth_token"] = o.Fields["auth_token"], ["owner_account_sid"] = ParentSid,
    };

    private static Dictionary<string, object?> Number(Obj o) => new()
    {
        ["sid"] = o.Sid, ["friendly_name"] = o.FriendlyName, ["phone_number"] = o.Fields["phone_number"], ["account_sid"] = o.Account,
    };

    private static HttpResponseMessage List(string key, IEnumerable<object> items, bool v1 = false) => Json(HttpStatusCode.OK, v1
        ? new Dictionary<string, object?> { [key] = items.ToList(), ["meta"] = new Dictionary<string, object?> { ["page"] = 0, ["next_page_url"] = null } }
        : new Dictionary<string, object?> { [key] = items.ToList(), ["page"] = 0, ["next_page_uri"] = null });

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, int code) => FakeTwilio.Json(status, FakeTwilio.Error(code, (int)status));

    private static (string? User, string? Password) Basic(string? header)
    {
        if (header is null || !header.StartsWith("Basic ", StringComparison.Ordinal))
            return (null, null);
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..]));
        var at = text.IndexOf(':');
        return at < 0 ? (text, null) : (text[..at], text[(at + 1)..]);
    }
}
