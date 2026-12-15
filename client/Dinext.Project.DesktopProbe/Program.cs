using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace Dinext.Project.DesktopProbe;

internal sealed record DesktopVersion(
    int Edition, string Version, string Build, string Architecture, bool EditionConfirmed = false);
internal sealed record WriterReport(int ProtocolVersion, DesktopVersion Writer, string SourceSha256);

internal static partial class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["watch-exchange-window", var owner, var window, var marker] && OperatingSystem.IsWindows())
            return ExchangeProjectWindow.Watch(owner, window, marker);
        if (args is ["working-content-sha256", var path] && OperatingSystem.IsWindows())
            return PrintWorkingContentSha256(path);

        int? taskTextSlot = null;
        if (args.Length < 2 || !int.TryParse(args[1], out var edition) || edition is not (2019 or 2021 or 2024) ||
            !((args[0] is "write" or "write-f14" or "inspect" && args.Length == 4) ||
              (args[0] is "verify" or "verify-f14" or "write-draft" && args.Length == 5) ||
              TryReadTaskTextSlot(args, edition, out taskTextSlot) ||
              (args[0] is "export-schedule" or "export-contractor" && edition == 2019 && args.Length == 5)))
        {
            Console.Error.WriteLine("Usage: write <2019|2021|2024> <fixture.mpp> <writer.json>");
            Console.Error.WriteLine("       verify <2019|2021|2024> <fixture.mpp> <writer.json> <pair.json>");
            Console.Error.WriteLine("       write-f14 <2019|2021|2024> <fixture.mpp> <writer.json>");
            Console.Error.WriteLine("       verify-f14 <2019|2021|2024> <fixture.mpp> <writer.json> <pair.json>");
            Console.Error.WriteLine("       inspect <2019|2021|2024> <source.mpp> <inspection.json>");
            Console.Error.WriteLine("       extract <2019|2021|2024> <source.mpp> <preview.json>");
            Console.Error.WriteLine("       extract 2019 <source.mpp> <preview.json> --task-text8");
            Console.Error.WriteLine("       extract 2019 <source.mpp> <preview.json> --task-text-slot <1–30>");
            Console.Error.WriteLine("       write-draft <2019|2021|2024> <manifest.json> <fresh.mpp> <report.json>");
            Console.Error.WriteLine("       export-schedule 2019 <manifest.json> <fresh.mpp> <report.json>");
            Console.Error.WriteLine("       export-contractor 2019 <manifest.json> <fresh.mpp> <report.json>");
            Console.Error.WriteLine("       working-content-sha256 <source.mpp>");
            return 2;
        }
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("This probe requires Microsoft Project Desktop on interactive Windows.");
            return 2;
        }

        try
        {
            return Run(args, edition, taskTextSlot);
        }
        catch (ProjectExchangeBusyException error)
        {
            Console.Error.WriteLine(error.Message);
            ProbeTiming.Failure(error);
            return 4;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            ProbeTiming.Failure(error);
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int PrintWorkingContentSha256(string path)
    {
        try
        {
            Console.WriteLine(Dinext.Project.AddIn.MppCheckpointStorage.ReadContentDigest(File.ReadAllBytes(path)));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int Run(string[] args, int edition, int? taskTextSlot)
    {
        if (args[0] == "write-draft")
            return WriteDraft(Path.GetFullPath(args[2]), Path.GetFullPath(args[3]), Path.GetFullPath(args[4]), edition);
        if (args[0] is "export-schedule" or "export-contractor")
            return WriteSchedule(Path.GetFullPath(args[2]), Path.GetFullPath(args[3]), Path.GetFullPath(args[4]),
                edition, args[0] == "export-contractor" ? ScheduledMpp.ContractorKind : ScheduledMpp.Kind);
        var mpp = Path.GetFullPath(args[2]);
        var writerReport = Path.GetFullPath(args[3]);
        if (!string.Equals(Path.GetExtension(mpp), ".mpp", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide an .mpp path.");
        if (!string.Equals(Path.GetExtension(writerReport), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide a .json report path.");
        if (args[0] == "inspect")
            return Inspect(mpp, writerReport, edition);
        if (args[0] == "extract")
            return Extract(mpp, writerReport, edition, taskTextSlot, legacyText8: args.Length == 5);
        if (args[0] == "write-f14")
            return WriteF14(mpp, writerReport, edition);
        if (args[0] == "verify-f14")
            return VerifyF14(mpp, writerReport, Path.GetFullPath(args[4]), edition);
        if (args[0] == "write")
        {
            RequireNew(mpp);
            RequireNew(writerReport);
            DesktopVersion writer;
            using (var desktop = ProjectDesktop.Start())
            {
                desktop.Create(mpp);
                writer = desktop.Version(edition);
            }
            ConfirmObservation($"Confirm the Project {edition} edition shown under File → Account on this station [y/N].");
            Save(writerReport, new WriterReport(1, writer with { EditionConfirmed = true }, Digest(mpp)));
            return 0;
        }

        var result = Path.GetFullPath(args[4]);
        RequireNew(result);
        var evidence = JsonSerializer.Deserialize<WriterReport>(File.ReadAllBytes(writerReport), Json)
            ?? throw new InvalidDataException("Writer evidence is empty.");
        if (evidence.ProtocolVersion != 1 || evidence.Writer is not { EditionConfirmed: true } ||
            Digest(mpp) != evidence.SourceSha256)
            throw new InvalidDataException("This file does not match the writer evidence.");
        var scratch = Directory.CreateTempSubdirectory("dinext-mpp-");
        try
        {
            var copy = Path.Combine(scratch.FullName, "verification.mpp");
            File.Copy(mpp, copy);
            DesktopVersion reader;
            string nativeFormat;
            DateTime initialStart;
            DateTime reopenedStart;
            int duration;
            using (var desktop = ProjectDesktop.Start())
            {
                nativeFormat = desktop.Open(copy);
                reader = desktop.Version(edition);
                desktop.Recalculate();
                (initialStart, _) = desktop.CheckSchedule(afterEdit: false);
                desktop.ExtendAndSave();
                desktop.Close();
                desktop.Open(copy);
                (reopenedStart, duration) = desktop.CheckSchedule(afterEdit: true);
            }
            ConfirmObservation(
                $"Confirm Project {edition} as shown under File → Account, a clean installation without Dinext, and no recovery or conversion prompts [y/N].");
            Save(result, new
            {
                evidence.ProtocolVersion, evidence.Writer, Reader = reader with { EditionConfirmed = true },
                evidence.SourceSha256, nativeFormat,
                InitialSuccessorStart = initialStart.ToString("s", CultureInfo.InvariantCulture),
                ReopenedSuccessorStart = reopenedStart.ToString("s", CultureInfo.InvariantCulture),
                ReopenedDurationMinutes = duration,
                CleanDesktopConfirmed = true,
                NoRecoveryOrConversionConfirmed = true,
            });
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static int Inspect(string source, string result, int edition)
    {
        RequireNew(result);
        var scratch = Directory.CreateTempSubdirectory("dinext-mpp-inspect-");
        try
        {
            var copy = Path.Combine(scratch.FullName, "inspection.mpp");
            File.Copy(source, copy);
            MppInput input;
            using (var file = File.OpenRead(copy))
                input = MppFileInspector.Inspect(file);
            var sourceSha256 = Digest(copy);
            if (input.Status != "candidate")
            {
                Save(result, new { input.Status, input.Format, SourceSha256 = sourceSha256 });
                return 3;
            }

            using var desktop = ProjectDesktop.Start();
            var reader = desktop.Version(edition);
            try
            {
                var (onOpen, recalculated) = desktop.InspectDates(copy);
                Save(result, new
                {
                    Status = "compatibility_review_required", input.Format, SourceSha256 = sourceSha256,
                    AuthorVersion = (string?)null, Reader = reader, OnOpen = onOpen, Recalculated = recalculated,
                });
                return 0;
            }
            catch (TargetInvocationException error) when (error.InnerException is COMException comError)
            {
                Save(result, new
                {
                    Status = "desktop_open_failed", input.Format, SourceSha256 = sourceSha256,
                    Reader = reader, HResult = $"0x{comError.HResult:X8}",
                });
                return 3;
            }
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static void ConfirmObservation(string prompt)
    {
        Console.WriteLine(prompt);
        if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The operator did not confirm the observation.");
    }

    private static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    private static void RequireNew(string path)
    {
        if (File.Exists(path)) throw new IOException($"Output already exists: {path}");
    }

    private static void Save<T>(string path, T report)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        JsonSerializer.Serialize(file, report, Json);
    }
}
