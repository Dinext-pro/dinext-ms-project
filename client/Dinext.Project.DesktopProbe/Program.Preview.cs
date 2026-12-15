using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dinext.Project.DesktopProbe;

internal static partial class Program
{
    internal static bool TryReadTaskTextSlot(string[] args, int edition, out int? slot)
    {
        slot = null;
        if (args is ["extract", _, _, _])
            return true;
        if (edition != 2019)
            return false;
        if (args is ["extract", _, _, _, "--task-text8"])
        {
            slot = 8;
            return true;
        }
        if (args is not ["extract", _, _, _, "--task-text-slot", var selected] ||
            !int.TryParse(selected, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 30)
            return false;
        slot = number;
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static int Extract(string source, string result, int edition, int? taskTextSlot, bool legacyText8)
    {
        RequireNew(result);
        var scratch = Directory.CreateTempSubdirectory("dinext-mpp-preview-");
        try
        {
            var copy = Path.Combine(scratch.FullName, $"preview-{Guid.NewGuid():N}.mpp");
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
                var timing = new ProbeTiming();
                using var desktop = ProjectDesktop.Start(allowOpenProject: edition == 2019 && taskTextSlot is null);
                reader = desktop.Version(edition) with {
                    EditionConfirmed = edition == 2019 && ScheduleVerification.IsProject2019Installed(),
                };
                timing.Mark("start-project");
                extraction = desktop.ExtractSchedule(copy, Path.GetFileNameWithoutExtension(source), taskTextSlot);
            }
            catch (Exception error) when (ProjectDesktop.IsReadFailure(error) &&
                error is not ProjectExchangeBusyException && error.Message != ProjectDesktop.BusyMessage)
            {
                ProbeTiming.Failure(error);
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

            Save(result, CreateExtractionReport(status, input.Format, sourceSha256, reader, sourcePreserved,
                extraction, legacyText8));
            return status == "compatibility_review_required" ? 0 : 3;
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    internal static JsonObject CreateExtractionReport(string status, string? format, string sourceSha256,
        DesktopVersion? reader, bool sourcePreserved, MppExtraction extraction, bool legacyText8 = false)
    {
        var report = JsonSerializer.SerializeToNode(new
        {
            SchemaVersion = 1, Status = status, Format = format, extraction.NativeFormat, SourceSha256 = sourceSha256,
            AuthorVersion = (string?)null, Reader = reader, ReadOnly = true, InspectionCopyUnchanged = sourcePreserved,
            CalculationBeforeOpen = "manual", CalculationAfterOpen = "explicit",
            extraction.OnOpen, extraction.Recalculated, extraction.Issues, extraction.ScheduleDifferences,
            extraction.Failure, extraction.HResult,
        }, Json)!.AsObject();
        if (extraction.TaskText is { } text)
        {
            if (legacyText8)
                report["taskText8"] = JsonSerializer.SerializeToNode(new { text.OnOpen, text.Recalculated }, Json);
            else
                report["taskText"] = JsonSerializer.SerializeToNode(text, Json);
        }
        if (extraction.ReturnReference is { } reference)
            report["returnReference"] = reference;
        return report;
    }
}
