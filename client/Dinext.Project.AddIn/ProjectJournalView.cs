using System;
using System.Runtime.InteropServices;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal static class ProjectJournalView
    {
        private const string LayoutRequired = "Для работы с журналом оставьте во всех окнах MPP одну панель с представлением «Диаграмма Ганта» или «Лист задач».";

        internal static bool IsSupported(MSP.View view, MSP.PjViewScreen? expected = null)
        {
            if (view == null || !view.Single)
                return false;
            var screen = view.Screen;
            return (screen == MSP.PjViewScreen.pjGantt || screen == MSP.PjViewScreen.pjTaskSheet) &&
                (!expected.HasValue || screen == expected.Value);
        }

        internal static bool IsSinglePane(MSP.Window window, MSP.PjViewScreen? expected = null) =>
            window != null && window.BottomPane == null && IsSupported(window.TopPane?.View(), expected);

        internal static void RequireSupportedLayout(MSP.Project project)
        {
            try
            {
                var windows = project?.Windows2;
                var count = windows?.Count ?? 0;
                if (count == 0)
                    throw new InvalidOperationException(LayoutRequired);

                for (var index = 1; index <= count; index++)
                {
                    if (!IsSinglePane(windows[index]))
                        throw new InvalidOperationException(LayoutRequired);
                }
            }
            catch (COMException error)
            {
                throw new InvalidOperationException(LayoutRequired, error);
            }
            catch (InvalidComObjectException error)
            {
                throw new InvalidOperationException(LayoutRequired, error);
            }
        }
    }
}
