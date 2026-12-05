using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed record DraftVerification(string NativeFormat, DraftTaskBinding[] Bindings, DraftReadback Written, DraftReadback Reopened);

internal sealed partial class ProjectDesktop
{
    public DraftVerification WriteAndVerifyDraft(string path, DraftManifest manifest)
    {
        Confirm(Call(_application, "FileNew"), "Create a blank draft");
        var project = Get(_application, "ActiveProject");
        var tasks = Get(project, "Tasks");
        if (CollectionItems(tasks).Any())
            throw new InvalidDataException("The new Project document already contains tasks.");

        Set(DocumentTitle(project), "Value", DraftMpp.Title);
        for (var index = 0; index < manifest.Tasks.Length; index++)
        {
            var taskRow = index + 1;
            Confirm(Call(_application, "SelectRow", taskRow, false), "Select the next blank draft row");
            Confirm(Call(_application, "InsertManualTask"), "Insert manual draft task");
            Set(Get(tasks, "Item", taskRow), "Name", manifest.Tasks[index].Name);
        }

        var written = ReadDraft(project);
        DraftMpp.CheckReadback(manifest, written);
        SaveNative(path);
        Close();

        var calculationMode = Get(_application, "Calculation");
        Set(_application, "Calculation", ManualCalculation);
        try
        {
            Confirm(CallNamed(_application, "FileOpenEx", [path, true, true, true],
                ["Name", "ReadOnly", "NoAuto", "DoNotLoadFromEnterprise"]), "Reopen the draft read-only");
            try
            {
                var format = ScheduleProbe.ReadNativeFormat(_application, path);
                project = Get(_application, "ActiveProject");
                if (Get(project, "ReadOnly") is not true)
                    throw new InvalidDataException("Project did not reopen the draft read-only.");

                var reopened = ReadDraft(project);
                var bindings = DraftMpp.CheckReadback(manifest, reopened);
                if (DesktopSnapshotComparison.Find(written, reopened).FirstOrDefault() is { } difference)
                {
                    throw new InvalidDataException($"Draft MPP read-back changed {difference.Field}. " +
                        $"Expected {difference.Expected.GetRawText()}, got {difference.Observed.GetRawText()}.");
                }
                return new DraftVerification(format, bindings, written, reopened);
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

    private static object DocumentTitle(object project) => Get(Get(project, "BuiltinDocumentProperties"), "Item", 1);

    private static DraftReadback ReadDraft(object project)
    {
        var title = GetNullable(DocumentTitle(project), "Value") as string;
        var tasks = CollectionItems(Get(project, "Tasks")).ToArray();
        var resources = CollectionItems(Get(project, "Resources")).ToArray();
        var calendar = Get(project, "Calendar");
        var calendarName = (string)Get(calendar, "Name");
        var calendarIssues = new List<MppPreviewIssue>();
        InspectCalendarFeatures(calendar, calendarName, calendarIssues);
        if (calendarIssues.FirstOrDefault() is { } issue)
            throw new InvalidDataException($"The draft contains an unsupported calendar feature '{issue.Code}'.");
        var model = ReadSchedule(project, tasks, resources, [(calendarName, calendar)]);
        var fields = tasks.Select(ReadDraftTaskFields).ToArray();
        var draftTasks = model.Tasks.Select((task, index) =>
            NormalizeDraftPlaceholder(task, fields[index], tasks[index])).ToArray();
        model = model with { Tasks = draftTasks };
        return new DraftReadback(title, calendarName, model, fields, Date(project, "ProjectStart"),
            Date(project, "ProjectFinish"), (bool)Get(project, "ScheduleFromStart"));
    }

    private static DraftTaskFields ReadDraftTaskFields(object task) => new(Number(task, "UniqueID"),
        GetNullable(task, "StartText") as string, GetNullable(task, "FinishText") as string,
        GetNullable(task, "DurationText") as string);

    private static DesktopTask NormalizeDraftPlaceholder(DesktopTask task, DraftTaskFields fields, object nativeTask)
    {
        // Project supplies legacy dates and duration even for an empty manual placeholder.
        if (task.Manual && fields is { StartText: "", FinishText: "", DurationText: "" } &&
            GetNullable(nativeTask, "Placeholder") is true &&
            GetNullable(nativeTask, "IsStartValid") is false &&
            GetNullable(nativeTask, "IsFinishValid") is false &&
            GetNullable(nativeTask, "IsDurationValid") is false)
        {
            return task with { Schedule = task.Schedule with { Start = null, Finish = null, DurationMinutes = null } };
        }
        return task;
    }
}
