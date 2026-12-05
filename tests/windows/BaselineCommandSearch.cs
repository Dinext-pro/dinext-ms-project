using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void CheckBaselineSearch(MSP.Application app, string path, List<string> proof, int processId,
        string blockedReason = null)
    {
        var task = Task(app);
        var baseline = new { task.BaselineStart, task.BaselineFinish, task.BaselineWork };
        var saved = ReadSavedBytes(path);
        var commands = new[]
        {
            (Result: "Задать базовый план...", Dialog: "Задание базового плана"),
            (Result: "Очистить базовый план", Dialog: "Очистить базовый план"),
        };

        foreach (var command in commands)
        {
            app.StatusBar = false;
            var root = AutomationElement.FromHandle(Process.GetProcessById(processId).MainWindowHandle);
            var field = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "TellMeTextBoxAutomationId"))
                ?? throw new InvalidOperationException("The Project command search field was not available.");
            ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).SetValue("базовый план");

            var submenu = WaitForSearchItem(processId, "Задать базовый план");
            ((ExpandCollapsePattern)submenu.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
            var item = WaitForSearchItem(processId, command.Result);
            var invoke = (InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern);
            var dialog = ExecuteAndCloseDialog(invoke.Invoke, command.Result, processId);
            if (blockedReason == null)
                Check(dialog == command.Dialog, $"command search opened its dialog in the ordinary MPP ({dialog})", proof);
            else
                Check(dialog == null && Ready(() => app.StatusBar as string) == blockedReason,
                    $"command search canceled the baseline action before its dialog ({command.Result})", proof);

            Check(Ready(() => IsActive(app, path) && baseline.Equals(new { task.BaselineStart, task.BaselineFinish, task.BaselineWork })) &&
                ReadSavedBytes(path).SequenceEqual(saved), "the baseline and saved MPP were preserved after command search", proof);
        }
    }

    private static AutomationElement WaitForSearchItem(int processId, string text)
    {
        var ownedWindow = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
        var item = new AndCondition(
            new PropertyCondition(AutomationElement.NameProperty, text),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem));
        var timeout = Stopwatch.StartNew();
        do
        {
            try
            {
                foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, ownedWindow))
                {
                    var result = window.FindFirst(TreeScope.Descendants, item);
                    if (result != null)
                        return result;
                }
            }
            catch (ElementNotAvailableException) { }
            Thread.Sleep(75);
        } while (timeout.Elapsed < TimeSpan.FromSeconds(6));

        throw new InvalidOperationException($"The owned Project search did not expose {text}.");
    }
}
