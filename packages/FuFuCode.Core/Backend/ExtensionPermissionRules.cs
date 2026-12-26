using Fumo.Kernel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FuFuCode.Core.Backend;

/// <summary>Pure, declarative validation shared by the host, lock reload, and dormant packages.
/// Supports a closed JSON Schema subset. External references and unknown keywords are errors,
/// not unchecked constraints. A manifest must inline its schemas.</summary>
internal static class ExtensionPermissionRules
{
    private const int MaxChoices = 1024;
    private const int MaxJsonChars = 262144;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    internal static void ValidateDeclaration(ExtensionPermissionKey key)
    {
        if (key.Schema.ValueKind != JsonValueKind.Object || key.Schema.GetRawText().Length > 16384)
            throw new ArgumentException("permissionKeys.schema must be a bounded JSON object.");
        CheckSchema(key.Schema, 0);
        if (key.BoundMode == "range" && (!key.Schema.TryGetProperty("type", out var type) ||
                !Types(type).Any(t => t is "integer" or "number") || Types(type).Any(t => t is not ("integer" or "number" or "null"))))
            throw new ArgumentException("A range key needs a numeric (optionally nullable) schema.");
        if (key.BoundMode == "itemEnum" && (!key.Schema.TryGetProperty("type", out var arrayType) ||
                arrayType.ValueKind != JsonValueKind.String || arrayType.GetString() != "array" ||
                !key.Schema.TryGetProperty("items", out _)))
            throw new ArgumentException("An itemEnum key needs an array and an item schema.");
        if (key.BoundMode is not ("range" or "valueEnum" or "itemEnum"))
            throw new ArgumentException("Unknown extension permission boundMode.");
        if (!ValidValue(key, key.DefaultValue)) throw new ArgumentException("Invalid extension permission defaultValue.");
    }

    internal static bool ValidValue(ExtensionPermissionKey key, JsonElement value)
    {
        try { return WellFormed(value) && Matches(key.Schema, value); }
        catch (RegexMatchTimeoutException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    internal static JsonElement ValidateBound(ExtensionPermissionKey key, JsonElement bound)
    {
        if (bound.ValueKind != JsonValueKind.Object || bound.GetRawText().Length > MaxJsonChars)
            throw new ArgumentException("The permission bound must be an object.");
        if (key.BoundMode == "range")
        {
            foreach (var field in bound.EnumerateObject())
            {
                if (field.Name is not ("minimum" or "maximum") || !Number(field.Value, out _) || !ValidValue(key, field.Value))
                    throw new ArgumentException("Range endpoints must be finite numbers within the key schema.");
            }
            return PermissionLockBound.Validate(bound);
        }
        if (bound.EnumerateObject().Count() != 1 || !bound.TryGetProperty("enum", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() is < 1 or > MaxChoices)
            throw new ArgumentException("This permission requires a nonempty enum bound.");

        var schema = key.BoundMode == "itemEnum" ? key.Schema.GetProperty("items") : key.Schema;
        var distinct = new List<JsonElement>();
        foreach (var item in choices.EnumerateArray())
        {
            try
            {
                if (!WellFormed(item) || !Matches(schema, item))
                    throw new ArgumentException("An enum choice does not match the permission schema.");
            }
            catch (RegexMatchTimeoutException ex) { throw new ArgumentException("Enum validation timed out.", ex); }
            if (!distinct.Any(existing => Equal(existing, item))) distinct.Add(item);
        }
        return JsonSerializer.SerializeToElement(new { @enum = distinct });
    }

    internal static JsonElement? Intersect(ExtensionPermissionKey key, JsonElement? previous, JsonElement incoming)
    {
        var next = ValidateBound(key, incoming);
        if (previous is not { } stored) return next;
        var prior = ValidateBound(key, stored);
        if (key.BoundMode == "range") return PermissionLockBound.Intersect(prior, next);
        var intersection = next.GetProperty("enum").EnumerateArray()
            .Where(item => prior.GetProperty("enum").EnumerateArray().Any(allowed => Equal(allowed, item))).ToArray();
        return intersection.Length == 0 ? null : JsonSerializer.SerializeToElement(new { @enum = intersection });
    }

    internal static void EnsureNotWidening(ExtensionPermissionKey key, JsonElement prior, JsonElement incoming)
    {
        var next = ValidateBound(key, incoming);
        // Incoming bounds are partial constraints; omitted fields retain the effective prior bound.
        if (key.BoundMode == "range") PermissionLockBound.EnsureNotWidening(prior, next);
        else if (next.GetProperty("enum").EnumerateArray().Any(item =>
                     !prior.GetProperty("enum").EnumerateArray().Any(allowed => Equal(allowed, item))))
            throw new ArgumentException("Enum choices exceed the effective permission bound.");
    }

    internal static bool Allows(ExtensionPermissionKey key, JsonElement? bound, JsonElement value)
    {
        if (!ValidValue(key, value)) return false;
        if (bound is not { } raw) return true;
        try
        {
            var validated = ValidateBound(key, raw);
            if (key.BoundMode == "range") return Number(value, out _) && PermissionLockBound.Allows(validated, value);
            var allowed = validated.GetProperty("enum");
            return key.BoundMode == "itemEnum"
                ? value.EnumerateArray().All(item => allowed.EnumerateArray().Any(v => Equal(v, item)))
                : allowed.EnumerateArray().Any(v => Equal(v, value));
        }
        catch (ArgumentException) { return false; }
    }

    // DeepEquals treats objects structurally and strings ordinally, unlike the legacy scalar enum.
    internal static bool Equal(JsonElement a, JsonElement b) => JsonElement.DeepEquals(a, b);

    private static bool WellFormed(JsonElement value) => value.ValueKind != JsonValueKind.Undefined &&
        value.GetRawText().Length <= MaxJsonChars && UniqueMembers(value, 0);

    private static bool UniqueMembers(JsonElement node, int depth)
    {
        if (depth > 24) return false;
        if (node.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return node.EnumerateObject().All(p => seen.Add(p.Name) && UniqueMembers(p.Value, depth + 1));
        }
        return node.ValueKind != JsonValueKind.Array || node.EnumerateArray().All(e => UniqueMembers(e, depth + 1));
    }

    private static IEnumerable<string?> Types(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()],
        JsonValueKind.Array => value.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null),
        _ => [],
    };

    private static void CheckSchema(JsonElement schema, int depth)
    {
        if (depth > 12 || schema.ValueKind != JsonValueKind.Object || !UniqueMembers(schema, 0))
            throw new ArgumentException("Invalid permission schema object.");
        if (!schema.EnumerateObject().Any(p => p.Name is "type" or "const" or "enum" or "anyOf"))
            throw new ArgumentException("A permission schema must constrain its type or values.");
        foreach (var (name, value) in schema.EnumerateObject().Select(p => (p.Name, p.Value)))
        {
            switch (name)
            {
                case "type":
                    var types = Types(value).ToArray();
                    if (types.Length == 0 || types.Length != types.Distinct(StringComparer.Ordinal).Count() ||
                        types.Any(t => t is not ("string" or "boolean" or "integer" or "number" or "null" or "array" or "object")))
                        throw new ArgumentException("Unsupported permission schema type.");
                    break;
                case "const": break;
                case "enum":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > MaxChoices)
                        throw new ArgumentException("Invalid permission schema enum.");
                    break;
                case "anyOf":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 8)
                        throw new ArgumentException("Invalid permission schema anyOf.");
                    foreach (var option in value.EnumerateArray()) CheckSchema(option, depth + 1);
                    break;
                case "items": case "not":
                    CheckSchema(value, depth + 1);
                    break;
                case "properties":
                    if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Invalid permission schema properties.");
                    foreach (var p in value.EnumerateObject()) CheckSchema(p.Value, depth + 1);
                    break;
                case "required":
                    if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(v =>
                        v.ValueKind != JsonValueKind.String || !schema.TryGetProperty("properties", out var props) ||
                        props.ValueKind != JsonValueKind.Object || !props.TryGetProperty(v.GetString()!, out _)))
                        throw new ArgumentException("Invalid permission schema required properties.");
                    break;
                case "additionalProperties": case "uniqueItems":
                    if (value.ValueKind is not (JsonValueKind.False or JsonValueKind.True))
                        throw new ArgumentException($"Invalid permission schema {name}.");
                    break;
                case "minimum": case "maximum":
                    if (!Number(value, out _)) throw new ArgumentException($"Invalid permission schema {name}.");
                    break;
                case "minItems": case "maxItems": case "minLength": case "maxLength": case "x-maxUtf8Bytes":
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n) || n < 0 || n > MaxJsonChars)
                        throw new ArgumentException($"Invalid permission schema {name}.");
                    break;
                case "pattern":
                    if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > 2048)
                        throw new ArgumentException("Invalid permission schema pattern.");
                    _ = new Regex(value.GetString()!, RegexOptions.CultureInvariant | RegexOptions.ECMAScript, RegexTimeout);
                    break;
                case "title": case "description":
                    if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"Invalid permission schema {name}.");
                    break;
                default: throw new ArgumentException($"Unsupported permission schema keyword '{name}'.");
            }
        }
    }

    private static bool Matches(JsonElement schema, JsonElement value)
    {
        if (schema.TryGetProperty("type", out var type) && !Types(type).Any(t => MatchesType(t, value))) return false;
        if (schema.TryGetProperty("const", out var exact) && !Equal(exact, value)) return false;
        if (schema.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(item => Equal(item, value))) return false;
        if (schema.TryGetProperty("not", out var negated) && Matches(negated, value)) return false;
        if (schema.TryGetProperty("anyOf", out var alternatives) && !alternatives.EnumerateArray().Any(s => Matches(s, value))) return false;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return Number(value, out var number) &&
                    (!schema.TryGetProperty("minimum", out var lo) || number >= lo.GetDecimal()) &&
                    (!schema.TryGetProperty("maximum", out var hi) || number <= hi.GetDecimal());
            case JsonValueKind.String:
                var text = value.GetString()!;
                var length = 0;
                foreach (var _ in text.EnumerateRunes()) length++;
                return SizeWithin(schema, length, "minLength", "maxLength") &&
                    (!schema.TryGetProperty("x-maxUtf8Bytes", out var utf8) || Encoding.UTF8.GetByteCount(text) <= utf8.GetInt32()) &&
                    (!schema.TryGetProperty("pattern", out var pattern) || Regex.IsMatch(text, pattern.GetString()!,
                        RegexOptions.CultureInvariant | RegexOptions.ECMAScript, RegexTimeout));
            case JsonValueKind.Array:
                if (!SizeWithin(schema, value.GetArrayLength(), "minItems", "maxItems") || value.GetArrayLength() > MaxChoices) return false;
                var seen = new List<JsonElement>();
                var unique = schema.TryGetProperty("uniqueItems", out var u) && u.GetBoolean();
                var hasItems = schema.TryGetProperty("items", out var itemSchema);
                foreach (var item in value.EnumerateArray())
                {
                    if (hasItems && !Matches(itemSchema, item)) return false;
                    if (!unique) continue;
                    if (seen.Any(other => Equal(other, item))) return false;
                    seen.Add(item);
                }
                break;
            case JsonValueKind.Object:
                if (schema.TryGetProperty("required", out var req) && !req.EnumerateArray().All(p => value.TryGetProperty(p.GetString()!, out _))) return false;
                var hasProps = schema.TryGetProperty("properties", out var props);
                var allowExtra = !schema.TryGetProperty("additionalProperties", out var add) || add.GetBoolean();
                foreach (var p in value.EnumerateObject())
                {
                    if (hasProps && props.TryGetProperty(p.Name, out var property))
                    {
                        if (!Matches(property, p.Value)) return false;
                    }
                    else if (!allowExtra) return false;
                }
                break;
        }
        return true;
    }

    private static bool SizeWithin(JsonElement schema, int value, string min, string max) =>
        (!schema.TryGetProperty(min, out var lo) || value >= lo.GetInt32()) &&
        (!schema.TryGetProperty(max, out var hi) || value <= hi.GetInt32());

    private static bool MatchesType(string? type, JsonElement value) => type switch
    {
        "null" => value.ValueKind == JsonValueKind.Null,
        "string" => value.ValueKind == JsonValueKind.String,
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        "boolean" => value.ValueKind is JsonValueKind.False or JsonValueKind.True,
        "number" => Number(value, out _),
        "integer" => value.ValueKind == JsonValueKind.Number &&
            long.TryParse(value.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
        _ => false,
    };

    private static bool Number(JsonElement value, out decimal number)
    {
        number = default;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out number);
    }
}
