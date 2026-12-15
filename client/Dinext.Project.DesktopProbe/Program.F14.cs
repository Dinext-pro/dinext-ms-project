using System.Runtime.Versioning;
using System.Text.Json;

namespace Dinext.Project.DesktopProbe;

internal sealed record F14WriterReport(int ProtocolVersion, string Fixture, DesktopVersion Writer,
    string SourceSha256, DesktopSchedule Model);

internal static partial class Program
{
    [SupportedOSPlatform("windows")]
    private static int WriteF14(string mpp, string writerReport, int edition)
    {
        RequireNew(mpp);
        RequireNew(writerReport);
        DesktopSchedule model;
        DesktopVersion writer;
        using (var desktop = ProjectDesktop.Start())
        {
            model = desktop.CreateF14(mpp);
            writer = desktop.Version(edition);
        }
        ConfirmObservation($"Confirm the Project {edition} edition shown under File → Account on this station [y/N].");
        Save(writerReport, new F14WriterReport(1, F14Probe.Fixture, writer with { EditionConfirmed = true }, Digest(mpp), model));
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static int VerifyF14(string mpp, string writerReport, string result, int edition)
    {
        if (!string.Equals(Path.GetExtension(result), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide a .json report path.");
        RequireNew(result);
        var evidence = JsonSerializer.Deserialize<F14WriterReport>(File.ReadAllBytes(writerReport), Json);
        if (evidence is not { ProtocolVersion: 1, Fixture: F14Probe.Fixture, Writer.EditionConfirmed: true } ||
            evidence.Model is null)
        {
            throw new InvalidDataException("Provide writer evidence for the synthetic F14 fixture.");
        }

        var scratch = Directory.CreateTempSubdirectory("dinext-f14-");
        try
        {
            var copy = Path.Combine(scratch.FullName, "verification.mpp");
            File.Copy(mpp, copy);
            if (Digest(copy) != evidence.SourceSha256)
                throw new InvalidDataException("This file does not match the F14 writer evidence.");

            DesktopVersion reader;
            F14Observation observation;
            using (var desktop = ProjectDesktop.Start())
            {
                reader = desktop.Version(edition);
                observation = desktop.VerifyF14(copy, evidence.Model);
            }
            var passed = observation.Failure is null;
            if (passed)
            {
                ConfirmObservation(
                    $"Confirm Project {edition} as shown under File → Account, a clean installation without Dinext, and no recovery or conversion prompts [y/N].");
            }
            Save(result, new
            {
                evidence.ProtocolVersion, evidence.Fixture, evidence.Writer, Reader = reader with { EditionConfirmed = passed },
                evidence.SourceSha256, observation.NativeFormat, Passed = passed, observation.Failure,
                observation.OnOpen, observation.OnOpenDifferences, observation.Recalculated, observation.RecalculatedDifferences,
                observation.AfterEdit, observation.Reopened, observation.ReopenedDifferences,
                observation.ReopenedRecalculated, observation.ReopenedRecalculatedDifferences,
                CleanDesktopConfirmed = passed,
                NoRecoveryOrConversionConfirmed = passed,
            });
            if (!passed)
                Console.Error.WriteLine(observation.Failure);
            return passed ? 0 : 1;
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
