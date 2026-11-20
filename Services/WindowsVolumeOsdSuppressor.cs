using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace VNotch.Services;

/// <summary>
/// Hides Windows 11's native volume/brightness XAML OSD pill (XamlExplorerHostIslandWindow)
/// while ATS-Notch's notch HUD is active, and restores it cleanly when ATS-Notch exits.
/// </summary>
internal sealed class WindowsVolumeOsdSuppressor : IDisposable
{
    private const int GwlExStyle = -20;
    private const nint WsExLayered = 0x00080000;
    private const nint WsExTransparent = 0x00000020;
    private const uint LwaAlpha = 0x00000002;
    private const int SwHide = 0;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint MonitorDefaultToNearest = 2;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint SmtoBlock = 0x0001;
    private const int DwmwaCloaked = 14;

    private readonly DispatcherTimer _scanTimer;
    private readonly uint _cloakMsg;
    private IntPtr _hiddenIsland;
    private nint _originalExStyle;
    private bool _hiddenViaCloak;
    private IntPtr _hiddenLegacyOsd;
    private long _scanUntilTickMs;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr childAfter, string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT rect, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern nint SetWindowLongPtrW(IntPtr hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public WindowsVolumeOsdSuppressor(Dispatcher dispatcher)
    {
        _cloakMsg = RegisterWindowMessageW("WhFinderTopBar.CloakVolumePill");
        _scanTimer = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _scanTimer.Tick += OnScanTick;
    }

    public void SuppressSoon()
    {
        if (_disposed) return;
        _scanUntilTickMs = Environment.TickCount64 + 1600;
        ScanOnce();
        if (!_scanTimer.IsEnabled)
        {
            _scanTimer.Start();
        }
    }

    private void OnScanTick(object? sender, EventArgs e)
    {
        if (_disposed || Environment.TickCount64 > _scanUntilTickMs)
        {
            _scanTimer.Stop();
            return;
        }
        ScanOnce();
    }

    private void ScanOnce()
    {
        if (_hiddenIsland != IntPtr.Zero && IsWindow(_hiddenIsland))
        {
            if (IsIslandVisibleOnScreen(_hiddenIsland))
            {
                HideIsland(_hiddenIsland);
            }
        }
        else
        {
            IntPtr found = FindWinOsdIsland();
            if (found != IntPtr.Zero)
            {
                HideIsland(found);
            }
        }

        if (_hiddenLegacyOsd == IntPtr.Zero || !IsWindow(_hiddenLegacyOsd))
        {
            _hiddenLegacyOsd = FindLegacyWinOsd();
        }
        if (_hiddenLegacyOsd != IntPtr.Zero && IsWindowVisible(_hiddenLegacyOsd))
        {
            _ = ShowWindowAsync(_hiddenLegacyOsd, SwHide);
        }
    }

    private static uint GetShellPid()
    {
        IntPtr tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return 0;
        _ = GetWindowThreadProcessId(tray, out uint pid);
        return pid;
    }

    private static bool IsShellHostProcess(uint pid, uint shellPid)
    {
        if (pid == 0) return false;
        if (pid == shellPid) return true;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName.Equals("ShellHost", StringComparison.OrdinalIgnoreCase) ||
                   p.ProcessName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static bool IsIslandVisibleOnScreen(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd)) return false;
        return GetWindowRect(hwnd, out var r) && MonitorFromRect(ref r, 0) != IntPtr.Zero;
    }

    private static IntPtr FindLegacyWinOsd()
    {
        uint shellPid = GetShellPid();
        if (shellPid == 0) return IntPtr.Zero;

        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowExW(IntPtr.Zero, h, "NativeHWNDHost", "")) != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(h, out uint pid);
            if (pid == shellPid && FindWindowExW(h, IntPtr.Zero, "DirectUIHWND", null) != IntPtr.Zero)
                return h;
        }
        return IntPtr.Zero;
    }

    private static IntPtr FindWinOsdIsland()
    {
        uint shellPid = GetShellPid();

        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowExW(IntPtr.Zero, h, "XamlExplorerHostIslandWindow", null)) != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(h, out uint pid);
            if (GetWindowTextLengthW(h) > 0) continue;
            if (!IsWindowVisible(h) || IsIconic(h) || IsCloaked(h)) continue;
            if (!IsShellHostProcess(pid, shellPid)) continue;

            IntPtr bridge = FindWindowExW(h, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
            if (bridge == IntPtr.Zero) continue;

            if (!GetWindowRect(h, out var r)) continue;
            IntPtr mon = MonitorFromWindow(h, MonitorDefaultToNearest);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (mon == IntPtr.Zero || !GetMonitorInfoW(mon, ref mi)) continue;

            int w = r.Right - r.Left;
            int ht = r.Bottom - r.Top;
            int mw = mi.rcMonitor.Right - mi.rcMonitor.Left;
            int mh = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            if (w <= 0 || ht <= 0 || w * 2 > mw || ht * 3 > mh) continue;

            return h;
        }
        return IntPtr.Zero;
    }

    private bool TryCloakViaExplorer(IntPtr hwnd, bool cloak)
    {
        if (_cloakMsg == 0) return false;
        IntPtr tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return false;
        _ = SendMessageTimeoutW(tray, _cloakMsg, hwnd, cloak ? (IntPtr)1 : IntPtr.Zero,
            SmtoAbortIfHung | SmtoBlock, 120, out _);
        return IsCloaked(hwnd) == cloak;
    }

    private void HideIsland(IntPtr hwnd)
    {
        if (hwnd != _hiddenIsland)
        {
            _hiddenIsland = hwnd;
            _originalExStyle = GetWindowLongPtrW(hwnd, GwlExStyle);
            RuntimeLog.Log("SYS-HUD", $"Suppressing Windows volume/brightness OSD HWND=0x{hwnd.ToInt64():X}");
        }

        if (TryCloakViaExplorer(hwnd, cloak: true))
        {
            _hiddenViaCloak = true;
            return;
        }

        _hiddenViaCloak = false;
        _ = SetWindowLongPtrW(hwnd, GwlExStyle, _originalExStyle | WsExLayered | WsExTransparent);
        _ = SetLayeredWindowAttributes(hwnd, 0, 0, LwaAlpha);
        _ = SetWindowPos(hwnd, IntPtr.Zero, -32000, -32000, 0, 0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate);
        _ = ShowWindowAsync(hwnd, SwHide);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scanTimer.Stop();

        IntPtr hwnd = _hiddenIsland;
        _hiddenIsland = IntPtr.Zero;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;

        if (_hiddenViaCloak)
        {
            _ = TryCloakViaExplorer(hwnd, cloak: false);
            return;
        }

        SetWindowLongPtrW(hwnd, GwlExStyle, _originalExStyle);
    }
}
