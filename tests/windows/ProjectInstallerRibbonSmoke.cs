using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using MSP = Microsoft.Office.Interop.MSProject;

internal static class ProjectInstallerRibbonSmoke
{
    [STAThread]
    private static int Main(string[] args)
    {
        var session = Process.GetCurrentProcess().SessionId;
        if (args.Length != 2 || session == 0 || !Environment.UserInteractive ||
            Process.GetProcessesByName("WINPROJ").Any(process => process.SessionId == session))
            return 2;
        var path = Path.GetFullPath(args[1]);

        using (var process = Process.Start(args[0], "\"" + path + "\""))
        try
        {
            var tab = new AndCondition(
                new PropertyCondition(AutomationElement.NameProperty, "Dinext"),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            var timer = Stopwatch.StartNew();
            do
            {
                process.Refresh();
                if (process.HasExited)
                    throw new InvalidOperationException("The Project process for the installer fixture exited.");
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    var window = AutomationElement.FromHandle(process.MainWindowHandle);
                    if (window.FindFirst(TreeScope.Descendants, tab) != null)
                    {
                        Console.WriteLine("Project displayed the Dinext ribbon tab.");
                        return 0;
                    }
                }
                Thread.Sleep(150);
            } while (timer.Elapsed < TimeSpan.FromSeconds(15));
            throw new InvalidOperationException("The Dinext ribbon tab was not found in Project.");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            process.Refresh();
            if (!process.HasExited &&
                process.MainWindowTitle.IndexOf(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) >= 0)
            {
                MSP.Application app = null;
                try
                {
                    app = (MSP.Application)Marshal.GetActiveObject("MSProject.Application");
                    if (app.Projects.Cast<MSP.Project>()
                        .All(project => string.Equals(project.FullName, path, StringComparison.OrdinalIgnoreCase)))
                        app.Quit(MSP.PjSaveType.pjDoNotSave);
                }
                catch (COMException) { process.CloseMainWindow(); }
                finally
                {
                    if (app != null)
                        Marshal.FinalReleaseComObject(app);
                }
                if (!process.WaitForExit(12000))
                    Console.Error.WriteLine("The Project process for the synthetic fixture is still running.");
            }
        }
    }
}
