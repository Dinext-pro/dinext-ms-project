using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed record TaskDates(int UniqueId, DateTime? Start, DateTime? Finish);

[SupportedOSPlatform("windows")]
internal sealed partial class ProjectDesktop : IDisposable
{
    internal const string BusyMessage = "Close Project before starting a probe.";
    private const string PredecessorName = "Монтаж";
    private const string SuccessorName = "Проверка";
    private const int NativeMpp = 0;
    private const int NoSave = 0;
    private const int ManualCalculation = 0;
    private const int FinishToStart = 1;
    private const int DailyException = 1;
    private readonly object _application;
    private readonly ExchangeProjectWindow? _exchangeWindow;
    private readonly object? _originalWindow;
    private object? _workingProject;

    private ProjectDesktop(object application, ExchangeProjectWindow? exchangeWindow = null, object? originalWindow = null)
    {
        _application = application;
        _exchangeWindow = exchangeWindow;
        _originalWindow = originalWindow;
    }

    public static ProjectDesktop Start(bool allowOpenProject = false)
    {
        using var current = Process.GetCurrentProcess();
        if (current.SessionId == 0 || !Environment.UserInteractive)
            throw new InvalidOperationException("Run the probe in a licensed interactive Windows desktop session.");
        var processes = Process.GetProcessesByName("WINPROJ");
        try
        {
            var local = processes.Where(process => process.SessionId == current.SessionId).ToArray();
            if (local.Length != 0)
            {
                if (!allowOpenProject || local.Length != 1)
                    throw new InvalidOperationException(BusyMessage);
                return BorrowOpenProject(local[0]);
            }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
        var type = Type.GetTypeFromProgID("MSProject.Application", throwOnError: true)!;
        var desktop = new ProjectDesktop(Activator.CreateInstance(type)!);
        try
        {
            Set(desktop._application, "Visible", true);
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
            return new DesktopVersion(edition, Convert.ToString(Get(_application, "Version"), CultureInfo.InvariantCulture)!,
                build, architecture);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    public void Create(string path)
    {
        var project = CreatePlan();
        var tasks = Get(project, "Tasks");
        var before = Call(tasks, "Add", PredecessorName)!;
        var after = Call(tasks, "Add", SuccessorName)!;
        Set(before, "Manual", false);
        Set(after, "Manual", false);
        Set(before, "Duration", ScheduleProbe.InitialDuration);
        Set(after, "Duration", ScheduleProbe.InitialDuration);
        Call(Get(after, "TaskDependencies"), "Add", before, FinishToStart, 0);
        var resource = Call(Get(project, "Resources"), "Add", "Probe resource")!;
        Call(Get(before, "Assignments"), "Add", Get(before, "ID"), Get(resource, "ID"), 1.0);

        Recalculate();
        CheckSchedule(afterEdit: false);
        SaveNative(path);
    }

    private object CreatePlan()
    {
        Confirm(Call(_application, "FileNew"), "Create");
        var project = Get(_application, "ActiveProject");
        Set(project, "ScheduleFromStart", true);
        Set(project, "ProjectStart", new DateTime(2027, 3, 5, 9, 0, 0));
        Confirm(CallNamed(_application, "OptionsCalendar", [TimeOfDay(9), TimeOfDay(18), 8.0, 40.0, false],
            ["StartTime", "FinishTime", "HoursPerDay", "HoursPerWeek", "SetDefaults"]), "Set project options");

        var calendar = Get(project, "Calendar");
        var weekdays = Get(calendar, "WeekDays");
        Set(Get(weekdays, "Item", 1), "Working", false);
        Set(Get(weekdays, "Item", 7), "Working", false);
        for (int day = 2; day <= 6; day++)
        {
            var weekday = Get(weekdays, "Item", day);
            Set(weekday, "Working", true);
            var morning = Get(weekday, "Shift1");
            Set(morning, "Start", TimeOfDay(9));
            Set(morning, "Finish", TimeOfDay(13));
            var afternoon = Get(weekday, "Shift2");
            Set(afternoon, "Start", TimeOfDay(14));
            Set(afternoon, "Finish", TimeOfDay(18));
        }
        var holiday = new DateTime(2027, 3, 8);
        Call(Get(calendar, "Exceptions"), "Add", DailyException, holiday, holiday, 1, "Probe holiday");
        return project;
    }

    private void SaveNative(string path)
    {
        Confirm(CallNamed(_application, "FileSaveAs", [path, NativeMpp, "MSProject.mpp"],
            ["Name", "Format", "FormatID"]), "Write MPP");
    }

    public string Open(string path)
    {
        Confirm(Call(_application, "FileOpenEx", path, false), "Open MPP");
        return ScheduleProbe.ReadNativeFormat(_application, path);
    }

    public (TaskDates[] OnOpen, TaskDates[] Recalculated) InspectDates(string copyPath)
    {
        var calculationMode = Get(_application, "Calculation");
        Set(_application, "Calculation", ManualCalculation);
        try
        {
            Confirm(CallNamed(_application, "FileOpenEx", [copyPath, true, true, true],
                ["Name", "ReadOnly", "NoAuto", "DoNotLoadFromEnterprise"]), "Open read-only MPP");
            try
            {
                ScheduleProbe.ReadNativeFormat(_application, copyPath);
                var onOpen = ReadTaskDates();
                Recalculate();
                return (onOpen, ReadTaskDates());
            }
            finally
            {
                Close();
            }
        }
        finally
        {
            Set(_application, "Calculation", calculationMode);
        }
    }

    private TaskDates[] ReadTaskDates()
    {
        var tasks = Get(Get(_application, "ActiveProject"), "Tasks");
        var count = (int)Get(tasks, "Count");
        var dates = new List<TaskDates>(count);
        for (var index = 1; index <= count; index++)
        {
            if (GetNullable(tasks, "Item", index) is { } task)
            {
                dates.Add(new TaskDates((int)Get(task, "UniqueID"),
                    ReadDate(GetNullable(task, "Start")), ReadDate(GetNullable(task, "Finish"))));
            }
        }
        return dates.ToArray();
    }

    private static DateTime? ReadDate(object? value)
    {
        if (value is DateTime date)
            return date;
        return value is string text && DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out date)
            ? date : null;
    }

    public void Close() => Confirm(Call(_application, "FileCloseEx", NoSave), "Close");

    public void Recalculate() => Confirm(Call(_application, "CalculateProject"), "Recalculate");

    public void ExtendAndSave()
    {
        var project = Get(_application, "ActiveProject");
        Set(Get(Get(project, "Tasks"), "Item", 1), "Duration", ScheduleProbe.EditedDuration);
        Recalculate();
        CheckSchedule(afterEdit: true);
        Confirm(Call(_application, "FileSave"), "Save");
    }

    public (DateTime Start, int Duration) CheckSchedule(bool afterEdit)
    {
        var project = Get(_application, "ActiveProject");
        var tasks = Get(project, "Tasks");
        var before = Get(tasks, "Item", 1);
        var after = Get(tasks, "Item", 2);
        var dependencies = Get(after, "TaskDependencies");
        if ((int)Get(tasks, "Count") != 2 ||
            !Equals(Get(before, "Name"), PredecessorName) || !Equals(Get(after, "Name"), SuccessorName) ||
            (bool)Get(before, "Manual") || (bool)Get(after, "Manual") ||
            (int)Get(Get(before, "Assignments"), "Count") != 1 || (int)Get(dependencies, "Count") != 1 ||
            (int)Get(Get(dependencies, "Item", 1), "Type") != FinishToStart ||
            (int)Get(Get(Get(project, "Calendar"), "Exceptions"), "Count") != 1)
        {
            throw new InvalidDataException("The fixture tasks, assignment, dependency or calendar exception changed.");
        }
        DateTime start = Convert.ToDateTime(Get(after, "Start"), CultureInfo.CurrentCulture);
        int duration = Convert.ToInt32(Get(before, "Duration"), CultureInfo.InvariantCulture);
        ScheduleProbe.Check(start, duration, afterEdit);
        return (start, duration);
    }

    private static string TimeOfDay(int hour) => new TimeOnly(hour, 0).ToString("t", CultureInfo.CurrentCulture);

    private static void Confirm(object? result, string operation)
    {
        if (result is not true) throw new InvalidOperationException($"{operation} did not complete in Project.");
    }

    public void Dispose()
    {
        try
        {
            if (_exchangeWindow is null)
                Call(_application, "Quit", NoSave);
            else
            {
                try { CloseWorkingProject(); }
                finally
                {
                    if (_originalWindow is not null && !ReferenceEquals(_originalWindow, Get(_application, "ActiveWindow")))
                        Call(_originalWindow, "Activate");
                }
            }
        }
        finally
        {
            _exchangeWindow?.Dispose();
            Marshal.FinalReleaseComObject(_application);
        }
    }
}
