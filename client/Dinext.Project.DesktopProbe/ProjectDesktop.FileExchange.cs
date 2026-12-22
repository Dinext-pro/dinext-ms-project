using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed class ProjectExchangeBusyException(Exception? inner = null)
    : InvalidOperationException("Microsoft Project is busy with another action.", inner);

internal sealed partial class ProjectDesktop
{
    private const int DoNotOpenResourcePool = 4;

    private static ProjectDesktop BorrowOpenProject(Process process)
    {
        var window = ExchangeProjectWindow.Acquire(process);
        object? application = null;
        var borrowed = false;
        try
        {
            CLSIDFromProgID("MSProject.Application", out var classId);
            GetActiveObject(ref classId, nint.Zero, out application);
            var activeWindow = Number(Get(application, "Projects"), "Count") > 0
                ? Get(application, "ActiveWindow") : null;
            borrowed = true;
            return new ProjectDesktop(application, window, activeWindow);
        }
        catch (Exception error) when (error is COMException or TargetInvocationException)
        {
            throw new ProjectExchangeBusyException(error);
        }
        finally
        {
            if (!borrowed)
            {
                window.Dispose();
                if (application is not null)
                    Marshal.FinalReleaseComObject(application);
            }
        }
    }

    [DllImport("oleaut32.dll", PreserveSig = false)]
    private static extern void GetActiveObject(ref Guid classId, nint reserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object application);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void CLSIDFromProgID(string programId, out Guid classId);

    private object CreateWorkingProject()
    {
        _workingProject = Call(Get(_application, "Projects"), "Add")
            ?? throw new InvalidOperationException("Project did not create a new document.");
        return RequireWorkingProject();
    }

    private object OpenWorkingProject(string path)
    {
        try
        {
            Confirm(CallNamed(_application, "FileOpenEx", [path, true, true, true, DoNotOpenResourcePool, true],
                ["Name", "ReadOnly", "NoAuto", "DoNotLoadFromEnterprise", "openPool", "IgnoreReadOnlyRecommended"]),
                "Open a copy of the MPP read-only");
        }
        finally
        {
            // Some Project open failures leave a document behind. Only adopt the unique copy.
            if (Number(Get(_application, "Projects"), "Count") > 0 &&
                Get(_application, "ActiveProject") is { } project &&
                string.Equals((string)Get(project, "FullName"), path, StringComparison.OrdinalIgnoreCase))
                _workingProject = project;
        }
        var opened = RequireWorkingProject();
        if (Get(opened, "ReadOnly") is not true)
            throw new InvalidDataException("Project did not open the working copy read-only.");
        return opened;
    }

    private object RequireWorkingProject()
    {
        _exchangeWindow?.RequireHeld();
        if (_workingProject is null || !ReferenceEquals(_workingProject, Get(_application, "ActiveProject")))
            throw new InvalidOperationException("The active document is not the MPP being processed.");
        return _workingProject;
    }

    private void CloseWorkingProject()
    {
        if (_workingProject is null)
            return;
        RequireWorkingProject();
        Confirm(CallNamed(_application, "FileCloseEx", [NoSave, true], ["Save", "NoAuto"]),
            "Close the working copy");
        _workingProject = null;
    }

    private object? CallWorkingProject(string name, params object[] arguments) =>
        CallWorkingProjectNamed(name, arguments, null);

    private void RecalculateWorkingProject() =>
        Confirm(CallWorkingProject("CalculateProject"), "Recalculate the working copy");

    private object? CallWorkingProjectNamed(string name, object[] arguments, string[]? names)
    {
        RequireWorkingProject();
        return CallNamed(_application, name, arguments, names);
    }
}
