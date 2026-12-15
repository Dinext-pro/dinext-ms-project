using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

using Microsoft.Win32;

namespace Dinext.Project.DesktopProbe;

internal sealed record ScheduleWriteReport(int SchemaVersion, string Kind, Guid RevisionId, string ManifestSha256,
    string ArtifactSha256, DesktopVersion Writer, bool Passed, bool VerifiedReadOnly, bool ContractorFieldsVerified,
    string NativeFormat, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Signature);

internal static class ScheduleVerification
{
    [SupportedOSPlatform("windows")]
    public static bool IsProject2019Installed()
    {
        var registryView = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default;
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, registryView);
        using var office = machine.OpenSubKey(@"SOFTWARE\Microsoft\Office\ClickToRun\Configuration");
        return HasSingle2019Edition(office?.GetValue("ProductReleaseIds") as string);
    }

    public static bool HasSingle2019Edition(string? installedProducts)
    {
        var products = installedProducts?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(product => product.StartsWith("ProjectPro", StringComparison.OrdinalIgnoreCase) ||
                product.StartsWith("ProjectStd", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return products is ["ProjectPro2019Retail" or "ProjectPro2019Volume" or "ProjectStd2019Retail" or "ProjectStd2019Volume"];
    }

    public static string Sign(RSA signer, Guid revisionId, string manifestSha256, string artifactSha256,
        string nativeFormat, DesktopVersion writer, bool contractor)
    {
        var purpose = contractor ? "contractor" : "internal";
        var message = string.Join('\n', $"Dinext {purpose} MPP v1", revisionId.ToString("D"), manifestSha256,
            artifactSha256, nativeFormat, writer.Edition.ToString(CultureInfo.InvariantCulture), writer.Version,
            writer.Build, writer.Architecture, writer.EditionConfirmed ? "true" : "false");
        return Convert.ToBase64String(signer.SignData(Encoding.UTF8.GetBytes(message),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}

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
        var keyPath = Environment.GetEnvironmentVariable(contractor
            ? "DINEXT_MPP_VERIFIER_PRIVATE_KEY_PATH"
            : "DINEXT_MPP_INTERNAL_VERIFIER_PRIVATE_KEY_PATH");
        using var signer = string.IsNullOrWhiteSpace(keyPath) ? null : RSA.Create();
        var returnReference = Environment.GetEnvironmentVariable("DINEXT_MPP_RETURN_REFERENCE");
        var returnPath = Environment.GetEnvironmentVariable("DINEXT_MPP_RETURN_BASELINE_PATH");
        if (returnReference is not null || returnPath is not null)
        {
            if (contractor || signer is null || !Guid.TryParseExact(returnReference, "N", out _) || returnPath is null)
                throw new ArgumentException("A return reference requires a verified internal export and a baseline path.");
            RequireNew(returnPath);
        }
        if (signer is not null)
        {
            if (!ScheduleVerification.IsProject2019Installed())
                throw new InvalidDataException("The verification station must have a single Project 2019 Click-to-Run edition.");
            signer.ImportFromPem(File.ReadAllText(keyPath!));
            if (signer.KeySize < 2048)
                throw new InvalidDataException("The verification key must be RSA with at least 2048 bits.");
        }
        var stagingRoot = contractor || signer is not null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dinext", "Project")
            : Path.GetDirectoryName(output)!;
        var scratch = Directory.CreateDirectory(Path.Combine(stagingRoot, $".dinext-schedule-{Guid.NewGuid():N}"));
        try
        {
            var staged = Path.Combine(scratch.FullName, $"schedule-{Guid.NewGuid():N}.mpp");
            DesktopVersion? writer = null;
            string nativeFormat;
            byte[]? verifiedArtifact;
            MppSourceSnapshot? returnBaseline;
            try
            {
                var timing = new ProbeTiming();
                using var desktop = ProjectDesktop.Start(allowOpenProject: !contractor);
                writer = desktop.Version(edition);
                timing.Mark("start-project");
                (nativeFormat, verifiedArtifact, returnBaseline) = desktop.WriteAndVerifySchedule(
                    staged, manifest, captureVerifiedArtifact: signer is not null, returnReference: returnReference);
            }
            catch (Exception error) when (ProjectDesktop.IsReadFailure(error) &&
                error is not ProjectExchangeBusyException && error.Message != ProjectDesktop.BusyMessage)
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
                ProbeTiming.Failure(error);
                return 3;
            }

            var artifactSha256 = verifiedArtifact is null
                ? Digest(staged)
                : Convert.ToHexString(SHA256.HashData(verifiedArtifact)).ToLowerInvariant();
            string? signature = null;
            if (signer is not null)
            {
                writer = writer with { EditionConfirmed = true };
                signature = ScheduleVerification.Sign(signer, manifest.RevisionId, manifestSha256, artifactSha256,
                    nativeFormat, writer, contractor);
            }
            if (!contractor && verifiedArtifact is not null)
                WriteWorkingDigest(verifiedArtifact);
            if (returnPath is not null)
                Save(returnPath, returnBaseline ?? throw new InvalidDataException("Project did not return a verified baseline."));
            var stagedReport = Path.Combine(scratch.FullName, "schedule-report.json");
            Save(stagedReport, new ScheduleWriteReport(ScheduledMpp.SchemaVersion, manifest.Kind, manifest.RevisionId,
                manifestSha256, artifactSha256, writer, Passed: true, VerifiedReadOnly: true, ContractorFieldsVerified: contractor,
                nativeFormat, signature));
            PublishVerified(staged, output, verifiedArtifact);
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

    [SupportedOSPlatform("windows")]
    private static void WriteWorkingDigest(byte[] artifact)
    {
        var path = Environment.GetEnvironmentVariable("DINEXT_MPP_WORKING_DIGEST_PATH");
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            var digest = Dinext.Project.AddIn.MppCheckpointStorage.ReadContentDigest(artifact);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(Encoding.ASCII.GetBytes(digest));
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException
            or InvalidDataException or CryptographicException)
        {
            Console.Error.WriteLine("The optional working MPP digest could not be written.");
        }
    }

    private static void PublishVerified(string source, string destination, byte[]? verifiedArtifact = null)
    {
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, $".dinext-verified-{Guid.NewGuid():N}");
        try
        {
            if (verifiedArtifact is null)
                File.Copy(source, pending);
            else
            {
                using var buffer = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                buffer.Write(verifiedArtifact);
            }
            File.Move(pending, destination);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
