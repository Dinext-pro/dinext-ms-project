using System;
using System.Collections.Generic;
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
    private const uint Character = 0x0102;
    private const uint SelectText = 0x00B1;
    private const uint ShowDropdown = 0x014F;
    private const uint TreeItemCount = 0x1105;
    private const uint TreeRelatedItem = 0x110A;
    private const uint TreeRoot = 0;
    private const uint TreeCaret = 9;
    private readonly ProjectWindowInput input;

    public ProjectRoleEditor(int processId) => input = new ProjectWindowInput(processId);

    public bool Type(string text)
    {
        var (edit, _) = Open();
        input.Send(edit, SelectText, data: new IntPtr(-1));
        foreach (var character in text)
            input.Post(edit, Character, character, new IntPtr(1));
        const uint getText = 0x000D;
        ProjectWindowInput.WaitUntil(() => input.ReadText(edit, getText, 160, 160) == text,
            "Project did not receive the typed role.");
        input.PostKey(edit, Enter);
        Thread.Sleep(700);
        var focus = input.Focus();
        if (ProjectWindowInput.Class(focus) == Edit)
            input.PostKey(focus, Escape);
        WaitForFocus(Grid);
        return true;
    }

    public bool ChooseFirst()
    {
        var (_, combo) = Open();
        input.Send(combo, ShowDropdown, 1);
        var tree = WaitForFocus(Tree);
        try
        {
            var first = input.Send(tree, TreeRelatedItem, TreeRoot);
            if (input.Send(tree, TreeItemCount) != 2 || first == 0)
                throw new InvalidOperationException("Project did not show the two synthetic role choices.");
            input.PostKey(tree, Home);
            ProjectWindowInput.WaitUntil(() => input.Send(tree, TreeRelatedItem, TreeCaret) == first,
                "Project did not select the first role on Home.");
            input.PostKey(tree, Enter);
            WaitForFocus(Grid);
            return true;
        }
        finally
        {
            if (input.Focus() == tree)
                input.PostKey(tree, Escape);
        }
    }

    private (IntPtr Edit, IntPtr Combo) Open()
    {
        input.PostKey(WaitForFocus(Grid), F2);
        var edit = WaitForFocus(Edit);
        var combo = ProjectWindowInput.GetParent(edit);
        if (!input.Owns(combo) || ProjectWindowInput.Class(combo) != "ComboBox")
            throw new InvalidOperationException("Project opened a cell editor without the native lookup.");
        return (edit, combo);
    }

    private IntPtr WaitForFocus(string expected)
    {
        var focus = IntPtr.Zero;
        ProjectWindowInput.WaitUntil(() => ProjectWindowInput.Class(focus = input.Focus()) == expected,
            $"Project did not focus {expected}.");
        return focus;
    }

}

internal sealed class ProjectWindowInput
{
    private const uint AbortIfHung = 2;
    private const uint OwnerWindow = 4;
    private readonly int processId;

    public ProjectWindowInput(int processId) => this.processId = processId;

    public static void WaitUntil(Func<bool> condition, string error, int timeoutMs = 2500)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (condition())
                return;
            Thread.Sleep(40);
        } while (timer.ElapsedMilliseconds < timeoutMs);
        throw new InvalidOperationException(error);
    }

    public IntPtr Focus()
    {
        using var process = Process.GetProcessById(processId);
        var thread = GetWindowThreadProcessId(process.MainWindowHandle, out var owner);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && owner == processId && GetGUIThreadInfo(thread, ref info) && Owns(info.Focus)
            ? info.Focus : IntPtr.Zero;
    }

    public bool Owns(IntPtr window) => GetWindowThreadProcessId(window, out var owner) != 0 && owner == processId;

    public bool IsVisible(IntPtr window) => Owns(window) && IsWindowVisible(window);

    public bool OwnsClipboard => Owns(GetClipboardOwner());

    public uint ClipboardSequence => GetClipboardSequenceNumber();

    public List<IntPtr> VisibleDialogs()
    {
        var dialogs = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            if (IsVisible(window) && Owns(GetWindow(window, OwnerWindow)) &&
                (Class(window) == "JWinproj-MLSDialog" || Class(window) == "#32770"))
                dialogs.Add(window);
            return true;
        }, IntPtr.Zero);
        return dialogs;
    }

    public List<IntPtr> VisibleChildren(IntPtr parent)
    {
        var children = new List<IntPtr>();
        EnumChildWindows(parent, (window, _) =>
        {
            if (IsVisible(window))
                children.Add(window);
            return true;
        }, IntPtr.Zero);
        return children;
    }

    public static string Class(IntPtr window)
    {
        var name = new StringBuilder(100);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    public string ReadText(IntPtr window, uint message, uint value, int capacity)
    {
        var text = new StringBuilder(capacity);
        if (!Owns(window) || ReadWindowText(window, message, new UIntPtr(value), text, AbortIfHung, 750, out _) == IntPtr.Zero)
            throw new InvalidOperationException("Project did not return the synthetic control's text.");
        return text.ToString();
    }

    public void SetText(IntPtr window, string value)
    {
        const uint setText = 0x000C;
        if (!Owns(window) || SendWindowText(window, setText, UIntPtr.Zero, value, AbortIfHung, 750, out var result) == IntPtr.Zero ||
            result == UIntPtr.Zero)
            throw new InvalidOperationException("Project did not accept the text for the synthetic control.");
    }

    public void Post(IntPtr window, uint message, uint value = 0, IntPtr data = default)
    {
        if (!Owns(window) || !PostMessage(window, message, new UIntPtr(value), data))
            throw new InvalidOperationException("The scoped input did not reach the synthetic Project window.");
    }

    public void PostKey(IntPtr window, uint key)
        => PostKey(window, key, systemKey: false);

    private void PostKey(IntPtr window, uint key, bool systemKey)
    {
        uint keyDown = systemKey ? 0x0104u : 0x0100u;
        uint keyUp = systemKey ? 0x0105u : 0x0101u;
        var pressed = 1 | ((int)MapVirtualKey(key, 0) << 16);
        if (systemKey)
            pressed |= 0x21000000; // Alt context and extended arrow key.
        Post(window, keyDown, key, new IntPtr(pressed));
        Post(window, keyUp, key, new IntPtr(pressed | unchecked((int)0xC0000000)));
    }

    public IntPtr PressControlShortcut(IntPtr projectWindow, char key)
    {
        const uint rootWindow = 2;
        var target = GetWindowThreadProcessId(projectWindow, out var owner);
        var gui = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (target == 0 || owner != processId || !GetGUIThreadInfo(target, ref gui) ||
            !Owns(gui.Focus) || GetAncestor(gui.Focus, rootWindow) != projectWindow || Class(gui.Focus) != "JWinproj-GridClass")
            throw new InvalidOperationException("The specified synthetic Project task grid must have focus.");
        PressModifiedShortcut(gui.Focus, key, systemKey: false, modifiers: new[] { 0x11, 0xA2 });
        return gui.Focus;
    }

    public void PressOutlineShortcut(bool indent)
    {
        var focus = Focus();
        if (!Owns(focus) || Class(focus) != "JWinproj-GridClass")
            throw new InvalidOperationException("The synthetic Project task grid must have focus before Alt+Shift+Arrow.");
        PressModifiedShortcut(focus, indent ? 0x27u : 0x25u, systemKey: true,
            modifiers: new[] { 0x10, 0xA0, 0x12, 0xA4 });
    }

    private void PressModifiedShortcut(IntPtr focus, uint key, bool systemKey, int[] modifiers)
    {
        // Attach only the owned Project thread. The key messages go to its grid HWND.
        var target = GetWindowThreadProcessId(focus, out var owner);
        var caller = GetCurrentThreadId();
        if (target == 0 || owner != processId || !AttachThreadInput(caller, target, true))
            throw new InvalidOperationException("Could not attach the input queue to the synthetic Project thread.");
        var previous = new byte[256];
        var captured = false;
        try
        {
            captured = GetKeyboardState(previous);
            if (!captured)
                throw new InvalidOperationException("Could not read the synthetic Project input state.");
            var state = (byte[])previous.Clone();
            foreach (var modifier in modifiers)
                state[modifier] |= 0x80;
            if (!SetKeyboardState(state))
                throw new InvalidOperationException("Could not set the modifiers for the scoped keyboard shortcut.");
            PostKey(focus, key, systemKey);
            Thread.Sleep(450);
        }
        finally
        {
            try
            {
                if (captured && !SetKeyboardState(previous))
                    throw new InvalidOperationException("Could not restore the synthetic Project input state.");
            }
            finally { AttachThreadInput(caller, target, false); }
        }
    }

    public ulong Send(IntPtr window, uint message, uint value = 0, IntPtr data = default)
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

    private delegate bool EnumWindowCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")] internal static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] internal static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int owner);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint caller, uint target, bool attach);
    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint key, uint type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr window, uint message, UIntPtr value, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window,
        uint message, UIntPtr value, IntPtr data, uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)] private static extern IntPtr ReadWindowText(IntPtr window,
        uint message, UIntPtr value, StringBuilder text, uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)] private static extern IntPtr SendWindowText(IntPtr window,
        uint message, UIntPtr value, string text, uint flags, uint timeout, out UIntPtr result);
}
