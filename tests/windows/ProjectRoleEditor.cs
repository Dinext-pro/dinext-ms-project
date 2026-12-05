using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal sealed class ProjectRoleEditor
{
    private const string Grid = "JWinproj-GridClass";
    private const string Edit = "Edit";
    private const string Tree = "SysTreeView32";
    private const uint Enter = 0x0D;
    private const uint Escape = 0x1B;
    private const uint Home = 0x24;
    private const uint F2 = 0x71;
    private const uint KeyDown = 0x0100;
    private const uint KeyUp = 0x0101;
    private const uint Character = 0x0102;
    private const uint SelectText = 0x00B1;
    private const uint ShowDropdown = 0x014F;
    private const uint TreeItemCount = 0x1105;
    private const uint TreeRelatedItem = 0x110A;
    private const uint TreeRoot = 0;
    private const uint TreeCaret = 9;
    private const uint AbortIfHung = 2;

    private readonly int processId;

    public ProjectRoleEditor(int processId) => this.processId = processId;

    public bool Type(string text)
    {
        var (edit, _) = Open();
        Send(edit, SelectText, data: new IntPtr(-1));
        foreach (var character in text)
            Post(edit, Character, character, new IntPtr(1));
        WaitUntil(() => EditorText(edit) == text, "Project did not receive the typed role.");
        Press(edit, Enter);
        Thread.Sleep(700);
        var focus = Focus();
        if (Class(focus) == Edit)
            Press(focus, Escape);
        WaitForFocus(Grid);
        return true;
    }

    public bool ChooseFirst()
    {
        var (_, combo) = Open();
        Send(combo, ShowDropdown, 1);
        var tree = WaitForFocus(Tree);
        try
        {
            var first = Send(tree, TreeRelatedItem, TreeRoot);
            if (Send(tree, TreeItemCount) != 2 || first == 0)
                throw new InvalidOperationException("Project did not show the two synthetic role choices.");
            Press(tree, Home);
            WaitUntil(() => Send(tree, TreeRelatedItem, TreeCaret) == first,
                "Project did not select the first role on Home.");
            Press(tree, Enter);
            WaitForFocus(Grid);
            return true;
        }
        finally
        {
            if (Focus() == tree)
                Press(tree, Escape);
        }
    }

    private (IntPtr Edit, IntPtr Combo) Open()
    {
        Press(WaitForFocus(Grid), F2);
        var edit = WaitForFocus(Edit);
        var combo = GetParent(edit);
        if (!Owns(combo) || Class(combo) != "ComboBox")
            throw new InvalidOperationException("Project opened a cell editor without the native lookup.");
        return (edit, combo);
    }

    private IntPtr WaitForFocus(string expected)
    {
        var focus = IntPtr.Zero;
        WaitUntil(() => Class(focus = Focus()) == expected, $"Project did not focus {expected}.");
        return focus;
    }

    private static void WaitUntil(Func<bool> condition, string error)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (condition())
                return;
            Thread.Sleep(40);
        } while (timer.ElapsedMilliseconds < 2500);
        throw new InvalidOperationException(error);
    }

    private IntPtr Focus()
    {
        using var process = Process.GetProcessById(processId);
        var thread = GetWindowThreadProcessId(process.MainWindowHandle, out var owner);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && owner == processId && GetGUIThreadInfo(thread, ref info) && Owns(info.Focus)
            ? info.Focus : IntPtr.Zero;
    }

    private bool Owns(IntPtr window) => GetWindowThreadProcessId(window, out var owner) != 0 && owner == processId;

    private static string Class(IntPtr window)
    {
        var name = new StringBuilder(100);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    private static string EditorText(IntPtr edit)
    {
        var text = new StringBuilder(160);
        const uint getText = 0x000D;
        if (ReadText(edit, getText, new UIntPtr((uint)text.Capacity), text, AbortIfHung, 750, out _) == IntPtr.Zero)
            throw new InvalidOperationException("Project did not return the synthetic editor's text.");
        return text.ToString();
    }

    private void Press(IntPtr window, uint key)
    {
        var scanCode = (int)MapVirtualKey(key, 0);
        var pressed = 1 | (scanCode << 16);
        Post(window, KeyDown, key, new IntPtr(pressed));
        Post(window, KeyUp, key, new IntPtr(pressed | unchecked((int)0xC0000000)));
    }

    private void Post(IntPtr window, uint message, uint value, IntPtr data)
    {
        if (!Owns(window) || !PostMessage(window, message, new UIntPtr(value), data))
            throw new InvalidOperationException("The scoped input did not reach the synthetic Project window.");
    }

    private ulong Send(IntPtr window, uint message, uint value = 0, IntPtr data = default)
    {
        if (!Owns(window) || SendMessageTimeout(window, message, new UIntPtr(value), data,
            AbortIfHung, 750, out var result) == IntPtr.Zero)
            throw new InvalidOperationException("The synthetic Project control did not respond.");
        return result.ToUInt64();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int owner);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint key, uint type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr window, uint message, UIntPtr value, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window,
        uint message, UIntPtr value, IntPtr data, uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)] private static extern IntPtr ReadText(IntPtr window,
        uint message, UIntPtr capacity, StringBuilder text, uint flags, uint timeout, out UIntPtr result);
}
