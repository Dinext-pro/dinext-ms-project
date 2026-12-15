using System.Reflection;
using System.Runtime.InteropServices;
using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed partial class ProjectDesktop
{
    public MppExtraction ExtractSchedule(string copyPath, string title, int? taskTextSlot)
    {
        var timing = new ProbeTiming();
        var calculationMode = Get(_application, "Calculation");
        Set(_application, "Calculation", ManualCalculation);
        try
        {
            var project = OpenWorkingProject(copyPath);
            timing.Mark("open-source");
            var nativeFormat = ScheduleProbe.ReadNativeFormat(_application, copyPath);
            var savedText = CreateTaskTextCapture(taskTextSlot);
            var (onOpen, issues) = ReadSourceSnapshot(project, title, savedText);
            var returnReference = ReadReturnReference(project);
            timing.Mark("read-saved-schedule");
            try
            {
                RecalculateWorkingProject();
                var calculatedText = CreateTaskTextCapture(taskTextSlot);
                var (recalculated, computedIssues) = ReadSourceSnapshot(project, title, calculatedText);
                timing.Mark("read-recalculated-schedule");
                var reportIssues = issues.Concat(computedIssues)
                    .Concat(MppPreview.CheckRecalculatedInputs(onOpen, recalculated)).Distinct().ToArray();
                return new MppExtraction(nativeFormat, onOpen, recalculated, reportIssues,
                    MppPreview.CompareSchedules(onOpen.Model, recalculated.Model),
                    TaskText: savedText is { } saved && calculatedText is { } calculated
                        ? new("pjTask" + saved.Property, saved.Values, calculated.Values) : null,
                    ReturnReference: returnReference);
            }
            catch (Exception error) when (IsReadFailure(error) && error is not ProjectExchangeBusyException)
            {
                return new MppExtraction(nativeFormat, onOpen, null, issues, [],
                    "desktop_recalculation_incomplete", ErrorCode(error));
            }
        }
        finally
        {
            try { Set(_application, "Calculation", calculationMode); }
            finally { CloseWorkingProject(); }
        }
    }

    private static (string Property, Dictionary<int, string> Values)? CreateTaskTextCapture(int? slot) =>
        slot is int number ? (FormattableString.Invariant($"Text{number}"), new Dictionary<int, string>()) : null;

    private static (MppSourceSnapshot Snapshot, MppPreviewIssue[] Issues) ReadSourceSnapshot(
        object project, string title, (string Property, Dictionary<int, string> Values)? taskText = null,
        bool allowUnscheduledRoots = false)
    {
        var tasks = CollectionItems(Get(project, "Tasks")).ToArray();
        var resources = CollectionItems(Get(project, "Resources")).ToArray();
        var projectCalendar = Get(project, "Calendar");
        var projectCalendarName = (string)Get(projectCalendar, "Name");
        var referencedCalendars = tasks.Select(task => GetNullable(task, "Calendar") as string)
            .Concat(resources.Select(resource => (string)Get(resource, "BaseCalendar")))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var calendars = CollectionItems(Get(project, "BaseCalendars"))
            .Select(calendar => (Name: (string)Get(calendar, "Name"), Calendar: calendar))
            .Where(calendar => !StringComparer.OrdinalIgnoreCase.Equals(calendar.Name, projectCalendarName) &&
                referencedCalendars.Contains(calendar.Name))
            .Prepend((projectCalendarName, projectCalendar)).ToArray();
        var model = ReadSchedule(project, tasks, resources, calendars, includeCalendarExceptionDetails: true);
        if (taskText is { } capture)
        {
            for (var index = 0; index < tasks.Length; index++)
            {
                var task = model.Tasks[index];
                var native = tasks[index];
                var code = GetNullable(native, capture.Property);
                if (code is not (string or null) || !capture.Values.TryAdd(task.UniqueId, (string?)code ?? ""))
                    throw new InvalidDataException($"Project did not return one {capture.Property} value for each task UID.");
            }
        }
        var issues = MppPreview.CheckStructure(model, allowUnscheduledRoots).ToList();

        var position = new List<MppTaskPosition>(tasks.Length);
        var taskRows = model.Tasks.ToLookup(task => task.UniqueId);
        foreach (var (nativeTask, task) in tasks.Zip(model.Tasks))
        {
            var parent = task.OutlineLevel > 1 ? GetNullable(nativeTask, "OutlineParent") : null;
            var parentId = parent is not null ? Number(parent, "UniqueID") : (int?)null;
            if (task.OutlineLevel > 1 && (parentId is null ||
                !taskRows[parentId.Value].Any(row => row.Summary && row.OutlineLevel == task.OutlineLevel - 1)))
            {
                issues.Add(new("unresolved_outline_parent", TaskUniqueId: task.UniqueId));
            }
            position.Add(new(task.UniqueId, Number(nativeTask, "ID"), parentId));
            InspectTaskFeatures(nativeTask, task, issues);
        }

        foreach (var (nativeResource, resource) in resources.Zip(model.Resources))
        {
            if (Number(nativeResource, "Type") != 0)
                issues.Add(new("unsupported_resource_type", ResourceUniqueId: resource.UniqueId));
            else
                InspectResourceCalendar(nativeResource, resource, model, issues);
        }
        foreach (var (name, calendar) in calendars)
            InspectCalendarFeatures(calendar, name, issues);

        if (Number(Get(project, "Subprojects"), "Count") != 0)
            issues.Add(new("subprojects"));
        var scheduleFromStart = (bool)Get(project, "ScheduleFromStart");
        if (!scheduleFromStart)
            issues.Add(new("schedule_from_finish"));

        var snapshot = new MppSourceSnapshot(title, Date(project, "ProjectStart"), Date(project, "ProjectFinish"),
            scheduleFromStart, projectCalendarName, model, position.ToArray());
        return (snapshot, issues.Distinct().ToArray());
    }

    private static void InspectTaskFeatures(object task, DesktopTask model, List<MppPreviewIssue> issues)
    {
        var uid = model.UniqueId;
        if (model.Manual)
        {
            var startValid = GetNullable(task, "IsStartValid") as bool?;
            var finishValid = GetNullable(task, "IsFinishValid") as bool?;
            var durationValid = GetNullable(task, "IsDurationValid") as bool?;
            if (startValid is not true || finishValid is not true || durationValid is not true)
                issues.AddRange(MppPreview.CheckManualScheduleText(ReadDraftTaskFields(task),
                    startValid, finishValid, durationValid));
        }
        if (Get(task, "ExternalTask") is true)
            issues.Add(new("external_task", TaskUniqueId: uid));
        if (Get(task, "Recurring") is true)
            issues.Add(new("recurring_task", TaskUniqueId: uid));
        if (Get(task, "Active") is false)
            issues.Add(new("inactive_task", TaskUniqueId: uid));
        if (Get(task, "IgnoreResourceCalendar") is true)
            issues.Add(new("ignores_resource_calendar", TaskUniqueId: uid));
        if (Number(Get(task, "SplitParts"), "Count") > 1)
            issues.Add(new("split_task", TaskUniqueId: uid));
        if (ReadNumber(task, "LevelingDelay") is not (null or 0))
            issues.Add(new("leveling_delay", TaskUniqueId: uid));
        for (var baseline = 1; baseline <= 10; baseline++)
        {
            if (Date(task, $"Baseline{baseline}Start") is not null || Date(task, $"Baseline{baseline}Finish") is not null)
            {
                issues.Add(new("additional_baseline", TaskUniqueId: uid));
                break;
            }
        }
        foreach (var assignment in CollectionItems(Get(task, "Assignments")))
        {
            if (Number(assignment, "WorkContour") != 0)
                issues.Add(new("assignment_work_contour", TaskUniqueId: uid, AssignmentUniqueId: Number(assignment, "UniqueID")));
        }
    }

    private static void InspectCalendarFeatures(object calendar, string name, List<MppPreviewIssue> issues)
    {
        if (Number(Get(calendar, "WorkWeeks"), "Count") > 1)
            issues.Add(new("additional_work_weeks", Calendar: name));
        var weekdays = Get(calendar, "WeekDays");
        for (var day = 1; day <= 7; day++)
        {
            var weekday = Get(weekdays, "Item", day);
            if (HasWorkingShift(weekday, firstShift: 3))
                issues.Add(new("additional_work_shifts", Calendar: name));
        }
        foreach (var exception in CollectionItems(Get(calendar, "Exceptions")))
        {
            var row = ReadCalendarException(exception, name, includeCalendarExceptionDetails: true);
            if (MppPreview.CheckCalendarException(row, Number(exception, "Index")) is { } issue)
                issues.Add(issue);
        }
    }

    private static bool HasWorkingShift(object day, int firstShift)
    {
        for (var shift = firstShift; shift <= 5; shift++)
        {
            var interval = Get(day, $"Shift{shift}");
            if (Time(interval, "Start") != Time(interval, "Finish"))
                return true;
        }
        return false;
    }

    private static void InspectResourceCalendar(object nativeResource, DesktopResource resource,
        DesktopSchedule model, List<MppPreviewIssue> issues)
    {
        var name = resource.BaseCalendar;
        var calendar = Get(nativeResource, "Calendar");
        var baseDays = model.Weekdays.Where(day => day.Calendar.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(day => day with { Calendar = name });
        var baseExceptions = model.Exceptions.Where(exception => exception.Calendar.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(exception => exception with { Calendar = name }).ToHashSet();
        if (!ReadWeekdays(calendar, name).SequenceEqual(baseDays) ||
            ReadCalendarExceptions(calendar, name, includeCalendarExceptionDetails: true)
                .Any(exception => !baseExceptions.Contains(exception)))
        {
            issues.Add(new("resource_calendar_override", ResourceUniqueId: resource.UniqueId, Calendar: name));
        }
        InspectCalendarFeatures(calendar, name, issues);
    }

    public static bool IsReadFailure(Exception error) =>
        error is InvalidDataException or InvalidOperationException or COMException or MissingMemberException or TargetInvocationException;

    public static string ErrorCode(Exception error) => $"0x{(error.InnerException as COMException ?? error).HResult:X8}";
}
