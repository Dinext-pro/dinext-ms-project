using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal static class MppCalendarFingerprint
    {
        public static string Capture(MSP.Project project) => Capture(project, excludedUid: null);

        internal static string Capture(MSP.Project project, int? excludedUid) =>
            Capture(project, project.Tasks.Cast<MSP.Task>().Where(task => task != null && task.UniqueID != excludedUid));

        internal static string Capture(MSP.Project project, IEnumerable<MSP.Task> calendarTasks)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(project.Calendar.Name);
            writer.Write(project.HoursPerDay);
            writer.Write(project.HoursPerWeek);
            writer.Write(project.DaysPerMonth);
            WriteValue(writer, project.DefaultStartTime);
            WriteValue(writer, project.DefaultFinishTime);
            var calendars = project.BaseCalendars.Cast<MSP.Calendar>()
                .OrderBy(calendar => calendar.Name, StringComparer.Ordinal).ToArray();
            writer.Write(calendars.Length);
            foreach (var calendar in calendars)
                WriteCalendar(writer, calendar);

            var tasks = calendarTasks.ToArray();
            writer.Write(tasks.Length);
            foreach (var task in tasks)
            {
                writer.Write(task.UniqueID);
                writer.Write(task.Calendar ?? string.Empty);
                WriteValue(writer, task.IgnoreResourceCalendar);
            }

            writer.Flush();
            using var digest = SHA256.Create();
            return BitConverter.ToString(digest.ComputeHash(stream.ToArray())).Replace("-", "").ToLowerInvariant();
        }

        internal static void WriteCalendar(BinaryWriter writer, MSP.Calendar calendar)
        {
            writer.Write(calendar.Name);
            WriteWeek(writer, calendar.WeekDays);
            var workWeeks = calendar.WorkWeeks;
            writer.Write(workWeeks.Count);
            for (var index = 1; index <= workWeeks.Count; index++)
            {
                var week = workWeeks[index];
                writer.Write(week.Name ?? string.Empty);
                WriteValue(writer, week.Start);
                WriteValue(writer, week.Finish);
                var weekdays = week.WeekDays;
                for (var day = 1; day <= 7; day++)
                {
                    var weekday = weekdays[day];
                    WriteValue(writer, weekday.get_Working());
                    WriteShifts(writer, weekday.Shift1, weekday.Shift2, weekday.Shift3, weekday.Shift4, weekday.Shift5);
                }
            }

            var exceptions = calendar.Exceptions;
            writer.Write(exceptions.Count);
            for (var index = 1; index <= exceptions.Count; index++)
            {
                var exception = exceptions[index];
                writer.Write(exception.Name ?? string.Empty);
                writer.Write((int)exception.Type);
                WriteValue(writer, exception.Start);
                WriteValue(writer, exception.Finish);
                writer.Write(exception.Occurrences);
                writer.Write(exception.Period);
                writer.Write((int)exception.DaysOfWeek);
                writer.Write((int)exception.Month);
                writer.Write(exception.MonthDay);
                writer.Write((int)exception.MonthItem);
                writer.Write((int)exception.MonthPosition);
                WriteShifts(writer, exception.Shift1, exception.Shift2, exception.Shift3, exception.Shift4, exception.Shift5);
            }
        }

        private static void WriteWeek(BinaryWriter writer, MSP.WeekDays weekdays)
        {
            for (var day = 1; day <= 7; day++)
            {
                var weekday = weekdays[(MSP.PjWeekday)day];
                WriteValue(writer, weekday.get_Working());
                WriteShifts(writer, weekday.Shift1, weekday.Shift2, weekday.Shift3, weekday.Shift4, weekday.Shift5);
            }
        }

        private static void WriteShifts(BinaryWriter writer, params MSP.Shift[] shifts)
        {
            foreach (var shift in shifts)
            {
                WriteValue(writer, shift.Start);
                WriteValue(writer, shift.Finish);
            }
        }

        private static void WriteValue(BinaryWriter writer, object value) => writer.Write(value is DateTime date
            ? date.ToString("O", CultureInfo.InvariantCulture)
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
    }

    internal sealed class MppCalendarChangedException : InvalidOperationException
    {
        internal MppCalendarChangedException() : base("project_calendar_changed") { }
    }
}
