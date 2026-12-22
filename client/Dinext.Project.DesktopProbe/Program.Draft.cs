using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace Dinext.Project.DesktopProbe;

internal static partial class Program
{
    [SupportedOSPlatform("windows")]
    private static int WriteDraft(string manifestPath, string output, string result, int edition)
    {
        if (!Path.GetExtension(manifestPath).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(output).Equals(".mpp", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(result).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Provide a JSON manifest, fresh MPP path, and fresh JSON report.");
        }
        RequireNew(output);
        RequireNew(result);

        var bytes = File.ReadAllBytes(manifestPath);
        var manifestSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        DraftManifest manifest;
        try
        {
            manifest = DraftMpp.Parse(bytes);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            var failure = error is InvalidDataException ? error.Message : "The draft manifest is malformed JSON.";
            Save(result, new { DraftMpp.SchemaVersion, DraftMpp.Kind, ManifestSha256 = manifestSha256, Passed = false, Failure = failure });
            Console.Error.WriteLine(failure);
            return 3;
        }

        var scratch = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(output)!, $".dinext-draft-{Guid.NewGuid():N}"));
        try
        {
            var staged = Path.Combine(scratch.FullName, "draft.mpp");
            DesktopVersion? writer = null;
            DraftVerification verification;
            try
            {
                using var desktop = ProjectDesktop.Start();
                writer = desktop.Version(edition);
                verification = desktop.WriteAndVerifyDraft(staged, manifest);
            }
            catch (Exception error) when (ProjectDesktop.IsReadFailure(error))
            {
                var failure = error is InvalidDataException ? error.Message : "Project did not verify the draft MPP.";
                Save(result, new
                {
                    DraftMpp.SchemaVersion, DraftMpp.Kind, manifest.RevisionId, ManifestSha256 = manifestSha256,
                    Writer = writer, Passed = false, Failure = failure, HResult = ProjectDesktop.ErrorCode(error),
                });
                Console.Error.WriteLine(error);
                return 3;
            }

            var artifactSha256 = Digest(staged);
            File.Move(staged, output);
            try
            {
                Save(result, new
                {
                    DraftMpp.SchemaVersion, DraftMpp.Kind, manifest.RevisionId, ManifestSha256 = manifestSha256,
                    ArtifactSha256 = artifactSha256, Writer = writer, Passed = true, VerifiedReadOnly = true,
                    verification.NativeFormat, verification.Bindings, verification.Written, verification.Reopened,
                });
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
}
