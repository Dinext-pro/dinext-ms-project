using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ManagedMppDocument
    {
        internal ManagedTitleDocumentState ReadVerifiedSavedState(PlanCheckpoint checkpoint) =>
            ReadSavedPlan(saved => VerifySavedState(saved, checkpoint));

        internal (ManagedTitleDocumentState State, NativePlanShape Shape) ReadNativeBaseline(PlanCheckpoint checkpoint) =>
            ReadSavedPlan(saved => (VerifySavedState(saved, checkpoint), NativePlanShape.Read(saved)));

        private ManagedTitleDocumentState VerifySavedState(MSP.Project saved, PlanCheckpoint checkpoint)
        {
            VerifyTaskText(ProtectedTaskText, CaptureTaskText(saved, TaskTypes));
            if (MppCalendarFingerprint.Capture(saved) != CalendarFingerprint)
                throw new MppCalendarChangedException();
            if (CaptureTaskLookup(saved) != TaskLookupFingerprint)
                throw new MppTaskLookupChangedException();
            var state = CaptureDraft(saved, taskIds, TaskTypes, protectSchedule);
            if (checkpoint == null || state.Fingerprint != checkpoint.Fingerprint)
                throw new InvalidDataException("Содержимое MPP расходится с сохранённой контрольной точкой.");
            return state;
        }

        internal void VerifyUnchangedNativeMetadata()
        {
            var current = CaptureNativeMetadata(project);
            if (ReadSavedPlan(CaptureNativeMetadata) != current)
                throw new InvalidDataException("В MPP есть непроверенные изменения свойств, примечаний или пользовательских полей.");
        }

        internal Action<MSP.Project> VerifyNativeCandidate(IReadOnlyDictionary<int, string> binding,
            ManagedMppTaskTypes types, bool compareMove = false)
        {
            var draft = CaptureNativeSignature(project, binding, types, compareMove);
            return candidate =>
            {
                if (CaptureNativeSignature(candidate, binding, types, compareMove) != draft)
                    throw new InvalidDataException("Project рассчитал разные результаты в открытом MPP и проверочной копии. Правки остались открытыми.");
            };
        }

        private string CaptureNativeSignature(MSP.Project candidate, IReadOnlyDictionary<int, string> binding,
            ManagedMppTaskTypes types, bool compareMove)
        {
            // Project may refresh generated WBS codes on save. The move proof checks those codes separately.
            var model = CaptureDraft(candidate, binding, types, protectSchedule,
                moveSummaries: compareMove ? new HashSet<int>() : null);
            var text = CaptureTaskText(candidate).OrderBy(pair => pair.Key).Select(pair => pair.Value);
            var outline = compareMove ? NativePlanShape.Read(candidate).Rows.Select(row => $"{row.Uid}/{row.Parent}/{row.Summary}")
                : Array.Empty<string>();
            return string.Join(":", new[] { model.Fingerprint, MppCalendarFingerprint.Capture(candidate),
                CaptureTaskLookup(candidate), CaptureNativeMetadata(candidate) }.Concat(text).Concat(outline));
        }
    }

    internal sealed class NativePlanShape
    {
        private NativePlanShape((int Uid, int? Parent, int? Duration, bool Summary, string Wbs, string Outline)[] rows,
            (int Uid, int Task, int Resource, int? Minutes)[] assignments)
        {
            Rows = rows;
            Assignments = assignments;
        }

        internal (int Uid, int? Parent, int? Duration, bool Summary, string Wbs, string Outline)[] Rows { get; }
        internal (int Uid, int Task, int Resource, int? Minutes)[] Assignments { get; }

        internal static NativePlanShape Read(MSP.Project project)
        {
            var tasks = project.Tasks.Cast<MSP.Task>().Where(task => task != null).OrderBy(task => task.ID).ToArray();
            var rows = tasks.Select(task => (task.UniqueID,
                task.OutlineLevel > 1 ? task.OutlineParent?.UniqueID : null,
                MppDurationProjection.ReadMinutes(task.Duration), Equals(task.Summary, true), task.WBS, task.OutlineNumber)).ToArray();
            var assignments = new List<(int Uid, int Task, int Resource, int? Minutes)>();
            foreach (var task in tasks)
                foreach (MSP.Assignment assignment in task.Assignments)
                    if (assignment?.Resource is MSP.Resource resource)
                        assignments.Add((assignment.UniqueID, task.UniqueID, resource.UniqueID,
                            MppDurationProjection.ReadMinutes(assignment.Work)));
            return new NativePlanShape(rows, assignments.ToArray());
        }
    }
}
