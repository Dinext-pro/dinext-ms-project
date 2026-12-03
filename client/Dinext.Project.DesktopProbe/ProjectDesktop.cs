using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dinext.Project.DesktopProbe;

[SupportedOSPlatform("windows")]
internal sealed class ProjectDesktop : IDisposable
{
    private const string PredecessorName = "Монтаж";
    private const string SuccessorName = "Проверка";
    private const int NativeMpp = 0;
    private const int NoSave = 0;
    private const int FinishToStart = 1;
    private const int DailyException = 1;
    private readonly dynamic _application;

    private ProjectDesktop(object application)
    {
        _application = application;
    }

    public static ProjectDesktop Start()
    {
        using var current = Process.GetCurrentProcess();
        if (current.SessionId == 0 || !Environment.UserInteractive)
            throw new InvalidOperationException("Run the probe in a licensed interactive Windows desktop session.");
        var processes = Process.GetProcessesByName("WINPROJ");
        try
        {
            if (processes.Any(process => process.SessionId == current.SessionId))
                throw new InvalidOperationException("Close Project before starting a probe.");
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
        var type = Type.GetTypeFromProgID("MSProject.Application", throwOnError: true)!;
        var desktop = new ProjectDesktop(Activator.CreateInstance(type)!);
        try
        {
            desktop._application.Visible = true;
            return desktop;
        }
        catch
        {
            desktop.Dispose();
            throw;
        }
    }

    public DesktopVersion Version(int edition)
    {
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("WINPROJ");
        try
        {
            var project = processes.Single(process => process.SessionId == current.SessionId);
            var module = project.MainModule ?? throw new InvalidOperationException("Unable to locate WINPROJ.");
            var executable = module.FileVersionInfo;
            var build = executable.ProductVersion ?? executable.FileVersion;
            if (string.IsNullOrWhiteSpace(build))
                throw new InvalidOperationException("Unable to identify the installed Project build.");
            using var binary = new FileStream(module.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new PEReader(binary);
            var architecture = reader.PEHeaders.CoffHeader.Machine switch
            {
                Machine.I386 => "x86",
                Machine.Amd64 => "x64",
                Machine.Arm64 => "arm64",
                _ => throw new InvalidOperationException("Unsupported WINPROJ architecture."),
            };
            return new DesktopVersion(edition, Convert.ToString((object)_application.Version, CultureInfo.InvariantCulture)!,
                build, architecture);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    public void Create(string path)
    {
        Confirm((bool)_application.FileNew(), "Create");
        dynamic project = _application.ActiveProject;
        project.ScheduleFromStart = true;
        project.ProjectStart = new DateTime(2027, 3, 5, 9, 0, 0);
        Confirm((bool)_application.OptionsCalendar(
            StartTime: TimeOfDay(9), FinishTime: TimeOfDay(18), HoursPerDay: 8.0, HoursPerWeek: 40.0,
            SetDefaults: false), "Set project options");

        dynamic calendar = project.Calendar;
        calendar.WeekDays[1].Working = false;
        calendar.WeekDays[7].Working = false;
        for (int day = 2; day <= 6; day++)
        {
            dynamic weekday = calendar.WeekDays[day];
            weekday.Working = true;
            weekday.Shift1.Start = TimeOfDay(9);
            weekday.Shift1.Finish = TimeOfDay(13);
            weekday.Shift2.Start = TimeOfDay(14);
            weekday.Shift2.Finish = TimeOfDay(18);
        }
        var holiday = new DateTime(2027, 3, 8);
        calendar.Exceptions.Add(DailyException, holiday, holiday, 1, "Probe holiday");

        dynamic before = project.Tasks.Add(PredecessorName);
        dynamic after = project.Tasks.Add(SuccessorName);
        before.Manual = false;
        after.Manual = false;
        before.Duration = ScheduleProbe.InitialDuration;
        after.Duration = ScheduleProbe.InitialDuration;
        after.TaskDependencies.Add(before, FinishToStart, 0);
        dynamic resource = project.Resources.Add("Probe resource");
        before.Assignments.Add(before.Id, resource.Id, 1.0);

        Recalculate();
        CheckSchedule(afterEdit: false);
        Confirm((bool)_application.FileSaveAs(Name: path, Format: NativeMpp, FormatID: "MSProject.mpp"), "Write MPP");
    }

    public string Open(string path)
    {
        Confirm((bool)_application.FileOpenEx(Name: path, ReadOnly: false), "Open MPP");
        return ScheduleProbe.ReadNativeFormat(_application, path);
    }

    public void Close() => Confirm((bool)_application.FileCloseEx(Save: NoSave), "Close");

    public void Recalculate() => Confirm((bool)_application.CalculateProject(), "Recalculate");

    public void ExtendAndSave()
    {
        _application.ActiveProject.Tasks[1].Duration = ScheduleProbe.EditedDuration;
        Recalculate();
        CheckSchedule(afterEdit: true);
        Confirm((bool)_application.FileSave(), "Save");
    }

    public (DateTime Start, int Duration) CheckSchedule(bool afterEdit)
    {
        dynamic project = _application.ActiveProject;
        dynamic before = project.Tasks[1];
        dynamic after = project.Tasks[2];
        if (project.Tasks.Count != 2 || before.Name != PredecessorName || after.Name != SuccessorName ||
            before.Manual || after.Manual || before.Assignments.Count != 1 || after.TaskDependencies.Count != 1 ||
            after.TaskDependencies[1].Type != FinishToStart || project.Calendar.Exceptions.Count != 1)
        {
            throw new InvalidDataException("The fixture tasks, assignment, dependency or calendar exception changed.");
        }
        DateTime start = Convert.ToDateTime((object)after.Start, CultureInfo.CurrentCulture);
        int duration = Convert.ToInt32((object)before.Duration, CultureInfo.InvariantCulture);
        ScheduleProbe.Check(start, duration, afterEdit);
        return (start, duration);
    }

    private static DateTime TimeOfDay(int hour) => new(1899, 12, 30, hour, 0, 0);

    private static void Confirm(bool success, string operation)
    {
        if (!success) throw new InvalidOperationException($"{operation} did not complete in Project.");
    }

    public void Dispose()
    {
        try
        {
            _application.FileCloseAllEx(Save: NoSave);
        }
        finally
        {
            try { _application.Quit(NoSave); }
            finally { Marshal.FinalReleaseComObject((object)_application); }
        }
    }
}
