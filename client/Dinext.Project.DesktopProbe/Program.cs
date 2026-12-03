using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace Dinext.Project.DesktopProbe;

internal sealed record DesktopVersion(
    int Edition, string Version, string Build, string Architecture, bool EditionConfirmed = false);
internal sealed record WriterReport(int ProtocolVersion, DesktopVersion Writer, string SourceSha256);

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out var edition) || edition is not (2019 or 2021 or 2024) ||
            !((args[0] == "write" && args.Length == 4) || (args[0] == "verify" && args.Length == 5)))
        {
            Console.Error.WriteLine("Usage: write <2019|2021|2024> <fixture.mpp> <writer.json>");
            Console.Error.WriteLine("       verify <2019|2021|2024> <fixture.mpp> <writer.json> <pair.json>");
            return 2;
        }
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("This probe requires Microsoft Project Desktop on interactive Windows.");
            return 2;
        }

        try
        {
            Run(args, edition);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Run(string[] args, int edition)
    {
        var mpp = Path.GetFullPath(args[2]);
        var writerReport = Path.GetFullPath(args[3]);
        if (!string.Equals(Path.GetExtension(mpp), ".mpp", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide an .mpp path.");
        if (!string.Equals(Path.GetExtension(writerReport), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide a .json path for writer evidence.");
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
            return;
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
