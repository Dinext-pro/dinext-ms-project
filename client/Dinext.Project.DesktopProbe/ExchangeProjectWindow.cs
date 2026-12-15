using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dinext.Project.DesktopProbe;

[SupportedOSPlatform("windows")]
internal sealed class ExchangeProjectWindow : IDisposable
{
    private readonly nint _window;
    private readonly string _marker;
    private readonly int _ownerId;
    private bool _inputDisabled;

    private ExchangeProjectWindow(nint window)
    {
        _window = window;
        _marker = "Dinext.Mpp." + Guid.NewGuid().ToString("N");
        _ownerId = Environment.ProcessId;
    }

    public static ExchangeProjectWindow Acquire(Process project)
    {
        var lease = new ExchangeProjectWindow(project.MainWindowHandle);
        if (!IsWindowEnabled(lease._window) || !SetProp(lease._window, lease._marker, lease._ownerId))
            throw Busy();
        try
        {
            // Protect active-document commands from input switching to a different project.
            // The watcher can restore this window if the probe exits inside a COM call.
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, lease._marker);
            var executable = Environment.ProcessPath ?? throw Busy();
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(ExchangeProjectWindow).Assembly.Location);
            start.ArgumentList.Add("watch-exchange-window");
            start.ArgumentList.Add(lease._ownerId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(lease._window.ToInt64().ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(lease._marker);
            using var watcher = Process.Start(start) ?? throw Busy();
            if (!ready.WaitOne(TimeSpan.FromSeconds(4)) || !IsWindowEnabled(lease._window))
                throw Busy();
            EnableWindow(lease._window, false);
            lease._inputDisabled = true;
            lease.RequireHeld();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void RequireHeld()
    {
        if (GetProp(_window, _marker) != _ownerId || IsWindowEnabled(_window))
            throw Busy();
    }

    public void Dispose()
    {
        if (GetProp(_window, _marker) != _ownerId)
            return;
        if (_inputDisabled)
            EnableWindow(_window, true);
        RemoveProp(_window, _marker);
    }

    internal static int Watch(string owner, string window, string marker)
    {
        if (!int.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var ownerId) || ownerId <= 0 ||
            !long.TryParse(window, NumberStyles.Integer, CultureInfo.InvariantCulture, out var handle) ||
            !marker.StartsWith("Dinext.Mpp.", StringComparison.Ordinal) ||
            !Guid.TryParseExact(marker["Dinext.Mpp.".Length..], "N", out _) || GetProp((nint)handle, marker) != ownerId)
            return 2;

        using var probe = Process.GetProcessById(ownerId);
        if (!string.Equals(probe.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            return 2;
        using var ready = EventWaitHandle.OpenExisting(marker);
        ready.Set();
        if (!probe.WaitForExit(110_000))
        {
            probe.Kill();
            probe.WaitForExit();
        }
        if (GetProp((nint)handle, marker) == ownerId)
        {
            EnableWindow((nint)handle, true);
            RemoveProp((nint)handle, marker);
        }
        return 0;
    }

    private static ProjectExchangeBusyException Busy() => new();

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(nint hWnd, bool enabled);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(nint hWnd, string name, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetProp(nint hWnd, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint RemoveProp(nint hWnd, string name);
}
