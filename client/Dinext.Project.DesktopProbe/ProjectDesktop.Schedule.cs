using System.Globalization;
using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed partial class ProjectDesktop
{
    private static DesktopSchedule ReadSchedule(object project, object[] tasks, object[] resources,
        (string Name, object Calendar)[] calendars, bool includeCalendarExceptionDetails = false)
    {
        var dependencies = new HashSet<DesktopDependency>();
        var assignments = new List<DesktopAssignment>();
        foreach (var task in tasks)
        {
            foreach (var dependency in CollectionItems(Get(task, "TaskDependencies")))
            {
                dependencies.Add(new DesktopDependency(
                    Number(Get(dependency, "From"), "UniqueID"),
                    Number(Get(dependency, "To"), "UniqueID"),
                    Number(dependency, "Type"),
                    Convert.ToDouble(Get(dependency, "Lag"), CultureInfo.InvariantCulture),
                    Number(dependency, "LagType")));
            }
            foreach (var assignment in CollectionItems(Get(task, "Assignments")))
            {
                assignments.Add(new DesktopAssignment(
                    Number(assignment, "UniqueID"),
                    Number(task, "UniqueID"),
                    Number(Get(assignment, "Resource"), "UniqueID"),
                    Convert.ToDouble(Get(assignment, "Units"), CultureInfo.InvariantCulture),
                    Number(assignment, "Work"),
                    Number(assignment, "ActualWork")));
            }
        }

        var resourceRows = resources.Select(resource =>
            new DesktopResource(Number(resource, "UniqueID"), (string)Get(resource, "Name"),
                (string)Get(resource, "BaseCalendar"))).ToArray();
        var baseCalendarNames = CollectionItems(Get(project, "BaseCalendars"))
            .Select(calendar => (string)Get(calendar, "Name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var calendarDays = calendars.SelectMany(calendar => ReadWeekdays(calendar.Calendar, calendar.Name)).ToArray();
        var exceptions = calendars.SelectMany(calendar =>
            ReadCalendarExceptions(calendar.Calendar, calendar.Name, includeCalendarExceptionDetails)).ToArray();
        return new DesktopSchedule(
            Date(project, "StatusDate"),
            tasks.Select(task => ReadScheduleTask(task, baseCalendarNames)).ToArray(),
            dependencies.OrderBy(link => link.FromUniqueId).ThenBy(link => link.ToUniqueId).ToArray(),
            assignments.OrderBy(item => item.UniqueId).ToArray(),
            resourceRows,
            calendarDays,
            exceptions);
    }

    private static DesktopTask ReadScheduleTask(object task, IReadOnlySet<string> baseCalendarNames)
    {
        var manual = (bool)Get(task, "Manual");
        var summary = (bool)Get(task, "Summary");
        var calendar = GetNullable(task, "Calendar") as string;
        return new DesktopTask(
            Number(task, "UniqueID"), (string)Get(task, "Name"), (string)Get(task, "WBS"),
            Number(task, "OutlineLevel"), manual, summary, (bool)Get(task, "Milestone"),
            summary ? null : Number(task, "Type"), summary ? null : (bool)Get(task, "EffortDriven"),
            MppPreview.NormalizeTaskCalendar(calendar, baseCalendarNames),
            ReadNativeTaskSchedule(task, manual),
            new DesktopBaseline(Date(task, "BaselineStart"), Date(task, "BaselineFinish"), ReadNumber(task, "BaselineWork")),
            new DesktopProgress(ReadNumber(task, "Work"), ReadNumber(task, "ActualWork"), ReadNumber(task, "PercentComplete"),
                ReadNumber(task, "PercentWorkComplete"))
            {
                ActualDates = new(ReadActualDate(task, "ActualStart"), ReadActualDate(task, "ActualFinish")),
            },
            new DesktopConstraint(summary ? null : Number(task, "ConstraintType"),
                summary ? null : Date(task, "ConstraintDate"), summary ? null : Date(task, "Deadline")));
    }

    private static DesktopTaskSchedule ReadNativeTaskSchedule(object task, bool manual)
    {
        // Project supplies fallback dates and duration even for an empty manual placeholder.
        if (manual && GetNullable(task, "Placeholder") is true &&
            ReadDraftTaskFields(task) is { StartText: "", FinishText: "", DurationText: "" } &&
            GetNullable(task, "IsStartValid") is false &&
            GetNullable(task, "IsFinishValid") is false &&
            GetNullable(task, "IsDurationValid") is false)
        {
            return new DesktopTaskSchedule(null, null, null, null, null, null);
        }

        return new DesktopTaskSchedule(Date(task, "Start"), Date(task, "Finish"), ReadNumber(task, "Duration"),
            manual ? null : (bool)Get(task, "Critical"),
            manual ? null : ReadNumber(task, "TotalSlack"),
            manual ? null : ReadNumber(task, "FreeSlack"));
    }

    private static IEnumerable<DesktopWeekday> ReadWeekdays(object calendar, string name)
    {
        var weekdays = Get(calendar, "WeekDays");
        for (var day = 1; day <= 7; day++)
        {
            var weekday = Get(weekdays, "Item", day);
            var first = Get(weekday, "Shift1");
            var second = Get(weekday, "Shift2");
            yield return new DesktopWeekday(name, day, (bool)Get(weekday, "Working"),
                Time(first, "Start"), Time(first, "Finish"), Time(second, "Start"), Time(second, "Finish"));
        }
    }

    private static IEnumerable<DesktopCalendarException> ReadCalendarExceptions(object calendar, string name,
        bool includeCalendarExceptionDetails) => CollectionItems(Get(calendar, "Exceptions"))
            .Select(exception => ReadCalendarException(exception, name, includeCalendarExceptionDetails));

    private static DesktopCalendarException ReadCalendarException(object exception, string name, bool includeCalendarExceptionDetails)
    {
        var row = new DesktopCalendarException(
            name, (string)Get(exception, "Name"),
            Date(exception, "Start") ?? throw new InvalidDataException("Project calendar exception has no start."),
            Date(exception, "Finish") ?? throw new InvalidDataException("Project calendar exception has no finish."));
        if (!includeCalendarExceptionDetails)
            return row;

        return row with
        {
            Type = Number(exception, "Type"),
            Occurrences = Number(exception, "Occurrences"),
            Period = Number(exception, "Period"),
            Shifts = ReadCalendarExceptionShifts(exception).ToArray(),
        };
    }

    private static IEnumerable<DesktopCalendarShift> ReadCalendarExceptionShifts(object exception)
    {
        for (var shift = 1; shift <= 5; shift++)
        {
            var interval = Get(exception, $"Shift{shift}");
            var start = ReadDate(GetNullable(interval, "Start"));
            var finish = ReadDate(GetNullable(interval, "Finish"));
            if (start == finish && start.GetValueOrDefault().TimeOfDay == TimeSpan.Zero)
                continue;

            var startMinute = ExactShiftMinute(start);
            var finishMinute = ExactShiftMinute(finish);
            if (start is { } first && finish is { } last && first.Date != last.Date)
                finishMinute = ((last.Date - first.Date).Days == 1 && finishMinute == 0) ? 24 * 60 : null;
            yield return new DesktopCalendarShift(startMinute, finishMinute);
        }
    }

    private static int? ExactShiftMinute(DateTime? time) =>
        time is { } value && value.TimeOfDay.Ticks % TimeSpan.TicksPerMinute == 0 ? value.Hour * 60 + value.Minute : null;

    private static IEnumerable<object> CollectionItems(object items)
    {
        var count = Number(items, "Count");
        for (var index = 1; index <= count; index++)
        {
            if (GetNullable(items, "Item", index) is { } item)
                yield return item;
        }
    }

    private static int Number(object item, string property) =>
        Convert.ToInt32(Get(item, property), CultureInfo.InvariantCulture);

    private static int? ReadNumber(object item, string property)
    {
        var value = GetNullable(item, property);
        return value is null or string ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static DateTime? Date(object item, string property)
    {
        var value = ReadDate(GetNullable(item, property));
        return value is { } date ? date.AddTicks(-(date.Ticks % TimeSpan.TicksPerMinute)) : null;
    }

    private static DateTime? ReadActualDate(object task, string property) =>
        ReadDate(GetNullable(task, property)) is { } date ? DateTime.SpecifyKind(date, DateTimeKind.Unspecified) : null;

    private static int? Time(object item, string property)
    {
        var value = ReadDate(GetNullable(item, property));
        return value is { } date ? date.Hour * 60 + date.Minute : null;
    }
}
