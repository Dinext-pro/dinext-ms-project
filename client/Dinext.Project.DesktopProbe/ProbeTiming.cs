using System.Diagnostics;
using System.Runtime.Versioning;

namespace Dinext.Project.DesktopProbe;

internal sealed class ProbeTiming
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();

    public void Mark(string phase)
    {
        Console.Error.WriteLine(FormattableString.Invariant($"dinext-mpp-phase {phase} {_elapsed.ElapsedMilliseconds}"));
        _elapsed.Restart();
    }

    [SupportedOSPlatform("windows")]
    public static void Failure(Exception error) =>
        Console.Error.WriteLine($"dinext-mpp-error {error.GetType().Name} {ProjectDesktop.ErrorCode(error)[2..]}");
}
