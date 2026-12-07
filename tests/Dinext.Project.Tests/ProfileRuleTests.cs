using System.Text.Json;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class ProfileRuleTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public void EvaluatesSharedVectors()
    {
        using var vectors = LoadVectors();
        var rules = vectors.RootElement.GetProperty("rules").Deserialize<ProfileRule[]>(Options)!;
        foreach (var item in vectors.RootElement.GetProperty("validation").EnumerateArray())
        {
            var values = item.GetProperty("values").Deserialize<Dictionary<string, JsonElement>>(Options)!;
            var result = ProfileRuleEvaluator.Evaluate(rules, values, item.GetProperty("online").GetBoolean());
            var expected = item.GetProperty("expected").Deserialize<ProfileRuleIssue[]>(Options)!;
            Assert.Equal(expected.Select(Issue), result.Select(Issue));
        }
    }

    [Fact]
    public void UnsupportedRuleStopsEvaluation()
    {
        using var vectors = LoadVectors();
        var rules = vectors.RootElement.GetProperty("rules").Deserialize<ProfileRule[]>(Options)!;
        rules[0].Version = 2;
        var result = ProfileRuleEvaluator.Evaluate(rules.Take(1), new Dictionary<string, JsonElement>(), online: true);
        Assert.Equal(("milestone-zone", "task.zone", "block", "unsupported_rule"), Issue(Assert.Single(result)));
    }

    [Fact]
    public void ResolvesSharedCatalogVectors()
    {
        using var vectors = LoadVectors();
        var defaultEntries = vectors.RootElement.GetProperty("catalogEntries").Deserialize<CatalogEntry[]>(Options)!;
        foreach (var item in vectors.RootElement.GetProperty("catalogLookup").EnumerateArray())
        {
            var snapshot = new CatalogSnapshot
            {
                Entries = item.TryGetProperty("entries", out var entries)
                    ? entries.Deserialize<CatalogEntry[]>(Options)!
                    : defaultEntries,
            };
            var value = item.GetProperty("value").GetString();
            var import = item.GetProperty("direction").GetString() == "import";
            var code = item.GetProperty("code").GetString();
            if (code is not null)
            {
                var error = Assert.Throws<ExchangeException>(() => snapshot.Lookup(value, import));
                Assert.Equal(code, error.Code);
            }
            else
            {
                Assert.Equal(item.GetProperty("expected").GetString(), snapshot.Lookup(value, import));
            }
        }
    }

    private static (string, string, string, string) Issue(ProfileRuleIssue issue) =>
        (issue.Id, issue.Field, issue.Severity, issue.Code);

    private static JsonDocument LoadVectors() => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "profile-rule-vectors.json")));
}
