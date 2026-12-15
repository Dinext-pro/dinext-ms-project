using System.Text.Json;

namespace Dinext.Project.DesktopProbe;

internal sealed record DesktopDifference(string Field, JsonElement Expected, JsonElement Observed)
{
    public bool DerivedBeforeCalculation =>
        Field.EndsWith(".Schedule.Critical", StringComparison.Ordinal) ||
        Field.EndsWith(".Schedule.TotalSlackMinutes", StringComparison.Ordinal) ||
        Field.EndsWith(".Schedule.FreeSlackMinutes", StringComparison.Ordinal);
}

internal static class DesktopSnapshotComparison
{
    public static DesktopDifference[] Find<T>(T expected, T actual)
    {
        var differences = new List<DesktopDifference>();
        FindDifferences(JsonSerializer.SerializeToElement(expected), JsonSerializer.SerializeToElement(actual),
            string.Empty, differences);
        return differences.ToArray();
    }

    private static void FindDifferences(JsonElement expected, JsonElement actual, string field, List<DesktopDifference> differences)
    {
        if (expected.ValueKind == JsonValueKind.Object && actual.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in expected.EnumerateObject())
            {
                var path = string.IsNullOrEmpty(field) ? property.Name : $"{field}.{property.Name}";
                if (actual.TryGetProperty(property.Name, out var observed))
                    FindDifferences(property.Value, observed, path, differences);
                else
                    differences.Add(new DesktopDifference(path, property.Value, JsonSerializer.SerializeToElement<object?>(null)));
            }
        }
        else if (expected.ValueKind == JsonValueKind.Array && actual.ValueKind == JsonValueKind.Array)
        {
            var expectedLength = expected.GetArrayLength();
            var actualLength = actual.GetArrayLength();
            if (expectedLength != actualLength)
            {
                differences.Add(new DesktopDifference($"{field}.Length", JsonSerializer.SerializeToElement(expectedLength),
                    JsonSerializer.SerializeToElement(actualLength)));
            }
            for (var index = 0; index < Math.Min(expectedLength, actualLength); index++)
                FindDifferences(expected[index], actual[index], $"{field}[{index}]", differences);
        }
        else if (expected.GetRawText() != actual.GetRawText())
        {
            differences.Add(new DesktopDifference(field, expected, actual));
        }
    }
}
