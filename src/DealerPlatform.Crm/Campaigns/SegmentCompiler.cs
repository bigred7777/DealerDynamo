using System.Linq.Expressions;
using System.Text.Json;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// A segment definition that is not valid (unknown field, operator or value type, or over a limit). Endpoints answer 400. The message
/// names the JSON path and what was expected, never the value given.
/// </summary>
public sealed class SegmentDefinitionException(string message) : Exception(message);

/// <summary>
/// Compiles a segment definition (Plan 3 Task 16) into an <see cref="Expression{TDelegate}"/> over <see cref="Customer"/> that EF translates
/// to SQL: whitelisted fields and operators only, values bound as parameters, never a SQL string.
/// <para>
/// Shape: an object with exactly one key, <c>all</c> (AND) or <c>any</c> (OR), holding a non-empty array of conditions
/// <c>{"field", "op", "value"}</c> (exactly those keys) or nested groups. At most <see cref="MaxDepth"/> levels (the top group and one
/// nested level), at most <see cref="MaxConditions"/> conditions in total and at most <see cref="MaxInValues"/> values in an <c>in</c>.
/// </para>
/// <list type="bullet">
/// <item><c>lifecycleStage</c> <c>eq</c>/<c>in</c>: stage names (case-insensitive).</item>
/// <item><c>primaryRooftopId</c> <c>eq</c>/<c>in</c>: GUIDs.</item>
/// <item><c>ownsVehicleYear</c> <c>lt</c>/<c>lte</c>/<c>gt</c>/<c>gte</c>/<c>eq</c>: an integer; a vehicle the customer currently owns.</item>
/// <item><c>ownsVehicleMake</c> <c>eq</c>/<c>in</c>: strings, case-insensitive.</item>
/// <item><c>lastPurchaseDate</c>, <c>lastServiceDate</c>, <c>createdAt</c> <c>before</c>/<c>after</c>: ISO-8601 date or date-time strings
/// (no offset = UTC). Purchases and service visits come from <see cref="CrmReadQueries"/> (module boundary).</item>
/// <item><c>hasEmail</c>, <c>hasMobile</c> <c>eq</c>: true/false: a live primary email address; a live primary phone labelled Mobile (what
/// the send job sends to, so counts never include customers a campaign cannot reach).</item>
/// </list>
/// The expression captures queryables of the context given to the constructor: run it only on that context.
/// </summary>
public sealed class SegmentCompiler
{
    public const int MaxDepth = 2;
    public const int MaxConditions = 50;
    public const int MaxInValues = 100;
    public const int MaxDefinitionLength = 64 * 1024;
    private const int MaxStringValueLength = 100;

    private readonly PlatformDbContext _db;
    private readonly CrmReadQueries _reads;

    public SegmentCompiler(PlatformDbContext db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _reads = new CrmReadQueries(db);
    }

    /// <exception cref="SegmentDefinitionException">The definition is not valid.</exception>
    public Expression<Func<Customer, bool>> Compile(JsonElement definition)
    {
        if (definition.ValueKind == JsonValueKind.Undefined)
            throw new SegmentDefinitionException("$: a segment definition is required.");
        if (definition.GetRawText().Length > MaxDefinitionLength)
            throw new SegmentDefinitionException($"$: the definition is longer than {MaxDefinitionLength} characters.");
        var conditions = 0;
        return Group(definition, 1, ref conditions, "$");
    }

    /// <summary>Parses and compiles JSON text (a stored definition).</summary>
    /// <exception cref="SegmentDefinitionException">The text is not JSON or not a valid definition.</exception>
    public Expression<Func<Customer, bool>> Compile(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxDefinitionLength)
            throw new SegmentDefinitionException("$: a segment definition is required (at most 64 KB).");
        try
        {
            using var document = JsonDocument.Parse(json);
            return Compile(document.RootElement);
        }
        catch (JsonException)
        {
            throw new SegmentDefinitionException("$: not valid JSON.");
        }
    }

    private Expression<Func<Customer, bool>> Group(JsonElement group, int depth, ref int conditions, string path)
    {
        if (group.ValueKind != JsonValueKind.Object)
            throw new SegmentDefinitionException($"{path}: expected an object with one key, \"all\" or \"any\".");
        var properties = group.EnumerateObject().ToList();
        if (properties is not [{ Name: "all" or "any" } only])
            throw new SegmentDefinitionException($"{path}: expected an object with one key, \"all\" or \"any\".");
        var itemsPath = $"{path}.{only.Name}";
        if (only.Value.ValueKind != JsonValueKind.Array || only.Value.GetArrayLength() == 0)
            throw new SegmentDefinitionException($"{itemsPath}: expected a non-empty array.");

        Expression<Func<Customer, bool>>? combined = null;
        var index = 0;
        foreach (var item in only.Value.EnumerateArray())
        {
            var itemPath = $"{itemsPath}[{index++}]";
            Expression<Func<Customer, bool>> part;
            if (item.ValueKind == JsonValueKind.Object && (item.TryGetProperty("all", out _) || item.TryGetProperty("any", out _)))
            {
                if (depth >= MaxDepth)
                    throw new SegmentDefinitionException($"{itemPath}: groups nest at most {MaxDepth} levels.");
                part = Group(item, depth + 1, ref conditions, itemPath);
            }
            else
            {
                if (++conditions > MaxConditions)
                    throw new SegmentDefinitionException($"{itemPath}: at most {MaxConditions} conditions in a segment.");
                part = Condition(item, itemPath);
            }

            combined = combined is null ? part : Combine(combined, part, only.Name == "all");
        }

        return combined!;
    }

    private Expression<Func<Customer, bool>> Condition(JsonElement condition, string path)
    {
        if (condition.ValueKind != JsonValueKind.Object)
            throw new SegmentDefinitionException($"{path}: expected a condition object or a group.");
        string? field = null, op = null;
        JsonElement value = default;
        var seen = 0;
        foreach (var property in condition.EnumerateObject())
        {
            switch (property.Name)
            {
                case "field" when property.Value.ValueKind == JsonValueKind.String && field is null:
                    field = property.Value.GetString();
                    break;
                case "op" when property.Value.ValueKind == JsonValueKind.String && op is null:
                    op = property.Value.GetString();
                    break;
                case "value" when value.ValueKind == JsonValueKind.Undefined:
                    value = property.Value;
                    break;
                default:
                    throw new SegmentDefinitionException($"{path}: a condition has exactly the string keys \"field\" and \"op\", and \"value\".");
            }

            seen++;
        }

        if (seen != 3 || field is null || op is null || value.ValueKind == JsonValueKind.Undefined)
            throw new SegmentDefinitionException($"{path}: a condition has exactly the string keys \"field\" and \"op\", and \"value\".");
        var valuePath = path + ".value";

        switch (field)
        {
            case "lifecycleStage":
                switch (op)
                {
                    case "eq":
                    {
                        var stage = EnumValue<LifecycleStage>(value, valuePath);
                        return c => c.LifecycleStage == stage;
                    }
                    case "in":
                    {
                        var stages = List(value, valuePath, v => EnumValue<LifecycleStage>(v, valuePath));
                        return c => stages.Contains(c.LifecycleStage);
                    }
                }

                break;
            case "primaryRooftopId":
                switch (op)
                {
                    case "eq":
                    {
                        Guid? rooftop = GuidValue(value, valuePath);
                        return c => c.PrimaryRooftopId == rooftop;
                    }
                    case "in":
                    {
                        var rooftops = List(value, valuePath, v => (Guid?)GuidValue(v, valuePath));
                        return c => rooftops.Contains(c.PrimaryRooftopId);
                    }
                }

                break;
            case "ownsVehicleYear":
            {
                Expression<Func<Vehicle, bool>>? vehicle = op switch
                {
                    "lt" or "lte" or "gt" or "gte" or "eq" => YearPredicate(op, IntValue(value, valuePath)),
                    _ => null,
                };
                if (vehicle is not null)
                    return _reads.OwnsVehicle(vehicle);
                break;
            }
            case "ownsVehicleMake":
                switch (op)
                {
                    case "eq":
                    {
                        var make = StringValue(value, valuePath).ToUpperInvariant();
                        return _reads.OwnsVehicle(v => v.Make.ToUpper() == make);
                    }
                    case "in":
                    {
                        var makes = List(value, valuePath, v => StringValue(v, valuePath).ToUpperInvariant());
                        return _reads.OwnsVehicle(v => makes.Contains(v.Make.ToUpper()));
                    }
                }

                break;
            case "lastPurchaseDate" when op is "before" or "after":
            {
                var at = DateValue(value, valuePath);
                return op == "before" ? _reads.LastPurchaseBefore(at) : _reads.LastPurchaseAfter(at);
            }
            case "lastServiceDate" when op is "before" or "after":
            {
                var at = DateValue(value, valuePath);
                return op == "before" ? _reads.LastServiceBefore(at) : _reads.LastServiceAfter(at);
            }
            case "createdAt" when op is "before" or "after":
            {
                var at = DateValue(value, valuePath);
                return op == "before" ? c => c.CreatedAt < at : c => c.CreatedAt > at;
            }
            case "hasEmail" when op == "eq":
            {
                var emails = _db.Set<CustomerEmail>();
                return BoolValue(value, valuePath)
                    ? c => emails.Any(e => e.CustomerId == c.Id && e.IsPrimary)
                    : c => !emails.Any(e => e.CustomerId == c.Id && e.IsPrimary);
            }
            case "hasMobile" when op == "eq":
            {
                var phones = _db.Set<CustomerPhone>();
                return BoolValue(value, valuePath)
                    ? c => phones.Any(p => p.CustomerId == c.Id && p.IsPrimary && p.Label == ContactLabel.Mobile)
                    : c => !phones.Any(p => p.CustomerId == c.Id && p.IsPrimary && p.Label == ContactLabel.Mobile);
            }
            case "lastPurchaseDate" or "lastServiceDate" or "createdAt" or "hasEmail" or "hasMobile":
                break;
            default:
                throw new SegmentDefinitionException($"{path}.field: unknown field.");
        }

        throw new SegmentDefinitionException($"{path}.op: operator not allowed for this field.");
    }

    private static Expression<Func<Vehicle, bool>> YearPredicate(string op, int year) => op switch
    {
        "lt" => v => v.Year < year,
        "lte" => v => v.Year <= year,
        "gt" => v => v.Year > year,
        "gte" => v => v.Year >= year,
        _ => v => v.Year == year,
    };

    private static List<T> List<T>(JsonElement value, string path, Func<JsonElement, T> item)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is 0 or > MaxInValues)
            throw new SegmentDefinitionException($"{path}: expected an array of 1 to {MaxInValues} values.");
        return [.. value.EnumerateArray().Select(item).Distinct()];
    }

    private static string StringValue(JsonElement value, string path)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(text) || text.Length > MaxStringValueLength)
            throw new SegmentDefinitionException($"{path}: expected a non-empty string of at most {MaxStringValueLength} characters.");
        return text;
    }

    private static T EnumValue<T>(JsonElement value, string path) where T : struct, Enum
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(text) || !char.IsLetter(text[0]) || !Enum.TryParse<T>(text, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new SegmentDefinitionException($"{path}: expected one of {string.Join(", ", Enum.GetNames<T>())}.");
        return parsed;
    }

    private static Guid GuidValue(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var id)
            ? id
            : throw new SegmentDefinitionException($"{path}: expected a GUID string.");

    private static int IntValue(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw new SegmentDefinitionException($"{path}: expected an integer.");

    private static bool BoolValue(JsonElement value, string path) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new SegmentDefinitionException($"{path}: expected true or false."),
    };

    /// <summary>An ISO-8601 date or date-time (System.Text.Json's extended profile); an offset converts to UTC, none means UTC.</summary>
    private static DateTime DateValue(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTime(out var at))
            throw new SegmentDefinitionException($"{path}: expected an ISO-8601 date or date-time string.");
        return at.Kind switch
        {
            DateTimeKind.Local => at.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(at, DateTimeKind.Utc),
            _ => at,
        };
    }

    private static Expression<Func<Customer, bool>> Combine(Expression<Func<Customer, bool>> left, Expression<Func<Customer, bool>> right, bool and)
    {
        var parameter = left.Parameters[0];
        var rightBody = new Rebind(right.Parameters[0], parameter).Visit(right.Body);
        return Expression.Lambda<Func<Customer, bool>>(and ? Expression.AndAlso(left.Body, rightBody) : Expression.OrElse(left.Body, rightBody), parameter);
    }

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
