using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Automation;
using MSP = Microsoft.Office.Interop.MSProject;

internal static class ProjectXmlImportWizard
{
    private const uint CloseWindow = 0x0010;
    private const uint Click = 0x00F5;

    public static bool Import(MSP.Application app, int processId, string path, bool merge)
    {
        var input = new ProjectWindowInput(processId);
        var existing = input.VisibleDialogs();
        var displayAlerts = app.DisplayAlerts;
        app.DisplayAlerts = true;
        try
        {
            var submit = Task.Run(() => Submit(input, existing, path, merge));
            try { return app.FileOpenEx(NoAuto: true, DoNotLoadFromEnterprise: true); }
            finally { submit.GetAwaiter().GetResult(); }
        }
        finally { app.DisplayAlerts = displayAlerts; }
    }

    private static void Submit(ProjectWindowInput input, List<IntPtr> existing, string path, bool merge)
    {
        IntPtr FindControl(IntPtr dialog, string kind, int id) => input.VisibleChildren(dialog)
            .Single(window => ProjectWindowInput.Class(window) == kind && ProjectWindowInput.GetDlgCtrlID(window) == id);

        IntPtr Dialog(string kind)
        {
            IntPtr found = IntPtr.Zero;
            ProjectWindowInput.WaitUntil(() =>
            {
                var windows = input.VisibleDialogs().Except(existing)
                    .Where(window => ProjectWindowInput.Class(window) == kind).ToArray();
                if (windows.Length != 1)
                    return false;
                found = windows[0];
                return true;
            }, "Project did not open the expected XML import dialog.", 8000);
            return found;
        }

        try
        {
            var picker = Dialog("#32770");
            var filter = FindControl(picker, "ComboBox", 1136);
            var count = checked((int)input.Send(filter, 0x0146));
            var index = Enumerable.Range(0, count).Select(value => (uint)value)
                .Single(value => input.ReadText(filter, 0x0148, value, 1024)
                    .IndexOf("*.xml", StringComparison.OrdinalIgnoreCase) >= 0);
            if (input.Send(filter, 0x014E, index) != index)
                throw new InvalidOperationException("Project did not select the XML format in the file picker.");
            input.Send(ProjectWindowInput.GetParent(filter), 0x0111, 1136u | (1u << 16), filter);

            var filename = FindControl(picker, "Edit", 1148);
            input.SetText(filename, path);
            if (!string.Equals(input.ReadText(filename, 0x000D, 1024, 1024), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Project did not receive the synthetic XML path.");
            input.Post(FindControl(picker, "Button", 1), Click);

            var wizard = Dialog("JWinproj-MLSDialog");
            var option = FindControl(wizard, "Button", merge ? 11 : 10);
            var selector = (SelectionItemPattern)AutomationElement.FromHandle(option)
                .GetCurrentPattern(SelectionItemPattern.Pattern);
            selector.Select();
            ProjectWindowInput.WaitUntil(() => selector.Current.IsSelected,
                $"Project did not select the XML wizard's {(merge ? "Merge" : "Append")} option.");
            input.Post(FindControl(wizard, "Button", 4), Click);
            ProjectWindowInput.WaitUntil(() => !input.IsVisible(wizard), "The Project XML wizard did not close after Finish.", 8000);
        }
        finally
        {
            foreach (var dialog in input.VisibleDialogs().Except(existing))
                input.Post(dialog, CloseWindow);
        }
    }
}
