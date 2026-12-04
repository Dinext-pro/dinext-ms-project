using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dinext.Project.DesktopProbe;

internal static partial class Program
{
    [SupportedOSPlatform("windows")]
    private static int Extract(string source, string result, int edition, bool includeTaskText8)
    {
        RequireNew(result);
        var scratch = Directory.CreateTempSubdirectory("dinext-mpp-preview-");
        try
        {
            var copy = Path.Combine(scratch.FullName, "preview.mpp");
            File.Copy(source, copy);
            MppInput input;
            using (var file = File.OpenRead(copy))
                input = MppFileInspector.Inspect(file);
            var sourceSha256 = Digest(copy);
            if (input.Status != "candidate")
            {
                Save(result, new { SchemaVersion = 1, input.Status, input.Format, SourceSha256 = sourceSha256 });
                return 3;
            }

            DesktopVersion? reader = null;
            MppExtraction extraction;
            try
            {
                using var desktop = ProjectDesktop.Start();
                reader = desktop.Version(edition);
                extraction = desktop.ExtractSchedule(copy, Path.GetFileNameWithoutExtension(source), includeTaskText8);
            }
            catch (Exception error) when (ProjectDesktop.IsReadFailure(error))
            {
                Save(result, new
                {
                    SchemaVersion = 1, Status = "desktop_extraction_failed", input.Format, SourceSha256 = sourceSha256,
                    AuthorVersion = (string?)null, Reader = reader, HResult = ProjectDesktop.ErrorCode(error),
                });
                return 3;
            }

            var sourcePreserved = Digest(copy) == sourceSha256;
            var status = "compatibility_review_required";
            if (!sourcePreserved || extraction.Failure is not null)
                status = "desktop_extraction_failed";
            else if (extraction.Issues.Length != 0)
                status = "unsupported_model";
            else if (extraction.ScheduleDifferences.Any(change => change.RequiresReview))
                status = "schedule_review_required";

            Save(result, CreateExtractionReport(status, input.Format, sourceSha256, reader, sourcePreserved, extraction));
            return status == "compatibility_review_required" ? 0 : 3;
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    internal static JsonObject CreateExtractionReport(string status, string? format, string sourceSha256,
        DesktopVersion? reader, bool sourcePreserved, MppExtraction extraction)
    {
        var report = JsonSerializer.SerializeToNode(new
        {
            SchemaVersion = 1, Status = status, Format = format, extraction.NativeFormat, SourceSha256 = sourceSha256,
            AuthorVersion = (string?)null, Reader = reader, ReadOnly = true, InspectionCopyUnchanged = sourcePreserved,
            CalculationBeforeOpen = "manual", CalculationAfterOpen = "explicit",
            extraction.OnOpen, extraction.Recalculated, extraction.Issues, extraction.ScheduleDifferences,
            extraction.Failure, extraction.HResult,
        }, Json)!.AsObject();
        if (extraction.TaskText8 is { } text8)
            report["taskText8"] = JsonSerializer.SerializeToNode(text8, Json);
        return report;
    }
}
