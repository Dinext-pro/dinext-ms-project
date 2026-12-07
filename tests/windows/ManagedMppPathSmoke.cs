using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;

internal static class ManagedMppPathSmoke
{
    [STAThread]
    private static int Main(string[] args)
    {
        int result = 1;
        var thread = new Thread(() =>
        {
            try { Run(args); result = 0; }
            catch (Exception error) { Console.Error.WriteLine(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(48))) return 7;
        return result;
    }

    private static void Run(string[] args)
    {
        int pid = int.Parse(args[0], CultureInfo.InvariantCulture);
        string path = Path.GetFullPath(args[1]);
        string canonical = Path.GetFullPath(args[2]);
        string mode = args[3];
        string report = args[4];
        bool Expected(string value) => SamePath(value, path) || mode == "junction" && SamePath(value, canonical);

        var app = Ready(() =>
        {
            if (!OwnsProcess(pid)) throw new InvalidOperationException("Project process is not owned.");
            var instance = (MSP.Application)Marshal.GetActiveObject("MSProject.Application");
            var attached = false;
            try
            {
                if (instance.Projects.Count != 1 || !Expected(instance.ActiveProject?.FullName))
                    throw new COMException("Waiting for the synthetic MPP.", unchecked((int)0x800401E3));
                attached = true;
                return instance;
            }
            finally { if (!attached) Marshal.FinalReleaseComObject(instance); }
        });

        try
        {
            Ready(() => { app.DisplayAlerts = false; return true; });
            var addIn = Ready(() => app.COMAddIns.Item("Dinext.Project.AddIn"));
            if (!addIn.Connect)
                throw new InvalidOperationException("The signed Dinext add-in did not load.");

            var project = Ready(() => app.ActiveProject);
            if (project.ReadOnly || project.Tasks.Count != 3)
                throw new InvalidOperationException("The probe requires the writable F02 copy.");
            var reportedPath = Ready(() => project.FullName);
            var task = project.Tasks.get_UniqueID(1);
            var name = task.Name;
            var before = ReadHash(path);
            string renameError = null, saveError = null;
            bool? save = null;
            try { Ready(() => { task.Name = "Synthetic U11 changed " + mode; return true; }); }
            catch (COMException error) { renameError = $"0x{error.HResult:X8}"; }
            var changed = Ready(() => task.Name) != name;
            try { save = Ready(() => app.FileSave()); }
            catch (COMException error) { saveError = $"0x{error.HResult:X8}"; }
            var redirected = mode == "junction" && CheckJournalPath(addIn.Object, canonical);
            File.WriteAllText(report, new JavaScriptSerializer().Serialize(new
            {
                Mode = mode, ActivePathIsRequested = SamePath(reportedPath, path),
                ActivePathIsCanonical = SamePath(reportedPath, canonical), RenameError = renameError,
                ChangedInMemory = changed, SaveAccepted = save, SaveError = saveError,
                FileBytesPreserved = before == ReadHash(path), JournalDirectedToOriginal = redirected
            }));
        }
        finally
        {
            try
            {
                if (OwnsProcess(pid) && Ready(() => app.Projects.Cast<MSP.Project>().All(p => Expected(p.FullName))))
                    Ready(() => { app.Quit(MSP.PjSaveType.pjDoNotSave); return true; });
            }
            finally { Marshal.FinalReleaseComObject(app); }
        }
    }

    private static bool CheckJournalPath(object service, string original)
    {
        if (service == null)
            throw new InvalidOperationException("The offline journal probe did not load.");
        try
        {
            service.GetType().InvokeMember("OpenOffline", BindingFlags.InvokeMethod, null, service, null);
            return false;
        }
        catch (Exception error) when (error is COMException || error is TargetInvocationException)
        {
            return error.GetBaseException().Message.IndexOf(original, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    private static bool OwnsProcess(int pid)
    {
        var session = Process.GetCurrentProcess().SessionId;
        return session != 0 && Process.GetProcessesByName("WINPROJ")
            .Where(p => p.SessionId == session).Select(p => p.Id).SequenceEqual(new[] { pid });
    }

    private static string ReadHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(stream));
    }

    private static bool SamePath(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static T Ready<T>(Func<T> action)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try { return action(); }
            catch (COMException error) when (timer.Elapsed < TimeSpan.FromSeconds(14) &&
                (error.HResult == unchecked((int)0x80010001) || error.HResult == unchecked((int)0x8001010A)
                    || error.HResult == unchecked((int)0x800401E3))) { Thread.Sleep(100); }
        }
    }
}
