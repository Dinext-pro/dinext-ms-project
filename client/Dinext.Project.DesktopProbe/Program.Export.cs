using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Dinext.Project.DesktopProbe;

internal static partial class Program
{
    [SupportedOSPlatform("windows")]
    private static int WriteSchedule(string manifestPath, string output, string result, int edition, string kind)
    {
        if (!Path.GetExtension(manifestPath).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(output).Equals(".mpp", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(result).Equals(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide a JSON manifest, fresh MPP path, and fresh JSON report.");
        RequireNew(output);
        RequireNew(result);

        var bytes = File.ReadAllBytes(manifestPath);
        var manifestSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        ScheduledMppManifest manifest;
        try
        {
            manifest = ScheduledMpp.Parse(bytes, kind);
        }
        catch (InvalidDataException error)
        {
            Save(result, new { ScheduledMpp.SchemaVersion, Kind = kind, ManifestSha256 = manifestSha256,
                Passed = false, Failure = error.Message });
            Console.Error.WriteLine(error.Message);
            return 3;
        }

        var contractor = kind == ScheduledMpp.ContractorKind;
        var stagingRoot = contractor
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dinext", "Project")
            : Path.GetDirectoryName(output)!;
        var scratch = Directory.CreateDirectory(Path.Combine(stagingRoot, $".dinext-schedule-{Guid.NewGuid():N}"));
        try
        {
            var staged = Path.Combine(scratch.FullName, "schedule.mpp");
            DesktopVersion? writer = null;
            string nativeFormat;
            try
            {
                using var desktop = ProjectDesktop.Start();
                writer = desktop.Version(edition);
                nativeFormat = desktop.WriteAndVerifySchedule(staged, manifest);
            }
            catch (Exception error) when (ProjectDesktop.IsReadFailure(error))
            {
                var mismatch = error as ScheduledMppMismatch;
                var failure = error is InvalidDataException or ScheduledMppMismatch
                    ? error.Message : "Project did not write or verify the schedule.";
                Save(result, new { ScheduledMpp.SchemaVersion, manifest.Kind, manifest.RevisionId,
                    ManifestSha256 = manifestSha256, Writer = writer, Passed = false, Failure = failure,
                    HResult = ProjectDesktop.ErrorCode(error), ComparisonPhase = mismatch?.ComparisonPhase,
                    DifferenceFields = mismatch?.Fields, ProjectStartOffsetMinutes = mismatch?.ProjectStartOffsetMinutes,
                    ProjectFinishOffsetMinutes = mismatch?.ProjectFinishOffsetMinutes });
                Console.Error.WriteLine(failure);
                return 3;
            }

            var artifactSha256 = Digest(staged);
            var stagedReport = Path.Combine(scratch.FullName, "schedule-report.json");
            Save(stagedReport, new { ScheduledMpp.SchemaVersion, manifest.Kind, manifest.RevisionId,
                ManifestSha256 = manifestSha256, ArtifactSha256 = artifactSha256, Writer = writer,
                Passed = true, VerifiedReadOnly = true, ContractorFieldsVerified = contractor,
                NativeFormat = nativeFormat });
            PublishVerified(staged, output);
            try
            {
                PublishVerified(stagedReport, result);
            }
            catch
            {
                if (File.Exists(output) && Digest(output) == artifactSha256)
                    File.Delete(output);
                throw;
            }
            return 0;
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static void PublishVerified(string source, string destination)
    {
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, $".dinext-verified-{Guid.NewGuid():N}");
        try
        {
            File.Copy(source, pending);
            File.Move(pending, destination);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
