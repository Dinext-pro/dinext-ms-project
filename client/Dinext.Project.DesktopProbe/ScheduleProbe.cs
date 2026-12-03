using System.Text.RegularExpressions;

namespace Dinext.Project.DesktopProbe;

public static class ScheduleProbe
{
    public const int InitialDuration = 8 * 60;
    public const int EditedDuration = 16 * 60;

    public static bool IsNativeFormat(string format) =>
        Regex.IsMatch(format, @"\AMSProject\.MPP(?:\.\d+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string ReadNativeFormat(object application, string path)
    {
        var format = (string)ProjectDispatch.Get(application, "FileFormatID", path);
        if (!IsNativeFormat(format))
            throw new InvalidDataException($"Project opened format '{format}'.");
        return format;
    }

    public static void Check(DateTime start, int duration, bool afterEdit)
    {
        var expectedStart = new DateTime(2027, 3, afterEdit ? 10 : 9, 9, 0, 0);
        var expectedDuration = afterEdit ? EditedDuration : InitialDuration;
        if (start != expectedStart || duration != expectedDuration)
        {
            throw new InvalidDataException(
                $"Expected successor {expectedStart:s} and duration {expectedDuration} min, got {start:s} and {duration} min.");
        }
    }
}
