using Dinext.Project.DesktopProbe;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class ProbeTests
{
    [Fact]
    public void CorrectCalendarAndEditedDatesPass()
    {
        ScheduleProbe.Check(new DateTime(2027, 3, 9, 9, 0, 0), 480, afterEdit: false);
        ScheduleProbe.Check(new DateTime(2027, 3, 10, 9, 0, 0), 960, afterEdit: true);
    }

    [Fact]
    public void OneMinuteErrorFailsTheProbe()
    {
        Assert.Throws<InvalidDataException>(() =>
            ScheduleProbe.Check(new DateTime(2027, 3, 10, 9, 1, 0), 960, afterEdit: true));
    }

    [Fact]
    public void FileReopeningWithOriginalDurationFailsTheProbe()
    {
        Assert.Throws<InvalidDataException>(() =>
            ScheduleProbe.Check(new DateTime(2027, 3, 10, 9, 0, 0), 480, afterEdit: true));
    }

    [Theory]
    [InlineData("MSProject.MPP", true)]
    [InlineData("MSProject.MPP.12", true)]
    [InlineData("MSProject.XML", false)]
    [InlineData("MSProject.MPPx", false)]
    public void RequiresNativeFormatFromProject(string format, bool expected) =>
        Assert.Equal(expected, ScheduleProbe.IsNativeFormat(format));

    [Fact]
    public void FormatLookupUsesTheExactPathPassedToDesktop()
    {
        var desktop = new DesktopFormatFixture();
        Assert.Equal("MSProject.MPP", ScheduleProbe.ReadNativeFormat(desktop, "opened.mpp"));
        Assert.Throws<InvalidDataException>(() => ScheduleProbe.ReadNativeFormat(desktop, "renamed.mpp"));
    }

    public sealed class DesktopFormatFixture
    {
        public FileFormats FileFormatID { get; } = new();
    }

    public sealed class FileFormats
    {
        public string this[string path] => path == "opened.mpp" ? "MSProject.MPP" : "MSProject.XML";
    }
}
