using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Dinext.Project.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProfileRule
{
    public string Id { get; set; } = "";
    public string Field { get; set; } = "";
    public string Operator { get; set; } = "";
    public int Version { get; set; }
    public string Severity { get; set; } = "";
    public JsonElement Parameters { get; set; }
}

public sealed class ProfileRuleIssue
{
    public string Id { get; set; } = "";
    public string Field { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Code { get; set; } = "";
}

public static class ProfileRuleEvaluator
{
    private static readonly Regex RuleId = new(@"\A[a-z0-9][a-z0-9_-]{0,63}\z");
    private static readonly Regex LogicalKey = new(@"\Atask\.[a-zA-Z][a-zA-Z0-9_.]{0,61}\z");
    private static readonly char[] ExponentMarkers = { 'e', 'E' };
    private static readonly BigInteger DecimalLimit = new(decimal.MaxValue);

    public static IReadOnlyList<ProfileRuleIssue> Evaluate(IEnumerable<ProfileRule> rules,
        IReadOnlyDictionary<string, JsonElement> values, bool online)
    {
        var issues = new List<ProfileRuleIssue>();
        foreach (var rule in rules)
        {
            var error = RuleError(rule, null);
            var code = error ?? Violation(rule, values, online);
            if (code is null)
                continue;
            issues.Add(new ProfileRuleIssue
            {
                Id = rule?.Id ?? "",
                Field = rule?.Field ?? "",
                Severity = error is not null || code is "rule_context_missing" or "invalid_rule_value"
                    ? "block" : rule!.Severity,
                Code = code,
            });
        }
        return issues;
    }

    internal static string? RuleError(ProfileRule? rule, IReadOnlyDictionary<string, string>? fieldKinds)
    {
        if (rule is null || !RuleId.IsMatch(rule.Id ?? "") || !LogicalKey.IsMatch(rule.Field ?? "") ||
            rule.Severity is not ("block" or "warning") || rule.Parameters.ValueKind != JsonValueKind.Object)
            return "invalid_rule";
        if (rule.Version != 1 ||
            rule.Operator is not ("requiredWhen" or "range" or "step" or "oneOf" or "requiresOnline"))
            return "unsupported_rule";
        string? kind = null;
        if (fieldKinds is not null && !fieldKinds.TryGetValue(rule.Field!, out kind))
            return "unknown_rule_field";

        var parameters = rule.Parameters;
        switch (rule.Operator)
        {
            case "requiredWhen":
                if (!ExactParameters(parameters, "field", "equals") ||
                    parameters.GetProperty("field").ValueKind != JsonValueKind.String ||
                    !LogicalKey.IsMatch(parameters.GetProperty("field").GetString()!) ||
                    parameters.GetProperty("field").GetString() == rule.Field)
                    return "invalid_rule_parameters";
                var condition = parameters.GetProperty("field").GetString()!;
                var expected = parameters.GetProperty("equals");
                var valueKind = ScalarKind(expected);
                if (expected.ValueKind != JsonValueKind.Null && valueKind is null)
                    return "invalid_rule_parameters";
                if (fieldKinds is not null)
                {
                    if (!fieldKinds.TryGetValue(condition, out var conditionKind))
                        return "unknown_rule_field";
                    if (valueKind is not null && valueKind != conditionKind)
                        return "invalid_rule_value";
                }
                return null;
            case "range":
                return kind is not null and not "number" || !ExactParameters(parameters, "min", "max") ||
                    !Number(parameters.GetProperty("min"), out var min) ||
                    !Number(parameters.GetProperty("max"), out var max) || min > max
                    ? "invalid_rule_parameters" : null;
            case "step":
                return kind is not null and not "number" || !ExactParameters(parameters, "step", "origin") ||
                    !Number(parameters.GetProperty("step"), out var step) || step <= 0 ||
                    !Number(parameters.GetProperty("origin"), out _)
                    ? "invalid_rule_parameters" : null;
            case "oneOf":
                if (!ExactParameters(parameters, "values"))
                    return "invalid_rule_parameters";
                var allowed = parameters.GetProperty("values");
                if (allowed.ValueKind != JsonValueKind.Array || allowed.GetArrayLength() is < 1 or > 256)
                    return "invalid_rule_parameters";
                var firstKind = ScalarKind(allowed[0]);
                return firstKind is null || (kind is not null && kind != firstKind) ||
                    allowed.EnumerateArray().Any(value => ScalarKind(value) != firstKind)
                    ? "invalid_rule_parameters" : null;
            default:
                return rule.Severity == "block" && ExactParameters(parameters) ? null : "invalid_rule_parameters";
        }
    }

    private static string? Violation(ProfileRule rule, IReadOnlyDictionary<string, JsonElement> values, bool online)
    {
        var present = values.TryGetValue(rule.Field, out var value);
        var parameters = rule.Parameters;
        if (rule.Operator == "requiredWhen")
        {
            var field = parameters.GetProperty("field").GetString()!;
            if (!values.TryGetValue(field, out var condition))
                return "rule_context_missing";
            var expected = parameters.GetProperty("equals");
            var kind = ScalarKind(condition);
            if (condition.ValueKind != JsonValueKind.Null &&
                (kind is null || (expected.ValueKind != JsonValueKind.Null && kind != ScalarKind(expected))))
                return "invalid_rule_value";
            var missing = !present || value.ValueKind == JsonValueKind.Null ||
                (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));
            return missing && Same(condition, expected) ? "required" : null;
        }
        if (rule.Operator == "requiresOnline")
            return !online && present ? "requires_online" : null;
        if (!present || value.ValueKind == JsonValueKind.Null)
            return null;
        if (rule.Operator == "oneOf")
        {
            var allowed = parameters.GetProperty("values");
            if (ScalarKind(value) != ScalarKind(allowed[0]))
                return "invalid_rule_value";
            return allowed.EnumerateArray().Any(candidate => Same(value, candidate)) ? null : "value_not_allowed";
        }
        if (!Number(value, out var number))
            return "invalid_rule_value";
        if (rule.Operator == "range")
            return parameters.GetProperty("min").GetDecimal() <= number && number <= parameters.GetProperty("max").GetDecimal()
                ? null : "outside_range";
        var offset = Scaled(number) - Scaled(parameters.GetProperty("origin").GetDecimal());
        var step = Scaled(parameters.GetProperty("step").GetDecimal());
        return offset % step == BigInteger.Zero ? null : "invalid_step";
    }

    private static bool ExactParameters(JsonElement parameters, params string[] fields) =>
        parameters.EnumerateObject().Count() == fields.Length && fields.All(name => parameters.TryGetProperty(name, out _));

    private static bool Number(JsonElement value, out decimal number)
    {
        number = 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out number))
            return false;

        // TryGetDecimal rounds values that need more precision than decimal can store.
        var raw = value.GetRawText();
        var exponentIndex = raw.IndexOfAny(ExponentMarkers);
        var mantissa = exponentIndex < 0 ? raw : raw.Substring(0, exponentIndex);
        var dot = mantissa.IndexOf('.');
        var fractionLength = dot < 0 ? 0 : mantissa.Length - dot - 1;
        var digits = mantissa.Replace(".", "").TrimStart('-', '0');
        if (digits.Length == 0)
            return true;
        var exponent = 0;
        if (exponentIndex >= 0 && !int.TryParse(raw.Substring(exponentIndex + 1), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out exponent))
            return false;

        var scale = (long)fractionLength - exponent;
        var length = digits.Length;
        while (scale > 0 && digits[length - 1] == '0')
        {
            length--;
            scale--;
        }
        var wholeZeros = Math.Max(0, -scale);
        if (scale > 28 || length + wholeZeros > 29)
            return false;
        var coefficient = BigInteger.Parse(digits.Substring(0, length), CultureInfo.InvariantCulture);
        return coefficient * BigInteger.Pow(10, (int)wholeZeros) <= DecimalLimit;
    }

    private static string? ScalarKind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "text",
        JsonValueKind.True or JsonValueKind.False => "flag",
        JsonValueKind.Number when Number(value, out _) => "number",
        _ => null,
    };

    private static bool Same(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
            return false;
        return left.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => Number(left, out var first) && Number(right, out var second) && first == second,
            _ => false,
        };
    }

    private static BigInteger Scaled(decimal number)
    {
        var bits = decimal.GetBits(number);
        var coefficient = new BigInteger((uint)bits[0]) + (new BigInteger((uint)bits[1]) << 32) +
            (new BigInteger((uint)bits[2]) << 64);
        var scale = (bits[3] >> 16) & 0xff;
        return (bits[3] < 0 ? -coefficient : coefficient) * BigInteger.Pow(10, 28 - scale);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CatalogEntry
{
    public string Id { get; set; } = "";
    public string Code { get; set; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CatalogSnapshot
{
    public string Version { get; set; } = "";
    public IReadOnlyList<CatalogEntry> Entries { get; set; } = null!;

    public string? Lookup(string? value, bool importToDinext)
    {
        if (value is null)
            return null;
        if (!ValidValue(value))
            throw new ExchangeException(422, "invalid_catalog_value");
        var matches = Entries.Where(entry => (importToDinext ? entry.Code : entry.Id) == value).Take(2).ToArray();
        if (matches.Length != 1)
            throw new ExchangeException(422, matches.Length == 0 ? "unknown_catalog_value" : "catalog_ambiguous");
        return importToDinext ? matches[0].Id : matches[0].Code;
    }

    internal bool VersionMatchesEntries()
    {
        // Match the existing server digest: preserve row order, sort keys and write Unicode as UTF-8.
        var canonical = new StringBuilder("[");
        for (var index = 0; index < Entries.Count; index++)
        {
            var entry = Entries[index];
            if (index != 0)
                canonical.Append(',');
            canonical.Append("{\"code\":");
            AppendJsonString(canonical, entry.Code);
            canonical.Append(",\"id\":");
            AppendJsonString(canonical, entry.Id);
            canonical.Append('}');
        }
        canonical.Append(']');

        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(canonical.ToString()));
        var expected = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        return string.Equals(Version, expected, StringComparison.Ordinal);
    }

    private static void AppendJsonString(StringBuilder json, string value)
    {
        json.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': json.Append("\\\""); break;
                case '\\': json.Append("\\\\"); break;
                case '\b': json.Append("\\b"); break;
                case '\f': json.Append("\\f"); break;
                case '\n': json.Append("\\n"); break;
                case '\r': json.Append("\\r"); break;
                case '\t': json.Append("\\t"); break;
                default:
                    if (character < ' ')
                        json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        json.Append(character);
                    break;
            }
        }
        json.Append('"');
    }

    internal static bool ValidValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var count = 0;
        for (var index = 0; index < value!.Length; index++)
        {
            var character = value[index];
            if (++count > 140 || character is '\r' or '\n' or '\0')
                return false;
            if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
            {
                index++;
            }
            else if (char.IsSurrogate(character))
                return false;
        }
        return true;
    }
}
