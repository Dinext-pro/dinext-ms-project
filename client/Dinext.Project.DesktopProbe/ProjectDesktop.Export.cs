using System.Globalization;
using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed partial class ProjectDesktop
{
    private const string ReturnPrefix = "Dinext-MPP:";
    private const string ReturnField = "Text30";

    private static object? ReturnValue(object project) => GetNullable(Get(project, "ProjectSummaryTask"), ReturnField);

    private static string? ReadReturnReference(object project)
    {
        if (ReturnValue(project) is string value && value.StartsWith(ReturnPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(value[ReturnPrefix.Length..], "N", out var reference))
            return reference.ToString("N");
        return null;
    }

    public (string Format, byte[]? VerifiedArtifact, MppSourceSnapshot? ReturnBaseline) WriteAndVerifySchedule(
        string path, ScheduledMppManifest manifest, bool captureVerifiedArtifact, string? returnReference = null)
    {
        var timing = new ProbeTiming();
        var snapshot = manifest.Snapshot;
        var projectStart = snapshot.ProjectStart!.Value;
        var project = CreateWorkingProject();
        var calculationMode = Get(_application, "Calculation");
        Set(_application, "Calculation", ManualCalculation);
        try
        {
            // Calculate explicitly once the working copy has all tasks and assignments.
            if (CollectionItems(Get(project, "Tasks")).Any() || CollectionItems(Get(project, "Resources")).Any() ||
                Number(Get(project, "Subprojects"), "Count") != 0)
                throw new InvalidDataException("The new Project document already contains data.");

            Set(project, "RemoveFileProperties", true);
            Set(project, "ScheduleFromStart", true);
            ConfigureScheduleCalendars(project, snapshot);
            Set(project, "ProjectStart", projectStart);
            if (snapshot.Model.StatusDate is { } statusDate)
                Set(project, "StatusDate", statusDate);
            Set(DocumentTitle(project), "Value", snapshot.Title);
            Confirm(CallWorkingProjectNamed("OptionsSchedule", [false, false, false, false, false, false, true, false],
                ["StartOnCurrentDate", "AutoLink", "AutoSplit", "AutoTrack", "NewTasksEstimated", "SetDefaults", "HonorConstraints", "ScheduleMessages"]),
                "Set schedule options");
            Confirm(CallWorkingProjectNamed("OptionsGeneralEx", ["0", "0", false],
                ["StandardRate", "OvertimeRate", "SetDefaults"]), "Clear pay rate defaults in the exported document");

            var tasks = CreateScheduleTasks(project, snapshot);
            foreach (var link in snapshot.Model.Dependencies)
            {
                // A day-formatted string can round the minute value. Set the unit with zero, then write the exact minutes.
                var formattedMinutes = link.LagUnit == MppPreview.WorkingDays ? 0 : link.LagMinutes;
                var lag = (string?)Call(_application, "DurationFormat", Math.Abs(formattedMinutes), link.LagUnit)
                    ?? throw new InvalidOperationException("Project did not format the dependency lag.");
                if (formattedMinutes < 0)
                    lag = "-" + lag;
                var dependency = Call(Get(tasks[link.ToUniqueId], "TaskDependencies"), "Add", tasks[link.FromUniqueId], link.Type, lag);
                if (formattedMinutes != link.LagMinutes)
                    Set(dependency ?? throw new InvalidOperationException("Project did not create the dependency."),
                        "Lag", checked((int)link.LagMinutes));
            }

            var assignments = CreateScheduleAssignments(project, snapshot.Model, tasks);
            RecalculateWorkingProject();
            SetScheduleProgress(snapshot.Model, tasks, assignments);
            if (Date(project, "ProjectStart") != projectStart)
                Confirm(CallWorkingProjectNamed("ProjectSummaryInfo", [projectStart], ["Start"]), "Set the configured project start");
            RecalculateWorkingProject();
            timing.Mark("populate-schedule");
            var customProperties = Get(project, "CustomDocumentProperties");
            foreach (var property in CollectionItems(customProperties).Reverse().ToArray())
                Call(property, "Delete");
            if (returnReference is not null)
                Set(Get(project, "ProjectSummaryTask"), ReturnField, ReturnPrefix + returnReference);
            RequireWorkingProject();
            SaveNative(path);
            CloseWorkingProject();
            timing.Mark("save-project");

            // A signed release uses the bytes held unchanged throughout the native verification.
            using var pinned = captureVerifiedArtifact ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;

            project = OpenWorkingProject(path);
            timing.Mark("reopen-project");
            var format = ScheduleProbe.ReadNativeFormat(_application, path);
            if (Get(project, "RemoveFileProperties") is not true)
                throw new InvalidDataException("Project did not retain the document privacy settings.");

            ScheduledMpp.AssertPreserved(snapshot, ReadExportSchedule(project), beforeCalculation: true, "on reopening", manifest.DateOnly);
            timing.Mark("verify-saved-schedule");
            RecalculateWorkingProject();
            var verified = ReadExportSchedule(project);
            ScheduledMpp.AssertPreserved(snapshot, verified, beforeCalculation: false, "after recalculation", manifest.DateOnly);
            VerifyApprovedExportFields(project, returnReference);
            timing.Mark("verify-recalculated-schedule");
            if (pinned is null)
                return (format, null, null);
            if (pinned.Length is <= 0 or > 10 * 1024 * 1024)
                throw new InvalidDataException("The verified MPP exceeds the supported upload size.");
            var artifact = new byte[pinned.Length];
            pinned.ReadExactly(artifact);
            return (format, artifact, returnReference is null ? null : verified);
        }
        finally
        {
            try { Set(_application, "Calculation", calculationMode); }
            finally { CloseWorkingProject(); }
        }
    }

    private void ConfigureScheduleCalendars(object project, MppSourceSnapshot snapshot)
    {
        var baseCalendars = Get(project, "BaseCalendars");
        var defaultCalendar = (string)Get(Get(project, "Calendar"), "Name");
        var available = CollectionItems(baseCalendars).ToDictionary(calendar => (string)Get(calendar, "Name"),
            StringComparer.OrdinalIgnoreCase);
        var exceptions = snapshot.Model.Exceptions.ToLookup(exception => exception.Calendar, StringComparer.Ordinal);
        var weekdays = snapshot.Model.Weekdays.ToLookup(day => day.Calendar, StringComparer.Ordinal);
        foreach (var group in weekdays)
        {
            if (!available.TryGetValue(group.Key, out var calendar))
            {
                Confirm(CallWorkingProject("BaseCalendarCreate", group.Key, defaultCalendar), "Create a schedule calendar");
                calendar = Get(baseCalendars, "Item", group.Key);
            }
            if (Get(calendar, "Enterprise") is not false)
                throw new InvalidDataException("A standalone MPP requires local calendars.");

            var days = Get(calendar, "WeekDays");
            foreach (var row in group)
            {
                var day = Get(days, "Item", row.Day);
                Set(day, "Working", row.Working);
                if (row.Working)
                {
                    WriteCalendarShift(day, 1, row.Start1!.Value, row.Finish1!.Value);
                    if (row.Start2 is { } start)
                        WriteCalendarShift(day, 2, start, row.Finish2!.Value);
                    for (var shift = row.Start2.HasValue ? 3 : 2; shift <= 5; shift++)
                        Call(Get(day, $"Shift{shift}"), "Clear");
                }
            }

            var nativeExceptions = Get(calendar, "Exceptions");
            foreach (var existing in CollectionItems(nativeExceptions).Reverse().ToArray())
                Call(existing, "Delete");
            foreach (var row in exceptions[group.Key].OrderBy(row => row.Start).ThenBy(row => row.Name, StringComparer.Ordinal))
            {
                object[] args = [row.Type!.Value, row.Start, row.Finish, row.Occurrences!.Value, row.Name];
                if (row.Period is > 0 and var period)
                    args = [.. args, period];
                var native = Call(nativeExceptions, "Add", args)
                    ?? throw new InvalidOperationException("Project did not create a calendar exception.");
                for (var shift = 0; shift < row.Shifts!.Length; shift++)
                    WriteCalendarShift(native, shift + 1, row.Shifts[shift].StartMinute!.Value, row.Shifts[shift].FinishMinute!.Value);
            }
        }

        Confirm(CallWorkingProjectNamed("ProjectSummaryInfo", [snapshot.ProjectCalendar, string.Empty, string.Empty,
            string.Empty, string.Empty, string.Empty, string.Empty],
            ["Calendar", "Author", "Company", "Manager", "Subject", "Keywords", "Comments"]), "Set project calendar and properties");
        var defaults = ScheduledMpp.CalendarDefaults(snapshot);
        Confirm(CallWorkingProjectNamed("OptionsCalendar", [ScheduleTime(defaults.StartMinute), ScheduleTime(defaults.FinishMinute),
            defaults.HoursPerDay, defaults.HoursPerWeek, false],
            ["StartTime", "FinishTime", "HoursPerDay", "HoursPerWeek", "SetDefaults"]), "Set calendar defaults");
    }

    private static void WriteCalendarShift(object day, int number, int start, int finish)
    {
        var shift = Get(day, $"Shift{number}");
        Set(shift, "Start", ScheduleTime(start));
        Set(shift, "Finish", ScheduleTime(finish));
    }

    private static string ScheduleTime(int minutes) => new TimeOnly(minutes / 60, minutes % 60)
        .ToString("t", CultureInfo.CurrentCulture);

    private static Dictionary<int, object> CreateScheduleTasks(object project, MppSourceSnapshot snapshot)
    {
        var collection = Get(project, "Tasks");
        var specs = snapshot.Model.Tasks.ToDictionary(task => task.UniqueId);
        var tasks = new Dictionary<int, object>();
        foreach (var position in snapshot.Positions.OrderBy(position => position.RowId))
        {
            var spec = specs[position.TaskUniqueId];
            var task = Call(collection, "Add", spec.Name) ?? throw new InvalidOperationException("Project did not create a task.");
            tasks.Add(spec.UniqueId, task);
            Set(task, "OutlineLevel", (short)spec.OutlineLevel);
        }

        foreach (var spec in snapshot.Model.Tasks)
        {
            var task = tasks[spec.UniqueId];
            Set(task, "Manual", spec.Manual);
            if (!Equals(Get(task, "WBS"), spec.Wbs))
                Set(task, "WBS", spec.Wbs);
            if (spec.Calendar is { } calendar)
                Set(task, "Calendar", calendar);
            if (!spec.Summary)
            {
                Set(task, "Type", spec.Type!.Value);
                if (spec.Type != F14Probe.FixedWork)
                    Set(task, "EffortDriven", spec.EffortDriven!.Value);
                if (spec.Schedule.DurationMinutes is int duration)
                {
                    if (spec.Manual)
                        Set(task, "Start", spec.Schedule.Start!.Value);
                    Set(task, "Duration", duration);
                }
                else
                {
                    Set(task, "StartText", "");
                    Set(task, "FinishText", "");
                    Set(task, "DurationText", "");
                }
                if (spec.Milestone)
                    Set(task, "Milestone", true);
                if (spec.Constraint.Type is { } constraint and not 0)
                {
                    Set(task, "ConstraintType", constraint);
                    if (spec.Constraint.Date is { } date)
                        Set(task, "ConstraintDate", date);
                }
            }
            else if (spec.Manual)
            {
                Set(task, "Duration", spec.Schedule.DurationMinutes!.Value);
                Set(task, "Start", spec.Schedule.Start!.Value);
                Set(task, "Finish", spec.Schedule.Finish!.Value);
            }
            if (spec.Constraint.Deadline is { } deadline)
                Set(task, "Deadline", deadline);
        }
        return tasks;
    }

    private static Dictionary<int, object> CreateScheduleAssignments(object project, DesktopSchedule model, Dictionary<int, object> tasks)
    {
        var resourceCollection = Get(project, "Resources");
        var resources = new Dictionary<int, object>();
        foreach (var spec in model.Resources)
        {
            var resource = Call(resourceCollection, "Add", spec.Name) ?? throw new InvalidOperationException("Project did not create a resource.");
            Set(resource, "BaseCalendar", spec.BaseCalendar);
            resources.Add(spec.UniqueId, resource);
        }

        var assignments = new Dictionary<int, object>();
        foreach (var spec in model.Assignments)
        {
            var task = tasks[spec.TaskUniqueId];
            var resource = resources[spec.ResourceUniqueId];
            var assignment = Call(Get(task, "Assignments"), "Add", Get(task, "ID"), Get(resource, "ID"), spec.Units)
                ?? throw new InvalidOperationException("Project did not create an assignment.");
            assignments.Add(spec.UniqueId, assignment);
        }
        return assignments;
    }

    private static void SetScheduleProgress(DesktopSchedule model, Dictionary<int, object> tasks, Dictionary<int, object> assignments)
    {
        var assignedTasks = model.Assignments.Select(assignment => assignment.TaskUniqueId).ToHashSet();
        foreach (var spec in model.Tasks.Where(task => !task.Summary))
        {
            var task = tasks[spec.UniqueId];
            var progress = spec.Progress;
            if (!assignedTasks.Contains(spec.UniqueId) && progress.WorkMinutes is > 0 and var work)
                Set(task, "Work", work);
            var percent = progress.PercentComplete;
            var dates = progress.ActualDates ?? new DesktopActualDates(
                percent > 0 ? spec.Schedule.Start : null, percent == 100 ? spec.Schedule.Finish : null);
            if (dates.Start is { } actualStart)
                Set(task, "ActualStart", actualStart);
            if (percent is > 0)
                Set(task, "PercentComplete", percent);
            if (dates.Finish is { } actualFinish)
                Set(task, "ActualFinish", actualFinish);
            if (!assignedTasks.Contains(spec.UniqueId) && progress.ActualWorkMinutes is > 0 and var actual)
                Set(task, "ActualWork", actual);
        }

        foreach (var spec in model.Assignments)
        {
            var assignment = assignments[spec.UniqueId];
            if (Number(assignment, "Work") != spec.WorkMinutes)
                Set(assignment, "Work", spec.WorkMinutes);
            if (Number(assignment, "ActualWork") != spec.ActualWorkMinutes)
                Set(assignment, "ActualWork", spec.ActualWorkMinutes);
        }

        foreach (var spec in model.Tasks)
        {
            var task = tasks[spec.UniqueId];
            if (spec.Baseline.Start is { } baselineStart)
            {
                Set(task, "BaselineStart", baselineStart);
                Set(task, "BaselineFinish", spec.Baseline.Finish!.Value);
            }
            if (spec.Baseline.WorkMinutes is > 0 and var baselineWork)
                Set(task, "BaselineWork", baselineWork);
        }
    }

    private static MppSourceSnapshot ReadExportSchedule(object project)
    {
        var title = GetNullable(DocumentTitle(project), "Value") as string;
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidDataException("The exported schedule has no document title.");
        var (snapshot, issues) = ReadSourceSnapshot(project, title, allowUnscheduledRoots: true);
        if (issues.FirstOrDefault() is { } issue)
            throw new InvalidDataException($"The exported schedule contains an unsupported feature ({issue.Code}).");
        return snapshot;
    }
}
