using Dinext.Project.AddIn;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class TraceScenarioTests
{
    private static readonly string Fixture = Path.Combine(Path.GetTempPath(), "dinext-trace", "test.mpp");
    private static readonly string Telemetry = Path.Combine(Path.GetTempPath(), "dinext-trace", "trace.jsonl");

    [Fact]
    public void AProtectedValueIsCancelledOnlyInTheSelectedFixture()
    {
        var scenario = new TraceScenario(Fixture, Telemetry, "E0", "invalid", ["Task.Name"]);
        Assert.True(scenario.ShouldCancel(Fixture, "Task.Name", "invalid"));
        Assert.False(scenario.ShouldCancel(Fixture, "Task.Name", "allowed"));
        Assert.False(scenario.ShouldCancel(Fixture, "Task.Text8", "invalid"));
        Assert.False(scenario.ShouldCancel(Path.Combine(Path.GetTempPath(), "test.mpp"), "Task.Name", "invalid"));
    }

    [Fact]
    public void UnnamedAndUnrelatedPlansAreOutsideTheDiagnosticScenario()
    {
        var scenario = new TraceScenario(Fixture, Telemetry, "E0", "invalid", ["Task.Delete"]);
        Assert.False(scenario.MatchesPlan("Project1"));
        Assert.False(scenario.MatchesPlan(null));
        Assert.False(scenario.MatchesPlan(Fixture + ".backup"));
        Assert.True(scenario.ShouldCancel(Fixture, "Task.Delete", null));
    }

    [Fact]
    public void DifferentFileTypesCannotBeSelectedAsThePlan()
    {
        Assert.Throws<ArgumentException>(() => new TraceScenario(Fixture + ".xml", Telemetry, "E0", "invalid", []));
    }
}
